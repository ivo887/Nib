using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Nib.App.Services;
using Nib.App.Shell;
using Nib.Core.Model;

namespace Nib.App;

/// <summary>Unified notebook, section and page navigation, tree management, and structure edits.</summary>
public sealed partial class MainWindow
{
    private readonly List<NotebookInfo> _notebooks = new();
    private readonly List<SectionInfo> _sections = new();
    private readonly List<PageInfo> _pages = new();

    private NotebookInfo? _notebook;
    private SectionInfo? _section;
    private long _pageId;

    private void WireNavigator()
    {
        NavigatorControl.PageSelected += pageId =>
        {
            Run(NavigateToPageAsync(pageId));
            CloseOverlayNavigator(saveState: false);
        };
        NavigatorControl.QuickListsRequested += () => Run(RefreshQuickListsAsync());
        NavigatorControl.NotebooksReordered += ids => Run(ReorderNotebooksAsync(ids));
        NavigatorControl.SectionMovedOrReordered += (secId, targetNbId, orderedSecIds) => Run(MoveOrReorderSectionAsync(secId, targetNbId, orderedSecIds));
        NavigatorControl.PageMovedOrReordered += (pageId, targetSecId, orderedPageIds) => Run(MoveOrReorderPageAsync(pageId, targetSecId, orderedPageIds));
        NavigatorControl.CreatePageRequested += (secId, level) => Run(NewPageAsync(level, secId));
        NavigatorControl.CreateSectionRequested += nbId => Run(NewSectionAsync(nbId));
        NavigatorControl.CreateNotebookRequested += () => Run(NewNotebookAsync());
        NavigatorControl.NotebookCommand += (id, cmd) => Run(NotebookCommandAsync(id, cmd));
        NavigatorControl.SectionCommand += (sec, cmd) => Run(SectionCommandAsync(sec, cmd));
        NavigatorControl.PageCommand += (page, cmd) => Run(PageCommandAsync(page, cmd));
        NavigatorControl.PinToggled += pinned =>
        {
            Settings.NavigatorPinned = pinned;
            _navWantOpen = true;
            Settings.NavigatorOpen = true;
            _settings.SaveSoon();
            ApplyResponsiveLayout();
        };
        NavigatorControl.RecycleBinRequested += () => Run(RecycleBinAsync());
        NavigatorControl.CloseRequested += () => CloseOverlayNavigator(saveState: true);
        NavigatorControl.CollapseStateChanged += (nbs, secs) =>
        {
            Settings.CollapsedNotebooks = nbs;
            Settings.CollapsedSections = secs;
            _settings.SaveSoon();
        };

        TabsControl.SectionSelected += s => Run(SelectSectionAsync(s.Info, null));
        TabsControl.AddSectionRequested += () => Run(NewSectionAsync());
        TabsControl.SectionCommand += (item, cmd) => Run(SectionCommandAsync(item.Info, cmd));
        TabsControl.SectionsReordered += items => Run(ReorderSectionsAsync(items.Select(i => i.Id).ToList()));
    }

    private async Task RefreshQuickListsAsync()
    {
        if (_storage is null) return;
        var (pages, tags) = await _storage.Read(s => (s.ListAllPagesWithContext(), s.TagSummary()));
        NavigatorControl.SetQuickLists(pages, tags, _tags);
    }

    private async Task ReorderNotebooksAsync(IReadOnlyList<long> orderedNotebookIds)
    {
        if (_storage is null) return;
        await _storage.Write(s => s.ReorderNotebooks(orderedNotebookIds));
        await ReloadTreeAsync();
    }

