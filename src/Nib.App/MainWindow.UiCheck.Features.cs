using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Nib.App.Ink;
using Nib.App.Services;
using Nib.App.Shell;
using Nib.App.Text;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Layout;
using Nib.Core.Model;
using Nib.Storage;

namespace Nib.App;

/// <summary>
/// The part of <c>--ui-check</c> for the recycle bin, search, backups and the other features added with them: each one is used
/// for real once and its surfaces are captured in every look. Set NIB_UI_CHECK=features to run only this part.
/// </summary>
public sealed partial class MainWindow
{
    private static bool OnlyFeatures => Environment.GetEnvironmentVariable("NIB_UI_CHECK") == "features";

    private static readonly (string Name, VisualStyle Style, ThemeMode Theme)[] s_looks =
    {
        ("fluent-dark", VisualStyle.Fluent, ThemeMode.Dark), ("fluent-light", VisualStyle.Fluent, ThemeMode.Light),
        ("aurora-dark", VisualStyle.Glass, ThemeMode.Dark), ("aurora-light", VisualStyle.Glass, ThemeMode.Light),
    };

    private async Task CheckFeaturesAsync(string folder, StringBuilder report)
    {
        report.AppendLine("== features");
        async Task Shot(string name)
        {
            using var shot = await CaptureWithPopupsAsync(null);
            await shot.SaveAsync(Path.Combine(folder, "f-" + name + ".png"));
        }
        void Check(string what, bool ok) => report.AppendLine($"  {(ok ? "ok  " : "FAIL")} {what}");

        Settings.NavigatorPinned = true;
        _navWantOpen = true;
        UseLook(VisualStyle.Fluent, ThemeMode.Dark);

        // ---- something to find, and something to restore
        var (sec, found, gone) = await _storage!.Write(s =>
        {
            var nb = s.CreateNotebook("Feature check", 0xFF8AA8E4);
            var a = s.CreateSection(nb.Id, null, "Biology", SectionColors.ForIndex(6));
            var b = s.CreateSection(nb.Id, null, "Old drafts", SectionColors.ForIndex(3));
            var p1 = s.CreatePage(a.Id, "Cells", PageDefaults.ResolveNewPage(null, null));
            var p2 = s.CreatePage(a.Id, "Deleted lecture", PageDefaults.ResolveNewPage(null, null));
            s.CreatePage(b.Id, "Draft", PageDefaults.ResolveNewPage(null, null));
            s.Save(new PageChangeSet
            {
                PageId = p1.Id,
                UpsertTexts = new[] { new TextContainer(IdGenerator.Next(), 1, 90, 900, 420, RichText.FromPlain("The mitochondrion is the powerhouse of the cell.\nOsmosis moves water across a membrane.")) },
            });
            s.DeleteSection(b.Id);
            return (a, p1, p2);
        });
        await ReloadTreeAsync(sec.NotebookId, sec.Id, gone.Id);
        OpenPage(gone.Id);
        await Task.Delay(400);
        await _storage.Write(s => { s.DeletePage(gone.Id); });
        _engine!.ForgetPage(gone.Id, deleted: true);
        _pageId = 0;
        await ReloadTreeAsync();
        OpenPage(_pages.First(p => p.SectionId != sec.Id).Id);

        // NIB_UI_PART picks one part while working on it.
        string? part = Environment.GetEnvironmentVariable("NIB_UI_PART");
        if (part is { Length: > 0 })
        {
            if (part == "performance") await CheckPerformanceTabAsync(Shot, Check);
            if (part == "aa") await CheckAntiAliasingAsync(folder, report);
            if (part == "grab") await CheckGrabbingAsync(folder, sec.Id, Shot, Check);
            if (part == "ruler") await CheckRulerAsync(folder, sec.Id, Shot, Check);
            if (part == "links") await CheckLinksAsync(sec.Id, found.Id, Shot, Check);
            if (part == "layers") await CheckLayersAsync(folder, sec.Id, Shot, Check);
            if (part == "split") await CheckSplitAsync(folder, sec.Id, Shot, Check);
            if (part == "flow") await CheckFlowAsync(folder, sec.Id, Shot, Check);
            if (part == "library") await CheckLibraryAsync(folder, sec.Id, Shot, Check);
            if (part == "writing") await CheckWritingAsync(folder, sec.Id, Shot, Check);
            if (part == "cards") { await CheckCardsAsync(folder, sec.Id, Shot, Check); await _engine!.UiCheckOnInk(e => report.AppendLine("       " + e.UiCheckTiles())); }
            if (part != "search") return;
        }

        foreach (var (look, style, theme) in s_looks)
        {
            UseLook(style, theme);
            await Task.Delay(300);
            var bin = RecycleBinAsync();
            await Task.Delay(700);
            await Shot(look + "-bin");
            HideDialogs();
            await bin;
            await OpenCommandPaletteAsync(PaletteTab.All, true);
            PaletteControl.UiCheckQuery("mem");
            await Task.Delay(500);
            await Shot(look + "-search");
            PaletteControl.Close(instant: true);
            await Task.Delay(150);
        }

        var hits = await _storage.Read(s => s.SearchText("osmosis water"));
        Check("search finds typed text", hits.Any(h => h.PageId == found.Id));
        await OpenTextHitAsync(hits.First(h => h.PageId == found.Id));
        await Task.Delay(900);
        Check("the result's page opened", _pageId == found.Id);
        await SavePageShotAsync(Path.Combine(folder, "f-search-result-page.png"));
        await _engine!.UiCheckOnInk(e => report.AppendLine("       " + e.UiCheckTiles()));
        await Task.Delay(1500);
        await SavePageShotAsync(Path.Combine(folder, "f-search-result-page2.png"));
        long? back = await _storage.Write(s => s.RestoreDeleted(DeletedKind.Page, gone.Id));
        await ReloadTreeAsync();
        await NavigateToPageAsync(gone.Id);
        await Task.Delay(500);
        Check("a deleted page comes back and opens", back == gone.Id && _pageId == gone.Id && _titlePageId == gone.Id);

        await CheckTextFormatAsync(found.Id, report, Shot, Check);
        await CheckPressureCurveAsync(Shot);
        await CheckCardsAsync(folder, sec.Id, Shot, Check);
        await CheckPerformanceTabAsync(Shot, Check);
        await CheckGrabbingAsync(folder, sec.Id, Shot, Check);
        await CheckRulerAsync(folder, sec.Id, Shot, Check);
        await CheckLibraryAsync(folder, sec.Id, Shot, Check);
        await CheckLinksAsync(sec.Id, found.Id, Shot, Check);
        await CheckLayersAsync(folder, sec.Id, Shot, Check);
        await CheckSplitAsync(folder, sec.Id, Shot, Check);
        await CheckWritingAsync(folder, sec.Id, Shot, Check);
        await CheckFlowAsync(folder, sec.Id, Shot, Check);

        string backups = Path.Combine(folder, "backups");
        string? made = await AutoBackup.RunIfDueAsync(new AppSettings { AutoBackupFolder = backups });
        Check("the daily backup is written", made is not null && new FileInfo(made).Length > 1000);
        Check("and only once a day", await AutoBackup.RunIfDueAsync(new AppSettings { AutoBackupFolder = backups }) is null);
    }

