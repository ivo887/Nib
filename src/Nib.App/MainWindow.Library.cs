using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Nib.App.Ink;
using Nib.App.Services;
using Nib.App.Shell;
using Nib.Core.Model;
using Windows.Storage.Streams;

namespace Nib.App;

/// <summary>Things to use again: page templates and saved elements. Also the page pictures of the sidebar.</summary>
public sealed partial class MainWindow
{
    private PagePictures? _pagePictures;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _thumbTimer;
    private readonly HashSet<long> _thumbsChanged = new();

    private PageLook Look => new(_darkPages, Settings.OledBlackPages, _paperDark);

    private PageLook _thumbLook;

    private void RefreshThumbnailLook()
    {
        if (_pagePictures is null || Look == _thumbLook) return;
        _thumbLook = Look;
        NavigatorControl.RefreshAllThumbnails();
    }

    private void WireLibrary()
    {
        _pagePictures = new PagePictures(_storage!, _pictures!, () => _tags);
        NavigatorControl.PagePicture = (id, w, h, wanted) => _pagePictures.PageAsync(id, w, h, Look, wanted);
        NavigatorControl.SetThumbnails(Settings.PageThumbnails);
        if (Settings.LayersOpen) ShowLayers(true);
        NavigatorControl.ThumbnailsToggled += on => { Settings.PageThumbnails = on; _settings.SaveSoon(); };
        NavigatorControl.TemplateRequested += section => Run(NewPageFromTemplateAsync(section));
        // A page being written on is drawn again when the pen has rested for a moment.
        _thumbTimer = Platform.UiTimers.Create(_ui, 1500, () =>
        {
            foreach (long id in _thumbsChanged) NavigatorControl.RefreshThumbnail(id);
            _thumbsChanged.Clear();
        });
        _storage!.Saved += c => _ui.TryEnqueue(() =>
        {
            if (!Settings.PageThumbnails) return;
            _thumbsChanged.Add(c.PageId);
            _thumbTimer.Stop();
            _thumbTimer.Start();
        });
        if (!_options.PerfMode) Run(_storage.Write(s => { s.PurgeUnusedAssets(); })); // before a page is open: undo can't need them yet
    }

    // ---- templates ----