    private async Task MoveOrReorderSectionAsync(long sectionId, long targetNotebookId, IReadOnlyList<long> orderedSectionIds)
    {
        if (_storage is null) return;
        var sec = _sections.FirstOrDefault(s => s.Id == sectionId);
        await _storage.Write(s =>
        {
            if (sec is not null && sec.NotebookId != targetNotebookId)
                s.MoveSection(sectionId, targetNotebookId, null, orderedSectionIds.Count + 1);
            s.ReorderSections(orderedSectionIds);
        });
        await ReloadTreeAsync(focusNotebookId: _section?.Id == sectionId ? targetNotebookId : _notebook?.Id);
    }

    private async Task MoveOrReorderPageAsync(long pageId, long targetSectionId, IReadOnlyList<long> orderedPageIds)
    {
        if (_storage is null) return;
        var page = _pages.FirstOrDefault(p => p.Id == pageId);
        bool movingSection = page is not null && page.SectionId != targetSectionId;
        var movedSubIds = page is null
            ? new List<long>()
            : _pages.Where(p => p.SectionId == page.SectionId)
                .SkipWhile(p => p.Id != pageId)
                .Skip(1)
                .TakeWhile(p => p.Level > page.Level)
                .Select(p => p.Id)
                .ToList();
        if (movingSection && movedSubIds.Count > 0)
        {
            var missingSubIds = movedSubIds.Where(id => !orderedPageIds.Contains(id)).ToList();
            if (missingSubIds.Count > 0)
            {
                var full = new List<long>(orderedPageIds);
                int ins = full.IndexOf(pageId);
                if (ins >= 0) full.InsertRange(ins + 1, missingSubIds);
                else full.AddRange(missingSubIds);
                orderedPageIds = full;
            }
        }
        await _storage.Write(s =>
        {
            if (movingSection) s.MovePageToSection(pageId, targetSectionId);
            s.ReorderPages(orderedPageIds);
        });
        if (movingSection)
        {
            _engine?.ForgetPage(pageId);
            foreach (long subId in movedSubIds) _engine?.ForgetPage(subId);
        }
        long? targetNbId = _sections.FirstOrDefault(s => s.Id == targetSectionId)?.NotebookId;
        bool activeMoved = pageId == _pageId || movedSubIds.Contains(_pageId);
        await ReloadTreeAsync(
            focusNotebookId: activeMoved ? targetNbId : _notebook?.Id,
            focusSectionId: activeMoved ? targetSectionId : _section?.Id,
            focusPageId: _pageId);
    }

    private PageInfo? CurrentPageInfo() => _pages.FirstOrDefault(p => p.Id == _pageId);

    private List<PageInfo> CurrentSectionPages() =>
        _section is null ? new List<PageInfo>() : _pages.Where(p => p.SectionId == _section.Id).ToList();

    // ---------------------------------------------------------------- startup & tree sync

    private async Task LoadInitialPageAsync()
    {
        var storage = _storage!;
        long? last = Settings.LastPageId;
        var start = await storage.Write(s =>
        {
            long pageId = last is { } id && s.GetPageInfo(id) is { } lastInfo && s.GetSection(lastInfo.SectionId) is not null
                ? id
                : s.EnsureStarterContent();
            var info = s.GetPageInfo(pageId)!;
            var section = s.GetSection(info.SectionId)!;
            var tree = s.ListAllTreeData();
            return (pageId, section, tree);
        });

        StartupClock.Mark("TreeRead");
        ApplyTreeData(start.tree.Notebooks, start.tree.Sections, start.tree.Pages, start.section.NotebookId, start.section.Id, start.pageId);
        StartupClock.Mark("TreeShown");
        OpenPage(start.pageId);
    }

    private async Task ReloadTreeAsync(long? focusNotebookId = null, long? focusSectionId = null, long? focusPageId = null)
    {
        if (_storage is null) return;
        var tree = await _storage.Read(s => s.ListAllTreeData());
        long nbId = focusNotebookId ?? _notebook?.Id ?? tree.Notebooks.FirstOrDefault()?.Id ?? 0;
        long secId = focusSectionId ?? _section?.Id ?? tree.Sections.FirstOrDefault(s => s.NotebookId == nbId)?.Id ?? 0;
        long pId = focusPageId ?? _pageId;
        ApplyTreeData(tree.Notebooks, tree.Sections, tree.Pages, nbId, secId, pId);
    }