    private async Task CheckTextFormatAsync(long pageId, StringBuilder report, Func<string, Task> shot, Action<string, bool> check)
    {
        await NavigateToPageAsync(pageId);
        await Task.Delay(400);
        var page = await PageNowAsync();
        var box = page.Texts[0];
        _engine!.UiCheckEditText(box.Id);
        await Task.Delay(500);
        check("the text editor opened with its bar", _editor!.IsEditing && FormatBar.Visibility == Visibility.Visible);
        _editor.UiCheckSelect(4, 17); // "mitochondrion"
        _editor.FormatText(f =>
        {
            f.Bold = Microsoft.UI.Text.FormatEffect.On;
            f.Strikethrough = Microsoft.UI.Text.FormatEffect.On;
            f.Size = 18;
            f.Name = "Georgia";
            f.ForegroundColor = Colors2D.From(0xFFC62828);
            RichTextBridge.SetHighlight(f, 0xFFFFF29A);
        });
        _editor.UiCheckSelect(52, 52); // second paragraph
        _editor.SetParagraphKind(ParagraphKind.Bullet);
        _editor.ChangeIndent(1);
        _editor.UiCheckSelect(4, 17);
        foreach (var (look, style, theme) in s_looks)
        {
            UseLook(style, theme);
            await Task.Delay(350);
            await shot(look + "-format");
            if (look is "fluent-light" or "aurora-dark")
            {
                foreach (string which in new[] { "style", "font", "color", "highlight" })
                {
                    _formatBar!.UiCheckOpen(which);
                    await Task.Delay(500);
                    check($"{look}: the {which} popover keeps the text open", _editor.IsEditing);
                    await shot($"{look}-format-{which}");
                    foreach (var p in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)) p.IsOpen = false;
                    await Task.Delay(250);
                }
            }
        }
        _editor.Commit();
        await Task.Delay(400);
        var saved = (await PageNowAsync()).Texts.First(t => t.Id == box.Id).Text;
        var run = saved.Paragraphs[0].Runs.FirstOrDefault(r => r.Text == "mitochondrion");
        report.AppendLine("       runs: " + string.Join(" | ", saved.Paragraphs[0].Runs.Select(r => $"'{r.Text}' {r.Style}")));
        check("the formatting is kept on the page", run is { Style: { Bold: true, Strikethrough: true, SizePt: 18, Font: "Georgia", Color: 0xFFC62828, Highlight: 0xFFFFF29A } });
        check("bullets and indent are kept", saved.Paragraphs[1] is { Kind: ParagraphKind.Bullet, Indent: 1 });
        _engine.UiCheckEditText(box.Id);
        await Task.Delay(300);
        _editor.UiCheckSelect(4, 17);
        _editor.ClearFormatting();
        _editor.Commit();
        await Task.Delay(300);
        var plain = (await PageNowAsync()).Texts.First(t => t.Id == box.Id).Text;
        report.AppendLine("       runs: " + string.Join(" | ", plain.Paragraphs[0].Runs.Select(r => $"'{r.Text}' {r.Style}")));
        check("clear formatting leaves plain text", plain.Paragraphs[0].Runs.Length == 1 && plain.Paragraphs[0].Runs[0].Style == TextStyle.Default);
        check("opening and closing again changes nothing else", plain.Paragraphs[1] == saved.Paragraphs[1] || plain.Paragraphs[1] is { Kind: ParagraphKind.Bullet, Indent: 1 });
        check("the bar is gone", FormatBar.Visibility != Visibility.Visible || UiAnimator.IsHiding(FormatBar));
    }

    /// <summary>Linking words, typing around them, following the link, and the popover in every look.</summary>
    private async Task CheckLinksAsync(long sectionId, long target, Func<string, Task> shot, Action<string, bool> check)
    {
        long id = await _storage!.Write(s =>
        {
            long page = s.CreatePage(sectionId, "Links", PageDefaults.ResolveNewPage(null, null)).Id;
            s.Save(new PageChangeSet { PageId = page, UpsertTexts = new[] { new TextContainer(IdGenerator.Next(), 1, 90, 200, 420, RichText.FromPlain("Read about cells first.\nThen go on.")) } });
            return page;
        });
        await ReloadTreeAsync();
        await NavigateToPageAsync(id);
        await Task.Delay(1200);
        long box = (await PageNowAsync()).Texts[0].Id;
        _engine!.UiCheckEditText(box);
        await Task.Delay(500);
        _editor!.UiCheckSelect(11, 16); // "cells"
        _editor.SetLink(PageLink.To(target), "unused");
        _editor.UiCheckSelect(0, 0);
        _editor.UiCheckType("Please: ");
        check("a link follows its words while typing", _editor.LinkAtCaret() is null && Linked(_editor.UiCheckText()) == "cells");
        _editor.UiCheckSelect(21, 21);
        foreach (var (look, style, theme) in s_looks)
        {
            UseLook(style, theme);
            await Task.Delay(350);
            _formatBar!.UiCheckOpen("link");
            await Task.Delay(600);
            check($"{look}: the link popover keeps the text open", _editor.IsEditing);
            await shot(look + "-link");
            ClosePopups();
            await Task.Delay(250);
        }
        _editor.Commit();
        await Task.Delay(500);
        var text = (await PageNowAsync()).Texts.First(t => t.Id == box).Text;
        check("the link is saved with the text", Linked(text) == "cells" && TextLinks.Of(text)[0].Link == PageLink.To(target));
        _engine.UiCheckEditText(box);
        await Task.Delay(400);
        _editor.UiCheckSelect(21, 21);
        check("the caret finds the link", _editor.LinkAtCaret() == PageLink.To(target));
        _editor.RemoveLink();
        _editor.Commit();
        await Task.Delay(400);
        text = (await PageNowAsync()).Texts.First(t => t.Id == box).Text;
        check("removing the link leaves plain words", TextLinks.Of(text).Count == 0 && text.Paragraphs[0].Runs.Length == 1);
        OpenLink(PageLink.To(target));
        await Task.Delay(900);
        check("a page link opens the page", _pageId == target);

        static string Linked(RichText t) => TextLinks.Of(t) is [var s] ? t.PlainText.Substring(s.Start, s.End - s.Start) : "";
    }

    private async Task CheckPressureCurveAsync(Func<string, Task> shot)
    {
        foreach (var (look, style, theme) in s_looks)
        {
            UseLook(style, theme);
            await Task.Delay(250);
            var pen = PenPreset.DefaultFavorites()[0] with
            {
                Width = 6,
                Dynamics = new PenDynamics { Curve = new PressureCurve(PressureCurveKind.Custom, new[] { (0f, 0f), (0.3f, 0.12f), (0.62f, 0.8f), (1f, 1f) }) },
            };
            var flyout = ToolFlyouts.ForPenPopover(new List<PenPreset> { pen }, 0, (_, _) => { }, _ => { }, () => 0, _ => { });
            flyout.ShowAt(PageHost);
            await Task.Delay(300);
            if (flyout.Content is Microsoft.UI.Xaml.Controls.ScrollViewer { Content: Microsoft.UI.Xaml.Controls.StackPanel root } scroll)
            {
                if (root.Children[^1] is Microsoft.UI.Xaml.Controls.Expander e) e.IsExpanded = true;
                await Task.Delay(500);
                scroll.ChangeView(null, 420, null, true);
            }
            await Task.Delay(400);
            await shot(look + "-curve");
            flyout.Hide();
            await Task.Delay(200);
        }
    }

    /// <summary>Sticky notes, pictures, tape and a PDF to write on.</summary>
    private async Task CheckCardsAsync(string folder, long sectionId, Func<string, Task> shot, Action<string, bool> check)
    {
        var engine = _engine!;
        long id = await _storage!.Write(s => s.CreatePage(sectionId, "Cards", PageDefaults.ResolveNewPage(null, null)).Id);
        await ReloadTreeAsync();
        await NavigateToPageAsync(id);
        await Task.Delay(400);

        // a picture with a hard edge in each quarter, so turning and cropping show
        var px = new byte[640 * 400 * 4];
        for (int y = 0; y < 400; y++)
            for (int x = 0; x < 640; x++)
            {
                int i = (y * 640 + x) * 4;
                (px[i], px[i + 1], px[i + 2], px[i + 3]) = ((byte)(x * 255 / 640), (byte)(y < 200 ? 170 : 90), (byte)(x < 320 ? 230 : 70), (byte)255);
            }
        byte[] png = new Nib.Core.Export.ExportImage(640, 400, px).ToPng();
        {
            // Pasting and dropping, with a package that never goes near the real clipboard.
            string file = Path.GetFullPath(Path.Combine(folder, "dropped.png"));
            await File.WriteAllBytesAsync(file, png);
            var item = await Windows.Storage.StorageFile.GetFileFromPathAsync(file);
            var files = new Windows.ApplicationModel.DataTransfer.DataPackage();
            files.SetStorageItems(new[] { item });
            bool dropped = await AddFromAsync(files.GetView(), null);
            var picture = new Windows.ApplicationModel.DataTransfer.DataPackage();
            picture.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(item));
            bool pasted = await AddFromAsync(picture.GetView(), null);
            await Task.Delay(400);
            check("a dropped file and a pasted picture are added", dropped && pasted && (await PageNowAsync()).Images.Count == 2);
            engine.Undo();
            engine.Undo();
            await Task.Delay(300);
        }
        check("a picture is added", await AddPicturesAsync(new (byte[], string?)[] { (png, "colors.png") }, null) == 0);
        check("a file that is no picture is refused", await AddPicturesAsync(new (byte[], string?)[] { (new byte[] { 1, 2, 3 }, "x.png") }, null) == 1);
        await Task.Delay(700);
        var page = await PageNowAsync();
        check("it is on the page and selected", page.Images.Count == 1 && engine.SelectionInfo.SinglePicture == page.Images[0].Id && SelectionBar.Visibility == Visibility.Visible);
        await shot("picture-bar");
        var start = page.Images[0];
        engine.BeginCrop();
        await engine.UiCheckOnInk(e => e.UiCheckCrop(0, new System.Numerics.Vector2(start.Frame.Width * 0.25f, start.Frame.Height * 0.25f)));
        await Task.Delay(500);
        check("the crop bar shows", engine.SelectionInfo.Cropping);
        await SavePageShotAsync(Path.Combine(folder, "f-crop.png"));
        await shot("crop-bar");
        engine.EndCrop(keep: true);
        await engine.UiCheckOnInk(e => e.UiCheckDragSelection(new System.Numerics.Vector2(120, 330)));
        page = await PageNowAsync();
        check("the picture was cropped and moved", Math.Abs(page.Images[0].Crop.Left - 0.25f) < 0.01f && page.Images[0].Frame.Top > start.Frame.Top + 300);
        engine.Deselect();

        // notes: a new one by tapping, one typed in, one over the picture
        SelectTool(ToolKind.Note);
        var spot = new System.Numerics.Vector2(190, 190);
        await engine.UiCheckOnInk(e => e.UiCheckNoteAt(spot));
        await Task.Delay(500);
        check("a tap opens a new note", _editor!.IsEditing);
        _editor.Commit();
        await Task.Delay(250);
        check("an empty note stays", (await PageNowAsync()).Texts.Count(t => t.IsNote) == 1);
        await engine.UiCheckOnInk(e =>
        {
            for (int i = 0; i < TextContainer.NoteColors.Length - 1; i++)
                e.UiCheckExecute(p => new Nib.Core.Editing.TextCommand("Note", null, TextContainer.Note(IdGenerator.Next(), p.NextZ(), 330 + i % 2 * 215, 90 + i / 2 * 215, TextContainer.NoteColors[i + 1],
                    RichText.FromPlain(i == 1 ? "Ask about the exam\nBring the blue folder" : "Osmosis: water moves to the side with more salt"))));
        });
        await Task.Delay(400);
        SelectTool(ToolKind.Tape);
        await engine.UiCheckOnInk(e => { e.UiCheckTape(new(80, 330), new(290, 336)); e.UiCheckTape(new(80, 380), new(290, 380)); e.UiCheckTapeAt(new(150, 380)); });
        page = await PageNowAsync();
        check("tape is on the page", page.Strokes.Count(s => s.IsTape) == 2);
        SelectTool(ToolKind.Lasso);
        bool hit = false;
        await engine.UiCheckOnInk(e => hit = e.UiCheckSelectAt(spot));
        await Task.Delay(400);
        check("a tap with the lasso takes the note", hit && engine.SelectionInfo is { Notes: 1, Strokes: 0, Texts: 0 });
        engine.SetNoteColor(TextContainer.NoteColors[5]);
        await Task.Delay(200);
        check("its color changes", (await PageNowAsync()).Texts.Any(t => t.Paper == TextContainer.NoteColors[5] && t.Text.IsBlank));

        foreach (var (look, style, theme) in s_looks)
        {
            UseLook(style, theme);
            foreach (bool dark in new[] { false, true })
            {
                engine.SetDarkMode(dark, false);
                await Task.Delay(500);
                await SavePageShotAsync(Path.Combine(folder, $"f-{look}-cards-{(dark ? "darkpage" : "lightpage")}.png"));
            }
            await shot(look + "-note-bar");
            foreach (var (kind, name) in new[] { (ToolKind.Note, "note"), (ToolKind.Tape, "tape") })
            {
                ShowToolSettings(kind, 0, EdgeToolbarHost);
                await Task.Delay(400);
                await shot($"{look}-{name}-colors");
                _toolFlyout?.Hide();
                await Task.Delay(200);
            }
            ShowInsertMenu(EdgeToolbarHost);
            await Task.Delay(400);
            await shot(look + "-insert");
            ClosePopups();
            await Task.Delay(200);
            var first = (await PageNowAsync()).Texts.First(t => !t.Text.IsBlank);
            engine.UiCheckEditText(first.Id);
            await Task.Delay(500);
            await shot(look + "-note-edit");
            await SavePageShotAsync(Path.Combine(folder, $"f-{look}-note-edit-page.png"));
            _editor!.Commit();
            SelectTool(ToolKind.Lasso);
            await Task.Delay(200);
            await engine.UiCheckOnInk(e => e.UiCheckSelectAt(spot));
            await Task.Delay(200);
        }
        engine.SetDarkMode(true, true);
        await Task.Delay(400);
        await SavePageShotAsync(Path.Combine(folder, "f-cards-oled.png"));
        engine.SetDarkMode(_darkPages, Settings.OledBlackPages);

        // exports and a PDF to write on, made from this very page
        page = await PageNowAsync();
        string pdfFile = Path.Combine(folder, "cards.pdf");
        using (var f = File.Create(pdfFile))
            await Task.Run(() => Nib.Core.Export.PdfExporter.Export(new[] { page, page }, f, new Nib.Core.Export.PdfExportOptions { Title = "Cards" },
                new GlyphOutliner(Microsoft.Graphics.Canvas.CanvasDevice.GetSharedDevice(), _tags), images: new ImageStore.Exporter(_pictures!)));
        var sheets = Nib.Core.Export.PdfExporter.Paginate(page, new Nib.Core.Export.PdfExportOptions());
        await PngExporter.WriteSheetAsync(page, sheets[0], true, 96, _tags, Path.Combine(folder, "f-cards-export.png"), _pictures);
        await ImportPdfAsync(await File.ReadAllBytesAsync(pdfFile), "Cards as PDF");
        await Task.Delay(1500);
        page = await PageNowAsync();
        check("the PDF became pages", page.Images is [{ IsPdf: true, Locked: true }] && _section?.Name == "Cards as PDF" && _pages.Count(p => p.SectionId == _section.Id) == 2);
        foreach (bool dark in new[] { false, true })
        {
            engine.SetDarkMode(dark, false);
            await Task.Delay(1200);
            await SavePageShotAsync(Path.Combine(folder, $"f-pdf-{(dark ? "dark" : "light")}.png"));
        }
        engine.SetDarkMode(_darkPages, Settings.OledBlackPages);
        await ImportPdfAsync(new byte[] { 1, 2, 3 }, "broken");
        check("a broken PDF is refused", _section?.Name == "Cards as PDF");
    }

    /// <summary>Sticky notes and tape by mouse, finger and keys: moving, selecting, opening and deleting them.</summary>
    private async Task CheckGrabbingAsync(string folder, long sectionId, Func<string, Task> shot, Action<string, bool> check)
    {
        var engine = _engine!;
        long id = await _storage!.Write(s => s.CreatePage(sectionId, "Grabbing", PageDefaults.ResolveNewPage(null, null)).Id);
        await ReloadTreeAsync();
        await NavigateToPageAsync(id);
        await Task.Delay(1000);
        if (_toolbar.RulerOn) ToggleRuler();
        SelectTool(ToolKind.Pen);
        var mid = new System.Numerics.Vector2((float)InkPanel.ActualWidth / 2, (float)InkPanel.ActualHeight / 2);
        System.Numerics.Vector2 V(float x, float y) => new(x, y);
        System.Numerics.Vector2[] Line(System.Numerics.Vector2 a, System.Numerics.Vector2 b, int n = 12) => Enumerable.Range(0, n + 1).Select(i => System.Numerics.Vector2.Lerp(a, b, i / (float)n)).ToArray();
        async Task<bool> Until(Func<Task<bool>> ok)
        {
            for (int i = 0; i < 20; i++) { if (await ok()) return true; await Task.Delay(50); }
            return false;
        }
        async Task<TextContainer> Note() => (await PageNowAsync()).Texts.First(t => t.IsNote);

        var note = engine.UiCheckView.ToPage(mid.X, mid.Y);
        long noteId = 0;
        await engine.UiCheckOnInk(e => e.UiCheckExecute(p => new Nib.Core.Editing.TextCommand("Note", null,
            TextContainer.Note(noteId = IdGenerator.Next(), p.NextZ(), note.X - 60, note.Y - 60, TextContainer.NoteColors[0], RichText.FromPlain("Drag me", TextStyle.Default)))));
        await engine.UiCheckMouse(Line(mid - V(20, 0), mid + V(40, 6))); // writing on the note
        await Until(async () => (await PageNowAsync()).Strokes.Count == 1);

        SelectTool(ToolKind.Note);
        var was = await Note();
        float inkWas = (await PageNowAsync()).Strokes[0].Bounds.Left;
        await engine.UiCheckMouse(Line(mid, mid + V(90, 60)));
        check("dragging a note with the note tool moves it, with the writing on it", await Until(async () => (await Note()).X > was.X + 20 && (await PageNowAsync()).Strokes[0].Bounds.Left > inkWas + 20));
        var at = mid + V(90, 60);
        check("it is selected then", engine.SelectionInfo is { Notes: 1 } && engine.SelectionInfo.EditableText == noteId && !_editor!.IsEditing);
        await engine.UiCheckMouse(new[] { at });
        check("a tap on the selected note opens it", await Until(() => Task.FromResult(_editor!.IsEditing)));
        await shot("note-open");
        _editor!.Commit(select: true);
        await Task.Delay(300);
        check("leaving the note keeps it selected", engine.SelectionInfo.Notes == 1 && SelectionBar.Visibility == Visibility.Visible);
        RunAction("Delete");
        check("Delete removes the note and its writing", await Until(async () => await PageNowAsync() is { Texts.Count: 0, Strokes.Count: 0 }));
        RunAction("Undo");
        check("undo brings them back", await Until(async () => await PageNowAsync() is { Texts.Count: 1, Strokes.Count: 1 }));
        await engine.UiCheckMouse(new[] { mid - V(330, 200) }); // lets go, and puts no new note there
        await Task.Delay(200);
        if ((await PageNowAsync()).Texts.Count > 1 || _editor.IsEditing) { _editor.Commit(); await Task.Delay(200); engine.Undo(); await Task.Delay(200); }

        // fingers that only scroll otherwise
        bool fingerWas = Settings.TouchDraws;
        Settings.TouchDraws = false;
        SelectTool(ToolKind.Note);
        await Task.Delay(100);
        was = await Note();
        var view = engine.UiCheckView;
        var steps = Line(at, at - V(100, 30));
        await engine.UiCheckTouch(steps.Select((p, i) => (1u, i == 0 ? 'd' : 'm', p)).Append((1u, 'u', steps[^1])).ToArray());
        check("a finger drags a note", await Until(async () => (await Note()).X < was.X - 20) && engine.UiCheckView.Equals(view));
        at -= V(100, 30);
        SelectTool(ToolKind.Pen);
        engine.Deselect();
        await Task.Delay(100);
        was = await Note();
        steps = Line(at, at - V(0, 80));
        await engine.UiCheckTouch(steps.Select((p, i) => (2u, i == 0 ? 'd' : 'm', p)).Append((2u, 'u', steps[^1])).ToArray());
        await Task.Delay(700);
        check("with the pen a finger still scrolls", (await Note()).X == was.X && !engine.UiCheckView.Equals(view));
        engine.ZoomPreset(Nib.Core.Input.ZoomPreset.Actual);
        await Task.Delay(700);
        view = engine.UiCheckView;
        was = await Note();
        var held = view.ToScreen(was.NoteRect.CenterX, was.NoteRect.CenterY);
        await engine.UiCheckTouch((3u, 'd', held));
        await Task.Delay(800);
        check("holding a finger on a note selects it", engine.SelectionInfo.Notes == 1);
        await engine.UiCheckTouch((3u, 'u', held));
        await shot("note-held");
        ClosePopups();
        engine.Deselect();
        await Task.Delay(200);

        // tape
        SelectTool(ToolKind.Tape);
        await engine.UiCheckMouse(Line(mid + V(-200, 150), mid + V(120, 150)));
        check("the tape tool sticks tape", await Until(async () => (await PageNowAsync()).Strokes.Count(s => s.IsTape) == 1));
        engine.Deselect();
        await Task.Delay(100);
        await engine.UiCheckMouse(new[] { mid + V(-40, 150) });
        await Task.Delay(300);
        check("a tap with the tape tool selects tape", engine.SelectionInfo is { Tapes: 1, Strokes: 0 } && SelectionBar.Visibility == Visibility.Visible);
        await shot("tape-bar");
        engine.SetTapeColor(Nib.Core.Ink.TapeStrip.Colors[2]);
        check("tape changes color", await Until(async () => (await PageNowAsync()).Strokes.Any(s => s.IsTape && s.Color == Nib.Core.Ink.TapeStrip.Colors[2])));
        var strip = (await PageNowAsync()).Strokes.First(s => s.IsTape).Bounds;
        await engine.UiCheckMouse(Line(mid + V(-40, 150), mid + V(-40, 190)));
        check("tape can be dragged", await Until(async () => (await PageNowAsync()).Strokes.First(s => s.IsTape).Bounds.Top > strip.Top + 15));
        RunAction("Delete");
        check("Delete removes tape", await Until(async () => (await PageNowAsync()).Strokes.All(s => !s.IsTape)));
        engine.Undo();
        await Until(async () => (await PageNowAsync()).Strokes.Any(s => s.IsTape));
        SelectTool(ToolKind.Eraser);
        await engine.UiCheckMouse(Line(mid + V(-40, 185), mid + V(0, 190)));
        check("the eraser rubs tape off", await Until(async () => (await PageNowAsync()).Strokes.All(s => !s.IsTape)));

        // the rest of the keys
        SelectTool(ToolKind.Lasso);
        RunAction("SelectAll");
        check("select all", await Until(() => Task.FromResult(engine.SelectionInfo is { Notes: 1, Strokes: 1 })));
        was = await Note();
        engine.NudgeSelection(0, 20);
        check("arrow keys move the selection", await Until(async () => (await Note()).Y > was.Y + 5));
        RunAction("Duplicate");
        check("duplicate", await Until(async () => await PageNowAsync() is { Texts.Count: 2, Strokes.Count: 2 }));
        engine.Deselect();
        var keys = new HashSet<(Windows.System.VirtualKeyModifiers, Windows.System.VirtualKey)>();
        check("no two default shortcuts are the same", KeyMap.Resolve(new Dictionary<string, string>()).All(k => keys.Add((k.Modifiers, k.Key))));
        RunAction("ToolNote");
        check("a tool key picks the tool", CurrentToolState().Kind == ToolKind.Note);
        Settings.TouchDraws = fingerWas;

        // the ruler with fingers: the page stays where it is
        SelectTool(ToolKind.Pen);
        if (!_toolbar.RulerOn) ToggleRuler();
        await Task.Delay(300);
        view = engine.UiCheckView;
        async Task Fingers(string what, Func<Nib.Core.Input.Ruler, Nib.Core.Input.Ruler, bool> ok, params (uint, char, System.Numerics.Vector2)[] s)
        {
            var before = engine.UiCheckRuler!.Value;
            await engine.UiCheckTouch(s);
            await Task.Delay(120);
            check(what, engine.UiCheckRuler is { } after && ok(before, after) && engine.UiCheckView.Equals(view));
        }
        var c = engine.UiCheckRuler!.Value.Center;
        await Fingers("one finger moves the ruler, not the page", (a, b) => Math.Abs(b.Center.X - a.Center.X - 60) < 1 && b.Angle == a.Angle,
            Line(c + V(80, 0), c + V(140, 40)).Select((p, i) => (5u, i == 0 ? 'd' : 'm', p)).Append((5u, 'u', c + V(140, 40))).ToArray());
        c = engine.UiCheckRuler!.Value.Center;
        await Fingers("a finger beside the ruler and then one on it hold it together", (a, b) => b.Center.Y < a.Center.Y - 20,
            new[] { (6u, 'd', c + V(-120, 90)), (7u, 'd', c + V(100, 0)) }.Concat(Enumerable.Range(1, 12).SelectMany(i => new[] { (6u, 'm', c + V(-120, 90 - i * 4)), (7u, 'm', c + V(100, -i * 4)) }))
                .Append((6u, 'u', c + V(-120, 42))).Append((7u, 'u', c + V(100, -48))).ToArray());
        c = engine.UiCheckRuler!.Value.Center;
        await Fingers("a third finger or a palm does nothing", (a, b) => a == b,
            (8u, 'd', c + V(-90, 0)), (9u, 'd', c + V(90, 0)), (10u, 'd', c + V(0, 160)), (10u, 'm', c + V(0, 240)), (10u, 'm', c + V(60, 300)), (10u, 'u', c + V(60, 300)), (8u, 'u', c + V(-90, 0)), (9u, 'u', c + V(90, 0)));
        ToggleRuler();

        // the toolbar follows its settings at once
        var items = Settings.ToolbarItems;
        Settings.ToolbarItems = ToolbarLayout.Normalize(items.Where(i => i != "eraser").Append("layers"));
        ApplyDock(Settings.ToolbarDock);
        check("a changed button list shows at once", !_toolbar.Items.Contains("eraser") && _toolbar.Items.Contains("layers"));
        Settings.ToolbarItems = items;
        ApplyDock(Settings.ToolbarDock);
        check("and back", _toolbar.Items.SequenceEqual(ToolbarLayout.Normalize(items)));
        SelectTool(ToolKind.Pen);
    }

    /// <summary>Templates, saved elements and page previews.</summary>
    private async Task CheckLibraryAsync(string folder, long sectionId, Func<string, Task> shot, Action<string, bool> check)
    {
        var engine = _engine!;
        long week = await _storage!.Write(s =>
        {
            var like = PageDefaults.ResolveNewPage(null, null);
            long last = 0;
            foreach (var t in PageTemplates.BuiltIn.Skip(4)) last = s.CreatePageFrom(sectionId, t.Name, t.Make(like)).Id;
            return last;
        });
        await ReloadTreeAsync();
        await NavigateToPageAsync(week);
        await Task.Delay(1200);
        // Select everything that can be selected on a page with ink and save it as an element.
        await engine.UiCheckOnInk(e => e.UiCheckExecute(p =>
        {
            var ink = new List<Stroke>();
            WriteHello(ink, 120, 220);
            return new Nib.Core.Editing.StrokesCommand("Ink", null, ink.Select(x => x.Transformed(System.Numerics.Matrix3x2.Identity, x.Id, p.NextZ())).ToArray());
        }));
        await engine.UiCheckOnInk(e => e.UiCheckSelectAll());
        await SaveAsElementAsync();
        var saved = await _storage.Read(s => s.ListSnippets(SnippetKind.Element));
        var sel = await engine.SelectedContentAsync();
        check($"a selection is saved as an element (selected {sel.Strokes.Count}, on page {(await PageNowAsync()).Strokes.Count}, page {_pageId == week})", saved.Count >= 1);
        int before = (await PageNowAsync()).Strokes.Count;
        var content = (await _storage.Read(s => s.LoadSnippet(saved[0].Id)))!;
        engine.InsertContent(content);
        await Task.Delay(200);
        check("and can be put on a page again", (await PageNowAsync()).Strokes.Count == before + content.Strokes.Count);
        await SaveAsTemplateForCheckAsync(week);
        Directory.CreateDirectory(Path.Combine(folder, "templates"));
        foreach (var t in PageTemplates.BuiltIn)
            if (await _pagePictures!.ContentAsync(t.Make(PageDefaults.ResolveNewPage(null, null)), 240, 320, new PageLook(false, false, 0)) is { } png)
                await File.WriteAllBytesAsync(Path.Combine(folder, "templates", t.Key + ".png"), png);
        Settings.PageThumbnails = true;
        NavigatorControl.SetThumbnails(true);
        NavigatorControl.SwitchView(NavigatorView.Notebooks); // the whole check leaves another list open
        foreach (var (look, style, theme) in s_looks)
        {
            UseLook(style, theme);
            await Task.Delay(1800);
            await shot(look + "-previews");
            var open = NewPageFromTemplateAsync();
            await Task.Delay(1800);
            await shot(look + "-templates");
            HideDialogs();
            await open;
            var designing = DesignTemplateAsync(PageDefaults.ResolveNewPage(null, null));
            await Task.Delay(1200);
            await shot(look + "-design");
            HideDialogs();
            await designing;
            await ShowElementsAsync(EdgeToolbarHost);
            await Task.Delay(700);
            await shot(look + "-elements");
            _toolFlyout?.Hide();
            await Task.Delay(150);
        }
        double dpi = Root.XamlRoot.RasterizationScale;
        int key = Look.Key ^ ((int)(60 * dpi) * 4099 + (int)(80 * dpi));
        check("page previews are stored", await _storage.Read(s => s.GetThumb(week, key)) is { Length: > 100 });
        NavigatorControl.SetThumbnails(false);
        Settings.PageThumbnails = false;
    }

    private Task<long> SaveAsTemplateForCheckAsync(long pageId) => _storage!.Write(s =>
    {
        var p = s.LoadPage(pageId)!;
        return s.SaveSnippet(SnippetKind.Template, "My board", new PageContent(p.Layout, p.Strokes.ToArray(), p.Texts.ToArray(), p.Images.ToArray()));
    });

    /// <summary>The ruler and arrows, drawn with real pointer events through the engine.</summary>
    /// <summary>Writing on a second layer, hiding, locking, deleting and undoing, and the panel in every look.</summary>
    private async Task CheckLayersAsync(string folder, long sectionId, Func<string, Task> shot, Action<string, bool> check)
    {
        var engine = _engine!;
        long id = await _storage!.Write(s => s.CreatePage(sectionId, "Layers", PageDefaults.ResolveNewPage(null, null)).Id);
        await ReloadTreeAsync();
        await NavigateToPageAsync(id);
        await Task.Delay(1200);
        if (_toolbar.RulerOn) ToggleRuler();
        SelectTool(ToolKind.Pen);
        async Task WriteAsync(float y)
        {
            var mid = new System.Numerics.Vector2((float)InkPanel.ActualWidth / 2, (float)InkPanel.ActualHeight / 2 + y);
            await engine.UiCheckMouse(Enumerable.Range(0, 40).Select(i => mid + new System.Numerics.Vector2(-160 + i * 8, MathF.Sin(i * 0.5f) * 14)).ToArray());
            await Task.Delay(250);
        }
        await WriteAsync(0);
        var now = (await engine.AddLayerAsync())!;
        int top = now.Active;
        await WriteAsync(60);
        var page = await PageNowAsync();
        check("ink goes to the new layer", now.Layers.Count == 2 && page.Strokes.Count == 2 && page.Strokes[0].Layer != top && page.Strokes[1].Layer == top);
        await engine.ChangeLayerAsync(top, l => l with { Locked = true, Name = "Answers" });
        await WriteAsync(120);
        check("a locked layer takes no ink", (await PageNowAsync()).Strokes.Count == 2);
        foreach (var (look, style, theme) in s_looks)
        {
            UseLook(style, theme);
            await Task.Delay(350);
            ShowLayers(true);
            await Task.Delay(1200);
            await shot(look + "-layers");
        }
        var rows = _layers!.UiCheckRows;
        check("the layers panel lists the top layer first, each with a picture", rows.Names.SequenceEqual(new[] { "Answers", "Layer 1" }) && rows.Pictures == 2);
        check("the page made room for the panel", LayersRightCol.Width.Value > 0 && PageHost.ActualWidth < ContentColumn.ActualWidth - 200);
        var copied = (await engine.DuplicateLayerAsync(0))!;
        page = await PageNowAsync();
        check("a layer is copied with its ink", copied.Layers.Count == 3 && page.Strokes.Count == 3 && page.Strokes.Count(s => s.Layer == copied.Active) == 1);
        await engine.MergeLayerDownAsync(copied.Active);
        page = await PageNowAsync();
        check("merging puts the ink on the layer below", PageLayers.Of(page.Layout).Count == 2 && page.Strokes.Count(s => s.Layer == 0) == 2);
        engine.Undo();
        engine.Undo();
        await Task.Delay(300);
        check("undo takes copying and merging back", (await PageNowAsync()).Strokes.Count == 2 && _layers.UiCheckRows.Names.Length == 2);
        ToggleLayers();
        check("the panel closes again", !LayersOpen && LayersRightCol.Width.Value == 0);
        await engine.ChangeLayerAsync(top, l => l with { Hidden = true });
        await Task.Delay(400);
        await SavePageShotAsync(Path.Combine(folder, "f-layer-hidden.png"));
        await engine.DeleteLayerAsync(top);
        check("deleting a layer takes its ink along", (await PageNowAsync()).Strokes.Count == 1);
        engine.Undo();
        await Task.Delay(300);
        page = await PageNowAsync();
        check("undo brings both back", page.Strokes.Count == 2 && PageLayers.Of(page.Layout) is { Count: 2 } l2 && l2[1].Name == "Answers");
    }

    /// <summary>Two pages side by side: writing on both, undo on the one used last, and pages changing places without losing anything.</summary>
    /// <summary>Deleting and bringing back, where bars go, and the dialogs' other states.</summary>
    private async Task CheckFlowAsync(string folder, long sectionId, Func<string, Task> shot, Action<string, bool> check)
    {
        var id = await _storage!.Write(s => s.CreatePage(sectionId, "Flow", PageDefaults.ResolveNewPage(null, null)).Id);
        await ReloadTreeAsync();
        await NavigateToPageAsync(id);
        await Task.Delay(900);
        if (_toolbar.RulerOn) ToggleRuler();
        SelectTool(ToolKind.Pen);
        static System.Numerics.Vector2[] Wave(float x, float y) => Enumerable.Range(0, 40).Select(i => new System.Numerics.Vector2(x + i * 5, y + MathF.Sin(i * 0.5f) * 12)).ToArray();
        foreach (var (look, style, theme) in s_looks)
        {
            UseLook(style, theme);
            await Task.Delay(250);
            await _engine!.UiCheckMouse(Wave(150, 300)); // not stored yet when the page goes
            int ink = (await PageNowAsync()).Strokes.Count;
            await PageCommandAsync(_pages.First(p => p.Id == id), "delete");
            await Task.Delay(500);
            check(look + ": deleting a page offers Undo", _pageId != id && Toast.Visibility == Visibility.Visible && ToastAction.Visibility == Visibility.Visible && Toast.IsHitTestVisible);
            await shot(look + "-undo");
            Press(ToastAction);
            await Task.Delay(1200);
            check(look + ": Undo brings it back with the newest ink", _pageId == id && (await PageNowAsync()).Strokes.Count == ink);

            // a selection just below the toolbar
            SelectTool(ToolKind.Lasso);
            await _engine.UiCheckOnInk(e => e.UiCheckSelectAll());
            await Task.Delay(200);
            await _engine.UiCheckOnInk(e => e.UiCheckDragSelection(new System.Numerics.Vector2(0, -190)));
            await Task.Delay(500);
            check(look + ": the selection bar is not under the toolbar", SelectionBar.Visibility == Visibility.Visible && !UnderToolbar(_lastSelLeft, _lastSelTop, SelectionBar.ActualWidth, SelectionBar.ActualHeight));
            await shot(look + "-bar-top");
            await _engine.UiCheckOnInk(e => e.UiCheckDragSelection(new System.Numerics.Vector2(0, 190)));
            _engine.Deselect();
            SelectTool(ToolKind.Pen);

            var bin = RecycleBinAsync();
            await Task.Delay(600);
            var remove = InPopups<Button>(b => (AutomationProperties.GetName(b) ?? "").EndsWith(" for good")).FirstOrDefault();
            if (remove is not null) Press(remove);
            await Task.Delay(250);
            await shot(look + "-bin-ask");
            HideDialogs();
            await bin;
        }
        var section = await _storage.Write(s => { var made = s.CreateSection(_notebook!.Id, null, "Short lived", SectionColors.ForIndex(2)); s.CreatePage(made.Id, "Inside", PageDefaults.ResolveNewPage(null, null)); return made; });
        await ReloadTreeAsync();
        await SectionCommandAsync(_sections.First(x => x.Id == section.Id), "delete");
        bool gone = _sections.All(x => x.Id != section.Id);
        Press(ToastAction);
        await Task.Delay(700);
        check("a deleted section comes back with its page", gone && _sections.Any(x => x.Id == section.Id) && _pages.Any(p => p.SectionId == section.Id));

        var book = await _storage.Write(s => { var made = s.CreateNotebook("Short lived book", 0xFF8AA8E4); var sec = s.CreateSection(made.Id, null, "One", SectionColors.ForIndex(1)); s.CreatePage(sec.Id, "Inside too", PageDefaults.ResolveNewPage(null, null)); return made; });
        await ReloadTreeAsync();
        await NotebookCommandAsync(book.Id, "delete");
        gone = _notebooks.All(x => x.Id != book.Id);
        Press(ToastAction);
        await Task.Delay(700);
        check("a deleted notebook comes back with its sections", gone && _notebooks.Any(x => x.Id == book.Id) && _sections.Any(x => x.NotebookId == book.Id));

        // The toolbar goes to each edge and back, and the bar of a selection keeps clear of it there too.
        var dock = Settings.ToolbarDock;
        foreach (var edge in new[] { DockSide.Bottom, DockSide.Left, DockSide.Right, DockSide.Top })
        {
            ApplyDock(edge, animate: false);
            await Task.Delay(300);
            SelectTool(ToolKind.Lasso);
            await _engine!.UiCheckOnInk(e => e.UiCheckSelectAll());
            await Task.Delay(400);
            check($"toolbar {edge}: the selection bar keeps clear of it", !UnderToolbar(_lastSelLeft, _lastSelTop, SelectionBar.ActualWidth, SelectionBar.ActualHeight));
            _engine.Deselect();
        }
        ApplyDock(dock, animate: false);

        await _storage.Write(s => { s.PurgeDeletedBefore(null); });
        foreach (var (look, style, theme) in s_looks)
        {
            UseLook(style, theme);
            await Task.Delay(250);
            var bin = RecycleBinAsync();
            await Task.Delay(600);
            await shot(look + "-bin-empty");
            HideDialogs();
            await bin;
        }
    }

    private static void Press(Button b) =>
        ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(b)).Invoke();

    private List<T> InPopups<T>(Func<T, bool> want) where T : DependencyObject
    {
        var found = new List<T>();
        void Look(DependencyObject o)
        {
            if (o is T t && want(t)) found.Add(t);
            for (int i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(o); i++) Look(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(o, i));
        }
        foreach (var p in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)) if (p.Child is { } c) Look(c);
        return found;
    }

    private async Task CheckSplitAsync(string folder, long sectionId, Func<string, Task> shot, Action<string, bool> check)
    {
        var main = _engine!;
        var (a, b) = await _storage!.Write(s =>
        {
            var layout = PageDefaults.ResolveNewPage(null, null);
            long one = s.CreatePage(sectionId, "Lecture notes", layout).Id, two = s.CreatePage(sectionId, "Summary", layout).Id;
            s.Save(new PageChangeSet { PageId = two, UpsertTexts = new[] { new TextContainer(901, 1, 60, 130, 300, RichText.FromPlain("The cell in one page")) } });
            return (one, two);
        });
        await ReloadTreeAsync();
        await NavigateToPageAsync(a);
        await Task.Delay(900);
        if (_toolbar.RulerOn) ToggleRuler();
        SelectTool(ToolKind.Pen);
        static Task WriteAsync(InkEngine on, double x, double y) =>
            on.UiCheckMouse(Enumerable.Range(0, 40).Select(i => new System.Numerics.Vector2((float)x + i * 5, (float)y + MathF.Sin(i * 0.5f) * 12)).ToArray());
        Task<PageContentNow> NowAsync() => _storage!.Read(s => new PageContentNow(s.LoadPage(a)?.Strokes.Count ?? -1, s.LoadPage(b)?.Strokes.Count ?? -1));
        async Task<(long Left, long Right)> ShownAsync()
        {
            var l = await _engine!.SnapshotCurrentPage();
            var r = await _side!.Engine.SnapshotCurrentPage();
            long Id(string? title) => title == "Lecture notes" ? a : title == "Summary" ? b : 0;
            return (Id(l?.Title), Id(r?.Title));
        }

        await WriteAsync(main, 120, 260);
        OpenSide(b);
        await Task.Delay(1500);
        var side = _side!;
        check("the second page opens at the side", SideOpen && await ShownAsync() == (a, b) && side.Panel.ActualWidth > 200);
        await WriteAsync(side.Engine, 80, 260);
        await Task.Delay(300);
        check("writing on it makes it the page in use", SideActive && side.History.Undo);
        await WriteAsync(side.Engine, 80, 320);
        await Task.Delay(700);
        check("both pages are saved", await NowAsync() == new PageContentNow(1, 2));
        RunAction("Undo");
        await Task.Delay(700);
        check("undo works on the page in use only", await NowAsync() == new PageContentNow(1, 1));

        // Changing places keeps the ink and the undo history.
        SwapSides();
        await Task.Delay(1200);
        check("the pages change places", await ShownAsync() == (b, a) && _pageId == b && side.PageId == a);
        await WriteAsync(main, 80, 380);
        await Task.Delay(300);
        check("writing on the left uses the left page", !SideActive);
        RunAction("Undo");
        RunAction("Undo");
        await Task.Delay(800);
        check("undo goes on after a swap", await NowAsync() == new PageContentNow(1, 0));
        RunAction("Redo");
        await Task.Delay(700);
        // A page is written on and swapped at once, again and again: nothing may get lost.
        for (int i = 0; i < 6; i++)
        {
            var on = i % 2 == 0 ? main : side.Engine;
            for (bool ready = false; !ready; await Task.Delay(5)) await on.UiCheckOnInk(e => ready = e.UiCheckTakesInk);
            await WriteAsync(on, 60 + i * 8, 420 + i * 10);
            SwapSides();
            if (i % 3 == 2) await Task.Delay(40); else await Task.Delay(700);
        }
        await Task.Delay(1500);
        var after = await NowAsync();
        check($"quick swaps lose no ink ({after.First} + {after.Second})", after.First + after.Second == 1 + 1 + 6);
        if (_pageId != a) { SwapSides(); await Task.Delay(1000); }
        await SavePageShotAsync(Path.Combine(folder, "f-split-left.png"));
        var done = new TaskCompletionSource();
        side.Engine.UiCheckRender(Path.Combine(folder, "f-split-right.png"), () => done.TrySetResult());
        await Task.WhenAny(done.Task, Task.Delay(8000));

        foreach (var (look, style, theme) in s_looks)
        {
            UseLook(style, theme);
            await Task.Delay(400);
            UseSide(true);
            SelectTool(ToolKind.Lasso);
            await side.Engine.UiCheckOnInk(e => e.UiCheckSelectAll());
            await Task.Delay(500);
            check(look + ": the selection bar is over the page at the side", SelectionBar.Visibility == Visibility.Visible && _lastSelLeft > MainPaneCol.ActualWidth - 200);
            await shot(look + "-split");
            side.Engine.Deselect();
            side.Engine.UiCheckEditText(901);
            await Task.Delay(700);
            await shot(look + "-split-text");
            CommitText();
            UseSide(false);
            side.PickPage!(side);
            await Task.Delay(600);
            await shot(look + "-split-pages");
            ClosePopups();
            await Task.Delay(200);
        }
        side.Dragged!(120);
        await Task.Delay(400);
        check("neither page gets too narrow", side.ActualWidth >= SplitMath.MinPane - 1);
        side.EvenOut!();
        await Task.Delay(300);
        check("equal widths", Math.Abs(MainPaneCol.ActualWidth - SidePaneCol.ActualWidth) < 1);
        CloseSide();
        await Task.Delay(700);
        check("closing it gives the whole width back", !SideOpen && Math.Abs(InkPanel.ActualWidth - PageHost.ActualWidth) < 1);
        await NavigateToPageAsync(b);
        await Task.Delay(900);
        check("its page opens on the left with its ink", (await PageNowAsync()).Strokes.Count == after.Second);
        ToggleSide();
        await Task.Delay(900);
        OpenSide(b); // the page on the left itself: the two change places
        await Task.Delay(900);
        check("opening the left page at the side swaps them", side.PageId == b && _pageId != b);
        ForgetDeleted(b);
        await _storage.Write(s => s.DeletePage(b));
        await Task.Delay(500);
        check("deleting the page at the side closes it", !SideOpen);
        await ReloadTreeAsync();
    }

    private readonly record struct PageContentNow(int First, int Second);

    private async Task CheckRulerAsync(string folder, long sectionId, Func<string, Task> shot, Action<string, bool> check)
    {
        var engine = _engine!;
        long id = await _storage!.Write(s => s.CreatePage(sectionId, "Ruler", PageDefaults.ResolveNewPage(null, null)).Id);
        await ReloadTreeAsync();
        await NavigateToPageAsync(id);
        await Task.Delay(400);
        SelectTool(ToolKind.Pen);
        if (!_toolbar.RulerOn) ToggleRuler();
        await Task.Delay(200);
        float w = (float)InkPanel.ActualWidth, h = (float)InkPanel.ActualHeight;
        var mid = new System.Numerics.Vector2(w / 2, h / 2);
        // A wavy stroke that starts just above the upper edge.
        var wave = Enumerable.Range(0, 60).Select(i => mid + new System.Numerics.Vector2(-250 + i * 8, -50 + MathF.Sin(i * 0.5f) * 18)).ToArray();
        await engine.UiCheckMouse(wave);
        await Task.Delay(300);
        var line = (await PageNowAsync()).Strokes[^1];
        float lowest = line.Points.ToArray().Max(p => p.Y), highest = line.Points.ToArray().Min(p => p.Y);
        check("ink along the ruler is straight", lowest - highest < 0.01f && line.Bounds.Width > 300);
        await engine.UiCheckMouse(new[] { mid + new System.Numerics.Vector2(0, 2) }); // a tap on the angle
        await engine.UiCheckMouse(wave.Select(p => mid + System.Numerics.Vector2.Transform(p - mid, System.Numerics.Matrix3x2.CreateRotation(MathF.PI / 4))).ToArray());
        await Task.Delay(300);
        var slanted = (await PageNowAsync()).Strokes[^1];
        check("after a tap on the angle the line runs at 45 degrees", Math.Abs(slanted.Bounds.Width - slanted.Bounds.Height) < 8 && slanted.Bounds.Width > 200);
        await engine.UiCheckMouse(new[] { mid + new System.Numerics.Vector2(-60, -60), mid + new System.Numerics.Vector2(-60, 0), mid + new System.Numerics.Vector2(-60, 60) });
        check("dragging the ruler writes nothing", (await PageNowAsync()).Strokes.Count == 2);
        // Arrows
        Settings.LineEnds = LineEnds.Both;
        SelectTool(ToolKind.Shapes);
        await engine.UiCheckMouse(Enumerable.Range(0, 40).Select(i => new System.Numerics.Vector2(mid.X + i * 6, 70 + (i % 3) * 0.6f)).ToArray());
        await Task.Delay(400);
        var arrow = (await PageNowAsync()).Strokes[^1];
        check("the shapes tool draws an arrow", (await PageNowAsync()).Strokes.Count == 3 && arrow.Bounds.Height is > 8 and < 60);
        foreach (var (look, style, theme) in s_looks)
        {
            UseLook(style, theme);
            engine.SetDarkMode(theme == ThemeMode.Dark, false);
            await Task.Delay(400);
            await SavePageShotAsync(Path.Combine(folder, $"f-{look}-ruler.png"));
            ShowToolSettings(ToolKind.Shapes, 0, EdgeToolbarHost);
            await Task.Delay(400);
            await shot(look + "-shapes");
            _toolFlyout?.Hide();
            await Task.Delay(200);
        }
        engine.SetDarkMode(_darkPages, Settings.OledBlackPages);
        Settings.LineEnds = LineEnds.None;
        ToggleRuler();
        SelectTool(ToolKind.Pen);
    }

    /// <summary>Reading handwriting: the background index, a search hit on ink, and turning ink into text.</summary>
    private async Task CheckWritingAsync(string folder, long sectionId, Func<string, Task> shot, Action<string, bool> check)
    {
        var engine = _engine!;
        check("a handwriting recognizer is installed", Handwriting.Languages().Count > 0);
        var ink = new List<Stroke>();
        foreach (var (x, y) in new[] { (120f, 160f), (300f, 160f), (120f, 260f) }) WriteHello(ink, x, y);
        long id = await _storage!.Write(s =>
        {
            long page = s.CreatePage(sectionId, "Handwriting", PageDefaults.ResolveNewPage(null, null)).Id;
            s.Save(new PageChangeSet { PageId = page, UpsertStrokes = ink });
            return page;
        });
        using (var index = new HandwritingIndex(_storage, () => null, TimeSpan.FromHours(1)))
            while (await index.ReadNextAsync(default)) { }
        var hit = (await _storage.Read(s => s.SearchText("hello"))).FirstOrDefault(h => h.PageId == id);
        check("the search finds handwriting", hit is { TextId: 0 } && hit.Area.Contains(130, 150));
        if (hit is null) return;
        await ReloadTreeAsync();
        await OpenTextHitAsync(hit);
        await Task.Delay(900);
        await SavePageShotAsync(Path.Combine(folder, "f-ink-hit.png"));
        SelectTool(ToolKind.Lasso);
        await engine.UiCheckOnInk(e => e.UiCheckSelectAll());
        await InkToTextAsync(copy: false);
        await Task.Delay(500);
        var page = await PageNowAsync();
        check("ink became text", page.Strokes.Count == 0 && page.Texts.Count == 1 && page.Texts[0].Text.PlainText.Replace("\r", "") is "hello hello\nhello");
        await SavePageShotAsync(Path.Combine(folder, "f-ink-text.png"));
        engine.Undo();
        await Task.Delay(300);
        page = await PageNowAsync();
        check("one undo brings the ink back", page.Strokes.Count == ink.Count && page.Texts.Count == 0);
        string? english = Handwriting.Languages().FirstOrDefault(l => l.Contains("English"));
        if (english is not null)
        {
            var words = await Handwriting.ReadAsync(ink, english, onlyWriting: false);
            check("a chosen language reads the same lines", InkWords.Text(words) == "hello hello\nhello");
            var lines = await Handwriting.ReadLinesAsync(ink, english, onlyWriting: true);
            int taught = lines.Count == 0 ? 0 : OwnWriting.Learn(lines[0], "hello hello");
            check($"a correction teaches letters ({taught} of 10, {lines.Count} lines)", lines.Count == 2 && taught >= 8 && OwnWriting.Knows("hello"));
            await _storage.Write(s => { OwnWriting.Save(s); });
            int letters = OwnWriting.Letters.Count;
            OwnWriting.Forget();
            await _storage.Read(s => { OwnWriting.Load(s); return true; });
            check("what was learned is kept", letters > 0 && OwnWriting.Letters.Count == letters);
            SelectTool(ToolKind.Lasso);
            await engine.UiCheckOnInk(e => e.UiCheckSelectAll());
            var dialog = CorrectReadingAsync();
            await Task.Delay(1500);
            await shot("f-correct");
            HideDialogs();
            await dialog;
        }
    }

    private static void WriteHello(List<Stroke> into, float x, float y)
    {
        void Pen(params (float X, float Y)[] p) =>
            into.Add(new Stroke(IdGenerator.Next(), into.Count + 1, PenKind.Ballpoint, 0xFF1957C9, 2.2f, PenDynamics.Default, StrokeFlags.HasPressure, p.Select(q => new InkPoint(q.X, q.Y, 0.5f)).ToArray()));
        (float, float)[] Arc(float cx, float cy, float rx, float ry, float from, float to) =>
            Enumerable.Range(0, 25).Select(i => (from + (to - from) * i / 24f) * MathF.PI / 180f).Select(a => (cx + rx * MathF.Cos(a), cy + ry * MathF.Sin(a))).ToArray();
        Pen(new[] { (x, y - 40), (x, y - 20), (x, y), (x, y - 10) }.Concat(Arc(x + 9, y - 10, 9, 9, 180, 360)).Append((x + 18, y)).ToArray());
        Pen(new[] { (x + 26, y - 10), (x + 44, y - 10) }.Concat(Arc(x + 35, y - 10, 9, 10, 0, -310)).ToArray());
        Pen((x + 54, y - 40), (x + 54, y - 20), (x + 54, y));
        Pen((x + 64, y - 40), (x + 64, y - 20), (x + 64, y));
        Pen(Arc(x + 82, y - 10, 10, 10, -90, -450));
    }

    private void ClosePopups()
    {
        foreach (var p in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)) p.IsOpen = false;
    }

    private async Task<Nib.Core.Export.ExportPage> PageNowAsync() => (await _engine!.SnapshotCurrentPage())!;

    /// <summary>The page as the engine draws it right now.</summary>
    private Task SavePageShotAsync(string path)
    {
        var tcs = new TaskCompletionSource();
        _engine!.UiCheckRender(path, () => tcs.TrySetResult());
        return Task.WhenAny(tcs.Task, Task.Delay(8000));
    }
}