    private async Task NewPageFromTemplateAsync(long? sectionId = null)
    {
        if (_storage is null || _pagePictures is null) return;
        CommitText();
        var sec = sectionId is { } sid ? _sections.FirstOrDefault(s => s.Id == sid) : _section;
        if (sec is null) return;
        var nb = _notebooks.FirstOrDefault(n => n.Id == sec.NotebookId) ?? _notebook;
        var like = PageDefaults.ResolveNewPage(nb?.Defaults, sec.Defaults) with { Mode = PageMode.Fixed };
        var own = await _storage.Read(s => s.ListSnippets(SnippetKind.Template));
        bool dark = Root.ActualTheme == ElementTheme.Dark;

        var dialog = new ContentDialog { Title = "New page from a template", CloseButtonText = "Cancel", XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme };
        double width = Math.Clamp(Root.ActualWidth - 120, 320, 580);
        dialog.Resources["ContentDialogMaxWidth"] = width + 72;
        DesignTokens.ApplyDynamicAccentResources(dialog, dark);
        Func<Task<PageContent?>>? chosen = null;
        void Choose(Func<Task<PageContent?>> load) { chosen = load; dialog.Hide(); }

        var body = new StackPanel { Width = width, Spacing = 4 };
        bool design = false, keepPage = false;
        // Making one's own comes first: it is the reason to open this besides picking one.
        var make = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(6, 0, 0, 8) };
        Button Big(string glyph, string text, string tip, Action click)
        {
            var b = new Button { Height = 40, Padding = new Thickness(12, 0, 14, 0), CornerRadius = new CornerRadius(8) };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14 });
            row.Children.Add(new TextBlock { Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            b.Content = row;
            ToolTipService.SetToolTip(b, tip);
            AutomationProperties.SetName(b, text);
            UiAnimator.AttachPressFeedback(b);
            b.Click += (_, _) => { click(); dialog.Hide(); };
            return b;
        }
        make.Children.Add(Big("\uE710", "Design a template", "Choose the paper, title, fields and areas yourself", () => design = true));
        if (CurrentPageInfo() is not null) make.Children.Add(Big("\uE74E", "Save this page as a template", "Use the open page, with everything on it, as a starting point", () => keepPage = true));
        body.Children.Add(make);
        if (own.Count > 0)
        {
            body.Children.Add(Heading("Yours"));
            var mine = CardGrid();
            foreach (var info in own)
            {
                Func<Task<PageContent?>> load = () => _storage.Read(s => s.LoadSnippet(info.Id));
                mine.Children.Add(LibraryCard(info.Name, load, 96, 128, dark, () => Choose(load), info, mine));
            }
            body.Children.Add(mine);
        }
        foreach (var group in PageTemplates.BuiltIn.GroupBy(t => t.Group))
        {
            body.Children.Add(Heading(group.Key));
            var builtIn = CardGrid();
            foreach (var t in group)
            {
                Func<Task<PageContent?>> load = () => Task.FromResult<PageContent?>(t.Make(like));
                builtIn.Children.Add(LibraryCard(t.Name, load, 96, 128, dark, () => Choose(load)));
            }
            body.Children.Add(builtIn);
        }
        dialog.Content = new ScrollViewer { Content = body, MaxHeight = Math.Clamp(Root.ActualHeight - 240, 220, 600), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0) };
        await ShowDialogAsync(dialog);
        if (keepPage && CurrentPageInfo() is { } open) { await SaveAsTemplateAsync(open); return; }
        if (design)
        {
            if (await DesignTemplateAsync(like) is not { } made) return;
            chosen = () => Task.FromResult<PageContent?>(made);
        }
        if (chosen is null || await chosen() is not { } content) return;

        bool here = sec.Id == _section?.Id && _pageId != 0;
        long? after = here ? _pageId : null;
        int level = here ? CurrentPageInfo()?.Level ?? 0 : 0;
        var page = await _storage.Write(s => s.CreatePageFrom(sec.Id, "", content, level, after));
        await ReloadTreeAsync(sec.NotebookId, sec.Id, page.Id);
        OpenPage(page.Id);
        TitleBox.Focus(FocusState.Programmatic);
    }

    /// <summary>A page put together from paper, title, fields and areas, with a picture that follows every change. It is saved under Yours and returned to start with.</summary>
    private async Task<PageContent?> DesignTemplateAsync(PageLayout like)
    {
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var dialog = new ContentDialog
        {
            Title = "Design a template", PrimaryButtonText = "Save and use", SecondaryButtonText = "Save", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 720.0;
        DesignTokens.ApplyDynamicAccentResources(dialog, dark);

        TextBox Box(string header, string placeholder, string text = "") => new() { Header = header, PlaceholderText = placeholder, Text = text, MaxLength = 400 };
        ComboBox Combo(string header, int selected, params string[] items)
        {
            var c = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var i in items) c.Items.Add(i);
            c.SelectedIndex = selected;
            return c;
        }
        NumberBox Number(string header, int value, int max) => new() { Header = header, Value = value, Minimum = 1, Maximum = max, SmallChange = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var name = Box("Name", "My template");
        var paper = Combo("Paper", 0, "Blank", "Lined", "Squares", "Dot grid", "Graph paper");
        var way = Combo("Direction", like.Landscape ? 1 : 0, "Portrait", "Landscape");
        var title = Box("Title on the page", "None");
        var fields = Box("Lines to fill in", "Date, Subject", "Date, Subject");
        var columns = Number("Columns", 2, PageDesign.MaxColumns);
        var rows = Number("Rows", 1, PageDesign.MaxRows);
        var headings = Box("Headings of the areas", "To do, Notes, Ideas");
        var fill = Combo("In each area", 0, "Nothing", "Lines", "Checkboxes");

        Grid Pair(FrameworkElement a, FrameworkElement b)
        {
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(b, 1);
            g.Children.Add(a);
            g.Children.Add(b);
            return g;
        }
        var form = new StackPanel { Spacing = 12, Width = 300 };
        foreach (var part in new FrameworkElement[] { name, Pair(paper, way), title, fields, Pair(columns, rows), headings, fill }) form.Children.Add(part);
        var picture = new Image { Stretch = Stretch.Uniform, MaxWidth = 270, MaxHeight = 380 };
        var frame = new Border { Child = picture, BorderThickness = new Thickness(1), BorderBrush = DesignTokens.SubtleBorder(dark), CornerRadius = new CornerRadius(4), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top };
        bool narrow = Root.ActualWidth < 760;
        var body = new StackPanel { Orientation = narrow ? Orientation.Vertical : Orientation.Horizontal, Spacing = 20 };
        body.Children.Add(form);
        body.Children.Add(new Grid { Width = narrow ? 300 : 272, Children = { frame } });
        dialog.Content = new ScrollViewer { Content = body, MaxHeight = Math.Clamp(Root.ActualHeight - 220, 220, 640), Padding = new Thickness(0, 0, 12, 0) };

        static int Whole(NumberBox b) => double.IsNaN(b.Value) ? 1 : (int)Math.Clamp(b.Value, b.Minimum, b.Maximum);
        PageContent Make() => PageTemplates.Make(new PageDesign
        {
            Paper = paper.SelectedIndex switch { 1 => BackgroundSpec.CollegeRuled with { MarginLine = false }, 2 => BackgroundSpec.Squares5mm, 3 => BackgroundSpec.DotGrid5mm, 4 => BackgroundSpec.Graph1mm, _ => BackgroundSpec.Blank },
            Landscape = way.SelectedIndex == 1,
            Title = title.Text,
            Fields = PageDesign.Split(fields.Text),
            Columns = Whole(columns),
            Rows = Whole(rows),
            Headings = PageDesign.Split(headings.Text),
            Fill = (CellFill)Math.Max(0, fill.SelectedIndex),
        }, like);

        int asked = 0;
        void Draw() => Run(async () =>
        {
            int mine = ++asked;
            await Task.Delay(90); // while typing only the last one is drawn
            if (mine != asked) return;
            double scale = Root.XamlRoot?.RasterizationScale ?? 1;
            if (await _pagePictures!.ContentAsync(Make(), (int)(270 * scale), (int)(380 * scale), Look) is { } png && mine == asked) picture.Source = await ToBitmapAsync(png);
        });
        foreach (var t in new[] { title, fields, headings }) t.TextChanged += (_, _) => Draw();
        foreach (var c in new[] { paper, way, fill }) c.SelectionChanged += (_, _) => Draw();
        foreach (var n in new[] { columns, rows }) n.ValueChanged += (_, _) => Draw();
        Draw();
        var answer = await ShowDialogAsync(dialog);
        if (answer == ContentDialogResult.None) return null;
        var made = Make();
        string called = name.Text.Trim() is { Length: > 0 } typed ? typed : title.Text.Trim() is { Length: > 0 } t2 ? t2 : "My template";
        await _storage!.Write(s => s.SaveSnippet(SnippetKind.Template, called, made));
        if (answer == ContentDialogResult.Primary) return made;
        ShowToast($"Saved {called}. Find it under Page from a template", 4000);
        return null;
    }

    private async Task SaveAsTemplateAsync(PageInfo page)
    {
        if (_storage is null || _engine is null) return;
        CommitText();
        await StorePagesAsync(); // stores what was just written
        var name = await PromptAsync("Save as template", "Template name", string.IsNullOrWhiteSpace(page.Title) ? "My template" : page.Title);
        if (name is null) return;
        bool saved = await _storage.Write(s =>
        {
            if (s.LoadPage(page.Id) is not { } p) return false;
            s.SaveSnippet(SnippetKind.Template, name, new PageContent(p.Layout, p.Strokes.ToArray(), p.Texts.ToArray(), p.Images.ToArray()));
            return true;
        });
        if (saved) ShowToast($"Saved {name}. Find it under Page from a template", 4000);
    }

    // ---- elements ----

    private async Task SaveAsElementAsync()
    {
        if (_storage is null || _engine is null) return;
        var c = await Acting!.SelectedContentAsync();
        if (c.IsEmpty) { ShowToast("Select something first"); return; }
        string text = c.Texts.Select(t => t.Text.PlainText.Trim()).FirstOrDefault(t => t.Length > 0) ?? "";
        int line = text.IndexOf('\n');
        if (line >= 0) text = text[..line];
        string name = text.Length == 0 ? (c.Images.Count > 0 ? "Picture" : "Drawing") : text.Length > 24 ? text[..24].TrimEnd() + "…" : text;
        await _storage.Write(s => s.SaveSnippet(SnippetKind.Element, name, c));
        ShowToast("Saved to Elements. Find it in the Insert menu", 3500);
    }

    private async Task ShowElementsAsync(FrameworkElement anchor)
    {
        if (_storage is null || _pagePictures is null) return;
        CommitText();
        var items = await _storage.Read(s => s.ListSnippets(SnippetKind.Element));
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var flyout = new Flyout();
        var body = new StackPanel { Width = 312, Spacing = 4 };
        body.Children.Add(Heading("Elements"));
        var grid = CardGrid();
        foreach (var info in items)
        {
            Func<Task<PageContent?>> load = () => _storage.Read(s => s.LoadSnippet(info.Id));
            grid.Children.Add(LibraryCard(info.Name, load, 88, 66, dark, () =>
            {
                flyout.Hide();
                Run(async () =>
                {
                    if (await load() is not { } c) return;
                    SelectTool(ToolKind.Lasso); // selected and ready to be moved
                    Acting?.InsertContent(c);
                });
            }, info, grid));
        }
        if (items.Count > 0) body.Children.Add(new ScrollViewer { Content = grid, MaxHeight = 360 });
        else body.Children.Add(new TextBlock
        {
            Text = "Keep things you draw often, like a logo or a diagram shape. Select them with the lasso, then choose Save as element in its More menu.",
            FontSize = 12.5, Opacity = 0.72, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6, 0, 6, 6),
        });
        flyout.Content = body;
        _toolFlyout = flyout;
        flyout.ShowAt(anchor);
    }

    // ---- cards ----

    private static TextBlock Heading(string text) => new() { Text = text, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Opacity = 0.8, Margin = new Thickness(6, 4, 0, 2) };

    private static VariableSizedWrapGrid CardGrid() => new() { Orientation = Orientation.Horizontal };

    /// <summary>A picture with its name under it. What the user saved can be renamed and deleted from its menu.</summary>
    private FrameworkElement LibraryCard(string name, Func<Task<PageContent?>> load, int width, int height, bool dark, Action click, SnippetInfo? info = null, Panel? owner = null)
    {
        var image = new Image { Stretch = Stretch.Uniform, MaxWidth = width, MaxHeight = height };
        var frame = new Border { BorderThickness = new Thickness(1), BorderBrush = DesignTokens.SubtleBorder(dark), CornerRadius = new CornerRadius(4), Child = image, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock { Text = name, FontSize = 12, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = width + 2 };
        var picture = new Grid { Width = width + 2, Height = height + 2 };
        picture.Children.Add(frame);
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(picture);
        stack.Children.Add(label);
        var b = new Button { Content = stack, Padding = new Thickness(7, 8, 7, 6), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(0) };
        DesignTokens.ApplyGhostButtonResources(b, dark);
        UiAnimator.AttachPressFeedback(b);
        void Name(string text) { AutomationProperties.SetName(b, text); ToolTipService.SetToolTip(b, text); }
        Name(name);
        b.Click += (_, _) => click();
        Run(async () =>
        {
            double scale = Root.XamlRoot?.RasterizationScale ?? 1;
            if (await load() is { } c && await _pagePictures!.ContentAsync(c, (int)(width * scale), (int)(height * scale), Look) is { } png) image.Source = await ToBitmapAsync(png);
        });
        if (info is null || owner is null) return b;

        var menu = new MenuFlyout();
        // Renamed in place: the card may be in a dialog, and there can only be one.
        MenuKit.Item(menu, "Rename", "\uE8AC", () =>
        {
            int at = stack.Children.IndexOf(label);
            if (at < 0) return;
            var box = new TextBox { Text = label.Text, FontSize = 12, MinWidth = 0, Width = width + 2, Padding = new Thickness(4, 2, 4, 2), MinHeight = 0 };
            stack.Children[at] = box;
            bool done = false;
            void End(bool keep)
            {
                if (done) return;
                done = true;
                string text = box.Text.Trim();
                if (keep && text.Length > 0 && text != label.Text)
                {
                    label.Text = text;
                    Name(text);
                    Run(_storage!.Write(s => { s.RenameSnippet(info.Id, text); }));
                }
                stack.Children[at] = label;
            }
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Windows.System.VirtualKey.Space) { e.Handled = true; box.SelectedText = " "; box.SelectionStart += box.SelectionLength; box.SelectionLength = 0; return; } // the button around it would take it as a press
                if (e.Key is not (Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Escape)) return;
                e.Handled = true;
                End(e.Key == Windows.System.VirtualKey.Enter);
                b.Focus(FocusState.Keyboard);
            };
            box.LostFocus += (_, _) => End(keep: true);
            box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        });
        MenuKit.Separator(menu);
        MenuKit.Item(menu, "Delete", "\uE74D", () =>
        {
            owner.Children.Remove(b);
            Run(async () =>
            {
                var kept = await _storage!.Write(s => { var c = s.LoadSnippet(info.Id); s.DeleteSnippet(info.Id); return c; });
                if (kept is null) return;
                ShowToast($"Deleted \"{label.Text}\"", 8000, "Undo", () => Run(_storage!.Write(s => s.SaveSnippet(info.Kind, label.Text, kept))));
            });
        });
        b.ContextFlyout = menu;
        return b;
    }

    internal static async Task<BitmapImage> ToBitmapAsync(byte[] png)
    {
        using InMemoryRandomAccessStream s = await ImageStore.ToStream(png);
        var b = new BitmapImage();
        await b.SetSourceAsync(s);
        return b;
    }
}