    private void ApplyTreeData(
        IReadOnlyList<NotebookInfo> notebooks,
        IReadOnlyList<SectionInfo> sections,
        IReadOnlyList<PageInfo> pages,
        long activeNotebookId,
        long activeSectionId,
        long activePageId)
    {
        _notebooks.Clear(); _notebooks.AddRange(notebooks);
        _sections.Clear(); _sections.AddRange(sections);
        _pages.Clear(); _pages.AddRange(pages);

        _notebook = _notebooks.FirstOrDefault(n => n.Id == activeNotebookId) ?? _notebooks.FirstOrDefault();
        _section = _sections.FirstOrDefault(s => s.Id == activeSectionId) ?? _sections.FirstOrDefault(s => s.NotebookId == (_notebook?.Id ?? 0));
        _pageId = activePageId;

        SyncOptionalTabs();
        UpdateNavText();
        NavigatorControl.SetTreeData(_notebooks, _sections, _pages, _notebook?.Id ?? 0, _section?.Id ?? 0, _pageId);
        if (NavigatorControl.ActiveView != NavigatorView.Notebooks) Run(RefreshQuickListsAsync());
    }

    private void SyncOptionalTabs()
    {
        TabsControl.Sections.Clear();
        if (_notebook is { } nb)
        {
            foreach (var sec in _sections)
                if (sec.NotebookId == nb.Id) TabsControl.Sections.Add(new SectionItem(sec));
            if (_section is { } s) TabsControl.Select(s.Id);
        }
    }

    // ---------------------------------------------------------------- navigation

    private Task SelectSectionAsync(SectionInfo section, long? pageId)
    {
        _notebook = _notebooks.FirstOrDefault(n => n.Id == section.NotebookId) ?? _notebook;
        _section = section;
        SyncOptionalTabs();
        UpdateNavText();

        var secPages = _pages.Where(p => p.SectionId == section.Id).ToList();
        long? open = pageId ?? (secPages.Any(p => p.Id == _pageId) ? _pageId : secPages.FirstOrDefault()?.Id);
        if (open is { } id)
        {
            OpenPage(id);
            return Task.CompletedTask;
        }
        return NewPageAsync(0, section.Id);
    }

    private static readonly int[] NeighborOffsets = { 1, -1, 2, -2 };

    private static int FindPageIndex(List<PageInfo> pages, long pageId)
    {
        for (int i = 0; i < pages.Count; i++)
            if (pages[i].Id == pageId) return i;
        return -1;
    }

    private void OpenPage(long pageId)
    {
        var pageInfo = _pages.FirstOrDefault(p => p.Id == pageId);
        if (_titlePageId != pageId)
        {
            CommitTitle();
            // Show the new page's title now, not when its ink has loaded: typing can start before that.
            ShowTitle(pageId, pageInfo?.Title ?? "");
        }
        CommitText();
        _pageId = pageId;
        if (pageInfo is not null)
        {
            var sec = _sections.FirstOrDefault(s => s.Id == pageInfo.SectionId);
            if (sec is not null && sec.Id != _section?.Id)
            {
                _section = sec;
                _notebook = _notebooks.FirstOrDefault(n => n.Id == sec.NotebookId) ?? _notebook;
                SyncOptionalTabs();
                UpdateNavText();
            }
        }
        ShowInMain(pageId);
        NavigatorControl.SetActive(_notebook?.Id ?? 0, _section?.Id ?? 0, pageId);
        Settings.LastPageId = pageId;
        _settings.SaveSoon();
        _storage?.Write(s => s.MarkOpened(pageId));

        int radius = Math.Clamp(_tuning.PreloadRadius, 0, 2);
        var secPages = CurrentSectionPages();
        int idx = FindPageIndex(secPages, pageId);
        if (idx >= 0 && radius > 0)
        {
            var near = new List<long>(radius * 2);
            for (int i = 0; i < NeighborOffsets.Length; i++)
            {
                int off = NeighborOffsets[i];
                if (Math.Abs(off) > radius) continue;
                int k = idx + off;
                if (k >= 0 && k < secPages.Count && !(SideOpen && secPages[k].Id == _side!.PageId)) near.Add(secPages[k].Id);
            }
            if (near.Count > 0) _engine?.Preload(near);
        }
    }

