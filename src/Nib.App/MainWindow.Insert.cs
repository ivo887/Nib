using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Nib.App.Ink;
using Nib.App.Services;
using Nib.App.Shell;
using Nib.Core.Geometry;
using Nib.Core.Model;
using Nib.Storage;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Nib.App;

/// <summary>Pictures, PDFs and the clipboard: everything that comes onto the page from outside, and the menus of selected things.</summary>
public sealed partial class MainWindow
{
    private const string SelectionFormat = "Nib.Selection";
    private const long MaxPictureBytes = 100L << 20, MaxPdfBytes = 500L << 20;
    private static readonly string[] s_pictureTypes = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".heic", ".avif" };
    private ImageStore? _pictures;

    // ---- the Insert menu on the toolbar ----

    private void ShowInsertMenu(FrameworkElement anchor)
    {
        var m = new MenuFlyout();
        MenuKit.Item(m, "Picture…", "\uEB9F", () => Run(InsertPictureAsync()), "InsertPicture");
        MenuKit.Item(m, "PDF to write on…", "\uEA90", () => Run(ImportPdfAsync()));
        MenuKit.Separator(m);
        MenuKit.Item(m, "Sticky note", "\uE70B", () => SelectTool(ToolKind.Note), "ToolNote");
        MenuKit.Item(m, "Tape", "\uE8A5", () => SelectTool(ToolKind.Tape), "ToolTape");
        MenuKit.Item(m, _toolbar.RulerOn ? "Put the ruler away" : "Ruler", "\uED5E", ToggleRuler, "ToolRuler");
        MenuKit.Separator(m);
        MenuKit.Item(m, "Elements…", "\uE74C", () => Run(ShowElementsAsync(anchor)));
        MenuKit.Item(m, "Page from a template…", "\uE7C3", () => Run(NewPageFromTemplateAsync()), "NewFromTemplate");
        m.ShowAt(anchor);
    }

    private void ToggleRuler()
    {
        if (Acting is null) return;
        _toolbar.RulerOn = !_toolbar.RulerOn;
        ShowRulerWhereWriting();
    }

    private async Task<IReadOnlyList<StorageFile>> PickFilesAsync(IEnumerable<string> types, bool many)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary, ViewMode = PickerViewMode.Thumbnail };
        foreach (var t in types) picker.FileTypeFilter.Add(t);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _windows.Hwnd);
        if (many) return (await picker.PickMultipleFilesAsync()).ToArray();
        return await picker.PickSingleFileAsync() is { } one ? new[] { one } : Array.Empty<StorageFile>();
    }

    private async Task InsertPictureAsync() => await AddFilesAsync(await PickFilesAsync(s_pictureTypes, many: true), null);

    /// <summary>Puts picture files on the page and turns PDFs into pages of their own.</summary>
    private async Task AddFilesAsync(IReadOnlyList<IStorageFile> files, Vector2? at)
    {
        var pictures = new List<(byte[] Data, string? Name)>();
        int unreadable = 0;
        foreach (var f in files)
        {
            bool pdf = string.Equals(Path.GetExtension(f.Name), ".pdf", StringComparison.OrdinalIgnoreCase);
            if ((await f.GetBasicPropertiesAsync()).Size > (ulong)(pdf ? MaxPdfBytes : MaxPictureBytes)) { ShowToast($"{f.Name} is too big to add"); continue; }
            byte[] data = await ReadAsync(f);
            if (pdf) await ImportPdfAsync(data, Path.GetFileNameWithoutExtension(f.Name));
            else pictures.Add((data, f.Name));
        }
        unreadable += await AddPicturesAsync(pictures, at);
        if (unreadable > 0) ShowToast(unreadable == 1 ? "That file isn't a picture Windows can open" : $"{unreadable} files aren't pictures Windows can open");
    }

    private static async Task<byte[]> ReadAsync(IStorageFile f)
    {
        using var s = await f.OpenStreamForReadAsync();
        using var m = new MemoryStream();
        await s.CopyToAsync(m);
        return m.ToArray();
    }

    /// <summary>Stores the pictures in the notebook and puts them on the page. Returns how many could not be read.</summary>
    private async Task<int> AddPicturesAsync(IReadOnlyList<(byte[] Data, string? Name)> pictures, Vector2? at)
    {
        if (_storage is null || Acting is null || pictures.Count == 0) return 0;
        CommitText();
        long page = ActingPageId;
        var add = new List<PictureToAdd>();
        foreach (var (data, name) in pictures)
        {
            if (await Task.Run(() => ImageStore.ReadPicture(data, name)) is not { } asset) continue;
            await _storage.Write(s => s.PutAsset(asset)); // on disk before the page that shows it
            add.Add(new PictureToAdd(asset.Id, -1, asset.Width, asset.Height));
        }
        if (add.Count > 0 && page == ActingPageId)
        {
            SelectTool(ToolKind.Lasso); // selected and ready to be moved
            Acting.InsertPictures(add, at);
        }
        return pictures.Count - add.Count;
    }

    // ---- PDF ----

    private async Task ImportPdfAsync()
    {
        foreach (var f in await PickFilesAsync(new[] { ".pdf" }, many: false)) await AddFilesAsync(new[] { f }, null);
    }

    /// <summary>One page of the notebook for every page of the document, in a new section named after it. The PDF page lies locked under the ink.</summary>
    private async Task ImportPdfAsync(byte[] data, string name)
    {
        if (_storage is null || _notebook is not { } notebook) { ShowToast("Open a notebook first"); return; }
        if (await Task.Run(() => ImageStore.ReadPdf(data, name + ".pdf")) is not { } pdf)
        {
            ShowToast("That PDF can't be opened. It may be damaged or need a password");
            return;
        }
        CommitText();
        if (pdf.Pages.Count > 50) ShowToast($"Adding {pdf.Pages.Count} pages…", 4000);
        var (section, first) = await _storage.Write(s => PdfImport.AddSection(s, notebook.Id, name, pdf.Asset, pdf.Pages));
        await ReloadTreeAsync(notebook.Id, section, first);
        await NavigateToPageAsync(first);
        ShowToast(pdf.Pages.Count == 1 ? $"Added {name}" : $"Added {name}, {pdf.Pages.Count} pages");
    }

    /// <summary>Adds the files or the picture in what was pasted or dropped. False when there are none.</summary>
    private async Task<bool> AddFromAsync(DataPackageView data, Vector2? at)
    {
        if (data.Contains(StandardDataFormats.StorageItems))
        {
            var items = await data.GetStorageItemsAsync();
            var files = new List<IStorageFile>();
            // Asked for the interface: the AOT build doesn't know an item as a StorageFile.
            for (int i = 0; i < items.Count; i++) if (items[i].IsOfType(StorageItemTypes.File) && items[i] is IStorageFile f) files.Add(f);
            if (files.Count > 0) { await AddFilesAsync(files, at); return true; }
        }
        if (!data.Contains(StandardDataFormats.Bitmap)) return false;
        using var s = await (await data.GetBitmapAsync()).OpenReadAsync();
        byte[] png = await Task.Run(() => ImageStore.ToPng(s));
        if (await AddPicturesAsync(new (byte[], string?)[] { (png, null) }, at) > 0) ShowToast("That picture can't be added");
        return true;
    }

    // ---- clipboard ----

    private static bool ClipboardHasSomething()
    {
        try
        {
            var v = Clipboard.GetContent();
            return v.Contains(StandardDataFormats.Bitmap) || v.Contains(StandardDataFormats.StorageItems) || v.Contains(StandardDataFormats.Text);
        }
        catch (Exception) { return false; } // another app holds the clipboard
    }

    /// <summary>Pastes whatever was copied last: Nib's own things, files, a picture, or text.</summary>
    private async Task PasteAsync()
    {
        if (Acting is null) return;
        DataPackageView? v = null;
        try { v = Clipboard.GetContent(); }
        catch (Exception) { /* another app holds it: what Nib copied can still be pasted */ }
        if (v is null || (Acting.HasClipboard && (v.Contains(SelectionFormat) || v.AvailableFormats.Count == 0))) { PasteOwn(); return; }
        if (await AddFromAsync(v, null)) return;
        if (v.Contains(StandardDataFormats.Text))
        {
            string text = await v.GetTextAsync();
            SelectTool(ToolKind.Lasso);
            string t = text.Trim();
            if (PageLink.TryPage(t, out long id)) Acting.InsertText(await PageTitleAsync(id) ?? "Page link", t);
            else if (t.Contains("://", StringComparison.Ordinal) && !t.Contains(' ') && !t.Contains('\n') && PageLink.Web(t) is not null) Acting.InsertText(t, t);
            else Acting.InsertText(text);
            return;
        }
        PasteOwn();

        void PasteOwn()
        {
            SelectTool(ToolKind.Lasso);
            Acting.Paste();
        }
    }

    // ---- drag and drop ----

    private void WireDrops()
    {
        PageHost.AllowDrop = true;
        PageHost.DragOver += (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems) && !e.DataView.Contains(StandardDataFormats.Bitmap)) return;
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Add to this page";
            e.Handled = true;
        };
        PageHost.Drop += (_, e) =>
        {
            if (_side is { Open: true } side) UseSide(side.Covers(e));
            var p = e.GetPosition(ActingPanel);
            var at = new Vector2((float)p.X, (float)p.Y);
            var data = e.DataView;
            var wait = e.GetDeferral();
            Run(async () =>
            {
                try { await AddFromAsync(data, at); }
                finally { wait.Complete(); }
            });
        };
    }

    // ---- menus of selected things ----

    private Button BuildNoteColorButton(uint paper, bool dark) =>
        BuildPaperColorButton("Note color", TextContainer.NoteColors, paper, dark, c => Acting?.SetNoteColor(c));

    private Button BuildTapeColorButton(uint color, bool dark) =>
        BuildPaperColorButton("Tape color", Nib.Core.Ink.TapeStrip.Colors, color, dark, c => Acting?.SetTapeColor(c));

    private Button BuildPaperColorButton(string name, uint[] colors, uint paper, bool dark, Action<uint> picked)
    {
        var b = new Button
        {
            Width = 32, Height = 30, Padding = new Thickness(0), CornerRadius = new CornerRadius(6),
            Background = _clearBrush, BorderThickness = new Thickness(0),
            Content = new Border
            {
                Width = 18, Height = 18, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1),
                Background = new SolidColorBrush(Colors2D.From(paper)), BorderBrush = DesignTokens.SwatchRing(dark),
            },
        };
        DesignTokens.ApplyGhostButtonResources(b, dark);
        ToolTipService.SetToolTip(b, name);
        AutomationProperties_SetName(b, name);
        UiAnimator.AttachPressFeedback(b, 0.92f);
        b.Click += (_, _) =>
        {
            var flyout = new Flyout();
            flyout.Content = ToolFlyouts.Palette(colors, paper, c => { picked(c); flyout.Hide(); });
            _toolFlyout = flyout;
            flyout.ShowAt(b);
        };
        return b;
    }

    private void FillArrangeMenu(MenuFlyout m)
    {
        var info = Acting?.SelectionInfo ?? SelectionInfo.None;
        if (info.Strokes > 0)
        {
            MenuKit.Item(m, "Turn into text", "\uE8E9", () => Run(InkToTextAsync(copy: false)));
            MenuKit.Item(m, "Copy as text", "\uE8C8", () => Run(InkToTextAsync(copy: true)));
            if (Handwriting.KnowsLetters(Settings.HandwritingLanguage)) MenuKit.Item(m, "Correct what Nib reads…", "\uE8D2", () => Run(CorrectReadingAsync()));
            MenuKit.Separator(m);
        }
        if (info.EditableText != 0) MenuKit.Item(m, "Edit text", "\uE70F", () => Acting?.EditSelectedText(), shortcutText: "Enter");
        if (info.Tapes > 0) MenuKit.Item(m, info.TapeLifted ? "Cover again" : "Peek under this tape", "\uE890", () => Acting?.PeekTape());
        MenuKit.Item(m, "Duplicate", "\uE7C4", () => Acting?.DuplicateSelection(), "Duplicate");
        MenuKit.Item(m, "Save as element", "\uE74C", () => Run(SaveAsElementAsync()));
        MenuKit.Item(m, "Bring to front", "\uE746", () => Acting?.RestackSelection(front: true), "BringToFront");
        MenuKit.Item(m, "Send to back", "\uE747", () => Acting?.RestackSelection(front: false), "SendToBack");
        FillMoveToLayer(m);
        if (info.Pictures > 0) MenuKit.Item(m, info.Pictures == 1 ? "Lock picture in place" : "Lock pictures in place", "\uE72E", () => Acting?.LockSelectedPictures());
    }

    private async Task InkToTextAsync(bool copy)
    {
        if (Acting is null) return;
        var ink = await Acting.SelectedInkAsync();
        if (ink.Length == 0) { ShowToast("Select some handwriting first"); return; }
        string? language = Settings.HandwritingLanguage;
        var words = await Task.Run(() => Handwriting.ReadAsync(ink, language, onlyWriting: true));
        if (words.Count == 0) { ShowToast("No words found in that handwriting"); return; }
        if (copy)
        {
            CopyPlainText(InkWords.Text(words));
            ShowToast("Copied as text");
        }
        else Acting.ReplaceInkWithText(ink, words);
    }

    private static void CopyPlainText(string text)
    {
        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
    }

    /// <summary>Shows what Nib reads in the selected handwriting, line by line, to put right: it learns the letters from that.</summary>
    private async Task CorrectReadingAsync()
    {
        if (Acting is null || _storage is null) return;
        var ink = await Acting.SelectedInkAsync();
        if (ink.Length == 0) { ShowToast("Select some handwriting first"); return; }
        string? language = Settings.HandwritingLanguage;
        var lines = await Task.Run(() => Handwriting.ReadLinesAsync(ink, language, onlyWriting: true));
        if (lines.Count == 0) { ShowToast("No words found in that handwriting"); return; }

        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var list = new StackPanel { Spacing = 14, Padding = new Thickness(0, 0, 14, 0) };
        list.Children.Add(new TextBlock
        {
            Text = "Type what each line says. Nib learns how you write the letters, only on this computer.",
            FontSize = 12.5, Opacity = 0.78, TextWrapping = TextWrapping.Wrap,
        });
        var boxes = new List<TextBox>();
        foreach (var line in lines)
        {
            var box = new TextBox { Text = line.Text, IsSpellCheckEnabled = false };
            AutomationProperties_SetName(box, $"Line {boxes.Count + 1}");
            boxes.Add(box);
            var row = new StackPanel { Spacing = 6 };
            row.Children.Add(InkPicture(line.Ink, 440, 44));
            row.Children.Add(box);
            list.Children.Add(row);
        }
        var dialog = new ContentDialog
        {
            Title = "Correct what Nib reads", PrimaryButtonText = "Learn", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer { Content = list, MaxHeight = 460, Width = 460 },
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
        };
        DesignTokens.ApplyDynamicAccentResources(dialog, dark);
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;

        var texts = boxes.Select(b => b.Text.Trim()).ToArray();
        var (letters, missed) = await Task.Run(() =>
        {
            int n = 0, not = 0;
            for (int i = 0; i < texts.Length; i++)
            {
                if (texts[i].Length == 0) continue; // a drawing, or not to be learned
                int k = OwnWriting.Learn(lines[i], texts[i]);
                if (k == 0) not++;
                n += k;
            }
            return (n, not);
        });
        if (letters > 0)
        {
            await _storage.Write(s => { OwnWriting.Save(s); });
            ApplyHandwriting(readAgain: true);
        }
        ShowToast(missed == 0 ? $"Learned {letters} letters" : $"Learned {letters} letters. {missed} line{(missed == 1 ? " doesn't" : "s don't")} match the ink");
    }

    /// <summary>Some ink, small, in the color of the text.</summary>
    private static Canvas InkPicture(Vector2[][] ink, double width, double height)
    {
        Vector2 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (var s in ink) foreach (var p in s) { min = Vector2.Min(min, p); max = Vector2.Max(max, p); }
        double k = Math.Min(1.4, Math.Min((width - 4) / Math.Max(1, max.X - min.X), (height - 4) / Math.Max(1, max.Y - min.Y)));
        var canvas = new Canvas { Width = width, Height = (max.Y - min.Y) * k + 4, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var s in ink)
        {
            var line = new Microsoft.UI.Xaml.Shapes.Polyline
            {
                StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                Stroke = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
            };
            foreach (var p in s) line.Points.Add(new Windows.Foundation.Point((p.X - min.X) * k + 2, (p.Y - min.Y) * k + 2));
            if (s.Length == 1) line.Points.Add(new Windows.Foundation.Point((s[0].X - min.X) * k + 3, (s[0].Y - min.Y) * k + 2));
            canvas.Children.Add(line);
        }
        return canvas;
    }

    private const string InkReader = "2";
    private HandwritingIndex? _handwriting;

    /// <summary>Starts, stops or restarts reading pages in the background after a change of the settings.</summary>
    private void ApplyHandwriting(bool readAgain = false)
    {
        if (_storage is null || _options.PerfMode || _options.UiCheckOut is not null) return;
        _handwriting?.Dispose();
        _handwriting = null;
        bool clear = readAgain || !Settings.ReadHandwriting;
        Run(_storage.Write(s =>
        {
            // Pages read by an older reader are read again once.
            bool old = s.GetMeta("ink_reader") != InkReader;
            if (clear || old) s.ClearPageInk();
            if (old) s.SetMeta("ink_reader", InkReader);
        }));
        if (Settings.ReadHandwriting) _handwriting = new HandwritingIndex(_storage, () => Settings.HandwritingLanguage, TimeSpan.FromSeconds(readAgain ? 1 : 10));
    }

    private void FillContextMenu(MenuFlyout menu, bool hasSelection)
    {
        var at = Acting?.Context;
        int before = menu.Items.Count;
        if (hasSelection) FillArrangeMenu(menu);
        if (at?.Link is { } link) MenuKit.Item(menu, "Open link", "\uE71B", () => OpenLink(link));
        if (at is { LockedPicture: not 0 and var id }) MenuKit.Item(menu, "Unlock picture", "\uE785", () => { SelectTool(ToolKind.Lasso); Acting?.UnlockPicture(id); });
        if (at is { HasTape: true }) MenuKit.Item(menu, at.AnyTapeLifted ? "Cover with tape again" : "Peek under all tape", "\uE890", () => Acting?.LiftAllTape(!at.AnyTapeLifted));
        if (menu.Items.Count > before) MenuKit.Separator(menu);
    }

    /// <summary>Opens a page of the notebook, or a web address in the browser. Anything else is ignored.</summary>
    private void OpenLink(string link)
    {
        if (PageLink.TryPage(link, out long id)) Run(OpenLinkedPageAsync(id));
        else if (PageLink.Web(link) is { } uri) Run(Windows.System.Launcher.LaunchUriAsync(uri).AsTask());
    }

    private async Task<string?> PageTitleAsync(long id) =>
        _storage is null ? null : await _storage.Read(s => s.ListAllPagesWithContext().FirstOrDefault(p => p.PageId == id)?.DisplayTitle);

    /// <summary>Puts a link to the page on the clipboard. Pasted in a note it becomes the title of the page.</summary>
    private void CopyPageLink(long pageId)
    {
        var data = new DataPackage();
        data.SetText(PageLink.To(pageId));
        data.SetData(Text.TextEditorOverlay.NibLinkFormat, "1");
        try
        {
            Clipboard.SetContent(data);
            Clipboard.Flush();
            ShowToast("Link copied. Paste it in a note");
        }
        catch (Exception) { ShowToast("Another app is using the clipboard. Try again"); }
    }

    private async Task OpenLinkedPageAsync(long id)
    {
        if (_storage is null) return;
        CommitText();
        if (await _storage.Read(s => s.ListAllPagesWithContext().Any(p => p.PageId == id))) await NavigateToPageAsync(id);
        else ShowToast("That page is gone. Look for it in the recycle bin");
    }
}