    private void OpenAdjacentPage(int delta)
    {
        var pages = CurrentSectionPages();
        int idx = FindPageIndex(pages, _pageId);
        int next = idx + delta;
        if (next >= 0 && next < pages.Count) OpenPage(pages[next].Id);
    }

    private async Task NavigateToPageAsync(long pageId)
    {
        var targetPage = _pages.FirstOrDefault(p => p.Id == pageId);
        if (targetPage is null && _storage is not null)
        {
            await ReloadTreeAsync(focusPageId: pageId);
            targetPage = _pages.FirstOrDefault(p => p.Id == pageId);
        }
        if (targetPage is null) return;
        var sec = _sections.FirstOrDefault(s => s.Id == targetPage.SectionId);
        if (sec is not null)
        {
            _section = sec;
            _notebook = _notebooks.FirstOrDefault(n => n.Id == sec.NotebookId) ?? _notebook;
            SyncOptionalTabs();
            UpdateNavText();
        }
        OpenPage(pageId);
    }

    // ---------------------------------------------------------------- creation

    private async Task NewPageAsync(int level, long? targetSectionId = null)
    {
        if (_storage is null) return;
        var sec = targetSectionId is { } sid ? _sections.FirstOrDefault(s => s.Id == sid) : _section;
        if (sec is null) return;
        var nb = _notebooks.FirstOrDefault(n => n.Id == sec.NotebookId) ?? _notebook;
        long? after = sec.Id == _section?.Id && _pageId != 0 ? _pageId : null;
        int baseLevel = sec.Id == _section?.Id ? (CurrentPageInfo()?.Level ?? 0) : 0;
        var page = await _storage.Write(s =>
            s.CreatePage(sec.Id, "", PageDefaults.ResolveNewPage(nb?.Defaults, sec.Defaults), Math.Clamp(baseLevel + level, 0, PageInfo.MaxLevel), after));
        await ReloadTreeAsync(sec.NotebookId, sec.Id, page.Id);
        OpenPage(page.Id);
        TitleBox.Focus(FocusState.Programmatic);
    }

    private async Task NewSectionAsync(long? targetNotebookId = null)
    {
        if (_storage is null) return;
        var nb = targetNotebookId is { } nid ? _notebooks.FirstOrDefault(n => n.Id == nid) : _notebook;
        if (nb is null) return;
        var name = await PromptAsync("New section", "Section name", "New Section");
        if (name is null) return;
        int count = _sections.Count(s => s.NotebookId == nb.Id);
        var sec = await _storage.Write(s => s.CreateSection(nb.Id, null, name, SectionColors.ForIndex(count)));
        var firstPage = await _storage.Write(s => s.CreatePage(sec.Id, "", PageDefaults.ResolveNewPage(nb.Defaults, sec.Defaults)));
        await ReloadTreeAsync(nb.Id, sec.Id, firstPage.Id);
        OpenPage(firstPage.Id);
    }

    private async Task NewNotebookAsync()
    {
        if (_storage is null) return;
        var name = await PromptAsync("New notebook", "Notebook name", "New Notebook");
        if (name is null) return;
        int colorIdx = _notebooks.Count;
        var (nb, sec, page) = await _storage.Write(s =>
        {
            var created = s.CreateNotebook(name, SectionColors.ForIndex(colorIdx));
            var s0 = s.CreateSection(created.Id, null, "New Section", SectionColors.ForIndex(0));
            var p0 = s.CreatePage(s0.Id, "", PageDefaults.ResolveNewPage(created.Defaults, s0.Defaults));
            return (created, s0, p0);
        });
        await ReloadTreeAsync(nb.Id, sec.Id, page.Id);
        OpenPage(page.Id);
    }

    // ---------------------------------------------------------------- commands

    private async Task PageCommandAsync(PageInfo item, string cmd)
    {
        var storage = _storage!;
        long id = item.Id;
        // The menu was opened with the row's data; the page may have been renamed or moved since the row was built.
        item = _pages.FirstOrDefault(p => p.Id == id) ?? item;
        switch (cmd)
        {
            case "rename":
            {
                var name = await PromptAsync("Rename page", "Title", item.Title);
                if (name is null) return;
                StoreTitle(id, name);
                if (id == _titlePageId) ShowTitle(id, name);
                await ReloadTreeAsync(focusPageId: _pageId);
                return;
            }
            case "subpage":
            {
                var sec = _sections.FirstOrDefault(s => s.Id == item.SectionId) ?? _section;
                if (sec is null) return;
                var nb = _notebooks.FirstOrDefault(n => n.Id == sec.NotebookId) ?? _notebook;
                var sub = await storage.Write(s => s.CreatePage(sec.Id, "", PageDefaults.ResolveNewPage(nb?.Defaults, sec.Defaults), Math.Clamp(item.Level + 1, 0, PageInfo.MaxLevel), item.Id));
                await ReloadTreeAsync(sec.NotebookId, sec.Id, sub.Id);
                OpenPage(sub.Id);
                TitleBox.Focus(FocusState.Programmatic);
                return;
            }
            case "open-side": OpenSide(id); return;
            case "copy-link": CopyPageLink(id); return;
            case "template": await SaveAsTemplateAsync(item); return;
            case "demote":
                await storage.Write(s => s.ShiftPageLevel(id, +1));
                break;
            case "promote":
                await storage.Write(s => s.ShiftPageLevel(id, -1));
                break;
            case "favorite":
                await storage.Write(s => s.SetFavorite(id, !item.Favorite));
                break;
            case "move":
            {
                var target = await PickSectionAsync("Move page to…");
                if (target is null) return;
                var movedSubIds = _pages.Where(p => p.SectionId == item.SectionId)
                    .SkipWhile(p => p.Id != id)
                    .Skip(1)
                    .TakeWhile(p => p.Level > item.Level)
                    .Select(p => p.Id)
                    .ToList();
                await storage.Write(s => s.MovePageToSection(id, target.Id));
                _engine?.ForgetPage(id);
                foreach (long subId in movedSubIds) _engine?.ForgetPage(subId);
                bool activeMoved = id == _pageId || movedSubIds.Contains(_pageId);
                await ReloadTreeAsync(
                    focusNotebookId: activeMoved ? target.NotebookId : _notebook?.Id,
                    focusSectionId: activeMoved ? target.Id : _section?.Id,
                    focusPageId: _pageId);
                return;
            }
            case "move-up":
            case "move-down":
            {
                var siblings = _pages.Where(p => p.SectionId == item.SectionId).Select(p => (p.Id, p.Level)).ToList();
                var reordered = TreeReorderMath.MovePageBlock(siblings, id, cmd == "move-up" ? -1 : +1);
                if (reordered is not null)
                    await storage.Write(s => s.ReorderPages(reordered));
                break;
            }
            case "delete":
            {
                long openBefore = _pageId;
                await StorePagesAsync(); // what was just written comes back with it
                await storage.Write(s => s.DeletePage(id));
                ForgetDeleted(id);
                if (id == _pageId) _pageId = 0;
                await ReloadTreeAsync();
                if (_pageId == 0)
                {
                    var fallback = CurrentSectionPages().FirstOrDefault() ?? _pages.FirstOrDefault();
                    if (fallback is not null) OpenPage(fallback.Id);
                    else await NewPageAsync(0);
                }
                OfferToBringBack(item.DisplayTitle, DeletedKind.Page, id, openBefore == id ? id : 0);
                return;
            }
        }
        await ReloadTreeAsync();
    }

    private async Task SectionCommandAsync(SectionInfo item, string cmd)
    {
        var storage = _storage!;
        long id = item.Id;
        if (cmd.StartsWith("color:", StringComparison.Ordinal))
        {
            uint color = SectionColors.ForIndex(int.Parse(cmd.AsSpan(6)));
            await storage.Write(s => s.SetSectionColor(id, color));
            await ReloadTreeAsync();
            return;
        }
        switch (cmd)
        {
            case "rename":
            {
                var name = await PromptAsync("Rename section", "Name", item.Name);
                if (name is null) return;
                await storage.Write(s => s.RenameSection(id, name));
                await ReloadTreeAsync();
                return;
            }
            case "move":
            {
                var nb = await PickNotebookAsync("Move section to…");
                if (nb is null) return;
                await storage.Write(s => s.MoveSection(id, nb.Id, null, s.ListSections(nb.Id).Count + 1));
                bool activeMoved = _section?.Id == id;
                await ReloadTreeAsync(
                    focusNotebookId: activeMoved ? nb.Id : _notebook?.Id,
                    focusSectionId: _section?.Id,
                    focusPageId: _pageId);
                return;
            }
            case "move-up":
            case "move-down":
            {
                var siblings = _sections.Where(s => s.NotebookId == item.NotebookId).ToList();
                int idx = siblings.FindIndex(s => s.Id == id);
                int swapIdx = cmd == "move-up" ? idx - 1 : idx + 1;
                if (idx >= 0 && swapIdx >= 0 && swapIdx < siblings.Count)
                {
                    (siblings[idx], siblings[swapIdx]) = (siblings[swapIdx], siblings[idx]);
                    await storage.Write(s => s.ReorderSections(siblings.Select(s => s.Id).ToList()));
                }
                break;
            }
            case "defaults":
            {
                var nb = _notebooks.FirstOrDefault(n => n.Id == item.NotebookId);
                var result = await PageSetupDialogAsync(PageDefaults.ResolveNewPage(nb?.Defaults, item.Defaults), forDefaults: true);
                if (result is null) return;
                var d = ToDefaults(result.Value.Layout);
                await storage.Write(s => s.SetSectionDefaults(id, d));
                await ReloadTreeAsync();
                ShowToast("New pages in this section will use these settings");
                return;
            }
            case "export":
            {
                if (_export is null || _engine is null) return;
                await StorePagesAsync();
                await RunExportAsync(() => _export.ExportSection(_engine, item));
                return;
            }
            case "delete":
            {
                bool deletingCurrent = _section?.Id == id;
                long openBefore = deletingCurrent ? _pageId : 0;
                await StorePagesAsync();
                var sectionPageIds = _pages.Where(p => p.SectionId == id).Select(p => p.Id).ToList();
                await storage.Write(s => s.DeleteSection(id));
                foreach (long pid in sectionPageIds) ForgetDeleted(pid);
                await ReloadTreeAsync(focusNotebookId: deletingCurrent ? item.NotebookId : _notebook?.Id, focusSectionId: deletingCurrent ? 0 : _section?.Id, focusPageId: deletingCurrent ? 0 : _pageId);
                if (deletingCurrent)
                {
                    var nextSec = _sections.FirstOrDefault(s => s.NotebookId == item.NotebookId) ?? _sections.FirstOrDefault();
                    if (nextSec is not null) await SelectSectionAsync(nextSec, null);
                    else if (_notebook is { } nb)
                    {
                        var (createdSec, firstPage) = await storage.Write(s =>
                        {
                            var sec = s.CreateSection(nb.Id, null, "New Section", SectionColors.ForIndex(0));
                            var page = s.CreatePage(sec.Id, "", PageDefaults.ResolveNewPage(nb.Defaults, sec.Defaults));
                            return (sec, page);
                        });
                        await ReloadTreeAsync(nb.Id, createdSec.Id, firstPage.Id);
                        OpenPage(firstPage.Id);
                    }
                }
                OfferToBringBack(item.Name, DeletedKind.Section, id, openBefore);
                return;
            }
        }
        await ReloadTreeAsync();
    }

    /// <summary>Says that something went to the recycle bin, with a way to bring it back at once.</summary>
    private void OfferToBringBack(string name, DeletedKind kind, long id, long reopen)
    {
        if (name.Length > 32) name = name[..32].TrimEnd() + "…";
        ShowToast($"Moved \"{name}\" to the recycle bin", 8000, "Undo", () => Run(async () =>
        {
            await _storage!.Write(s => s.RestoreDeleted(kind, id));
            await ReloadTreeAsync();
            if (reopen != 0) await NavigateToPageAsync(reopen);
        }));
    }

    private async Task ReorderSectionsAsync(IReadOnlyList<long> idsInOrder)
    {
        if (_storage is null) return;
        await _storage.Write(s => s.ReorderSections(idsInOrder));
        await ReloadTreeAsync();
    }

    private async Task NotebookCommandAsync(long id, string cmd)
    {
        var storage = _storage!;
        var nb = _notebooks.FirstOrDefault(n => n.Id == id);
        if (nb is null) return;

        if (cmd.StartsWith("color:", StringComparison.Ordinal))
        {
            uint color = SectionColors.ForIndex(int.Parse(cmd.AsSpan(6)));
            await storage.Write(s => s.SetNotebookColor(id, color));
            await ReloadTreeAsync();
            return;
        }
        switch (cmd)
        {
            case "rename":
            {
                var name = await PromptAsync("Rename notebook", "Name", nb.Name);
                if (name is null) return;
                await storage.Write(s => s.RenameNotebook(id, name));
                await ReloadTreeAsync();
                return;
            }
            case "move-up":
            case "move-down":
            {
                int idx = _notebooks.FindIndex(n => n.Id == id);
                int swapIdx = cmd == "move-up" ? idx - 1 : idx + 1;
                if (idx >= 0 && swapIdx >= 0 && swapIdx < _notebooks.Count)
                {
                    var reordered = new List<NotebookInfo>(_notebooks);
                    (reordered[idx], reordered[swapIdx]) = (reordered[swapIdx], reordered[idx]);
                    await storage.Write(s => s.ReorderNotebooks(reordered.Select(n => n.Id).ToList()));
                }
                await ReloadTreeAsync();
                return;
            }
            case "defaults":
            {
                var result = await PageSetupDialogAsync(PageDefaults.ResolveNewPage(nb.Defaults, null), forDefaults: true);
                if (result is null) return;
                var d = ToDefaults(result.Value.Layout);
                await storage.Write(s => s.SetNotebookDefaults(id, d));
                await ReloadTreeAsync();
                ShowToast("New pages in this notebook will use these settings");
                return;
            }
            case "export":
            {
                if (_export is null || _engine is null) return;
                await StorePagesAsync();
                await RunExportAsync(() => _export.ExportNotebook(_engine, nb));
                return;
            }
            case "delete":
            {
                if (_notebooks.Count <= 1) { ShowToast("Keep at least one notebook"); return; }
                bool wasOpen = _notebook?.Id == id;
                long openBefore = wasOpen ? _pageId : 0;
                await StorePagesAsync();
                var nbSecIds = _sections.Where(s => s.NotebookId == id).Select(s => s.Id).ToHashSet();
                var nbPageIds = _pages.Where(p => nbSecIds.Contains(p.SectionId)).Select(p => p.Id).ToList();
                await storage.Write(s => s.DeleteNotebook(id));
                foreach (long pid in nbPageIds) ForgetDeleted(pid);
                await ReloadTreeAsync(focusNotebookId: wasOpen ? 0 : _notebook?.Id, focusSectionId: wasOpen ? 0 : _section?.Id, focusPageId: wasOpen ? 0 : _pageId);
                if (wasOpen)
                {
                    if (_section is { } s0) await SelectSectionAsync(s0, null);
                    else if (_notebook is { } nb0)
                    {
                        var (createdSec, firstPage) = await storage.Write(s =>
                        {
                            var sec = s.CreateSection(nb0.Id, null, "New Section", SectionColors.ForIndex(0));
                            var page = s.CreatePage(sec.Id, "", PageDefaults.ResolveNewPage(nb0.Defaults, sec.Defaults));
                            return (sec, page);
                        });
                        await ReloadTreeAsync(nb0.Id, createdSec.Id, firstPage.Id);
                        OpenPage(firstPage.Id);
                    }
                }
                OfferToBringBack(nb.Name, DeletedKind.Notebook, id, openBefore);
                return;
            }
        }
    }

    internal static PageDefaults ToDefaults(PageLayout l) => new()
    {
        Mode = l.Mode,
        Paper = l.Paper.Name,
        CustomWidthMm = l.Paper.Name == "Custom" ? l.Paper.WidthMm : null,
        CustomHeightMm = l.Paper.Name == "Custom" ? l.Paper.HeightMm : null,
        Landscape = l.Landscape,
        Background = l.Background,
    };

    // ---------------------------------------------------------------- lists & pickers

    private async Task<SectionInfo?> PickSectionAsync(string title)
    {
        var all = await _storage!.Read(s => s.ListNotebooks().SelectMany(nb => s.ListSections(nb.Id).Select(sec => (nb, sec))).ToList());
        var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (nb, sec) in all) combo.Items.Add($"{nb.Name} › {sec.Name}");
        if (all.Count > 0) combo.SelectedIndex = 0;
        var dialog = new ContentDialog { Title = title, Content = combo, PrimaryButtonText = "Move", CloseButtonText = "Cancel", XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, DefaultButton = ContentDialogButton.Primary };
        DesignTokens.ApplyDynamicAccentResources(dialog, Root.ActualTheme == ElementTheme.Dark);
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary && combo.SelectedIndex >= 0 ? all[combo.SelectedIndex].sec : null;
    }

    private async Task<NotebookInfo?> PickNotebookAsync(string title)
    {
        var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var nb in _notebooks) combo.Items.Add(nb.Name);
        if (_notebooks.Count > 0) combo.SelectedIndex = 0;
        var dialog = new ContentDialog { Title = title, Content = combo, PrimaryButtonText = "Move", CloseButtonText = "Cancel", XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, DefaultButton = ContentDialogButton.Primary };
        DesignTokens.ApplyDynamicAccentResources(dialog, Root.ActualTheme == ElementTheme.Dark);
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary && combo.SelectedIndex >= 0 ? _notebooks[combo.SelectedIndex] : null;
    }

    private async Task<string?> PromptAsync(string title, string label, string initial)
    {
        var box = new TextBox { Header = label, Text = initial, SelectionStart = 0, SelectionLength = initial.Length };
        var dialog = new ContentDialog { Title = title, Content = box, PrimaryButtonText = "OK", CloseButtonText = "Cancel", XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, DefaultButton = ContentDialogButton.Primary };
        DesignTokens.ApplyDynamicAccentResources(dialog, Root.ActualTheme == ElementTheme.Dark);
        dialog.Opened += (_, _) => box.Focus(FocusState.Programmatic);
        var r = await ShowDialogAsync(dialog);
        string text = box.Text.Trim();
        return r == ContentDialogResult.Primary && text.Length > 0 ? text : null;
    }
}
