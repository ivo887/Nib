using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Nib.App.Ink;
using Nib.App.Shell;
using Nib.Core.Geometry;
using Nib.Core.Input;
using Nib.Core.Layout;
using Nib.Core.Device;
using Nib.Core.Model;

namespace Nib.App;

/// <summary>The overflow menu and the few dialogs (page setup, settings). Everything rarely used lives here, not on the toolbar.</summary>
public sealed partial class MainWindow
{
    private bool _dialogOpen;

    /// <summary>
    /// The only way Nib shows a ContentDialog. WinUI allows one open dialog per window: a second ShowAsync (double-clicking
    /// the gear, a menu command fired while a rename box is up) threw "Only a single ContentDialog can be open at any time"
    /// and surfaced it as a "That didn't work" toast. A second request is now simply ignored (returns None, i.e. cancelled).
    /// </summary>
    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog content)
    {
        if (_dialogOpen) return ContentDialogResult.None;
        _dialogOpen = true;
        try { return await content.ShowAsync(); }
        finally { _dialogOpen = false; }
    }

    /// <summary>
    /// The toolbar's "…" menu. An action menu, so every top-level command has an icon; shortcuts come from the live key
    /// map (MenuKit); groups run from most to least frequent, with Settings last.
    /// </summary>
    private bool _overflowWired;

    private void BuildOverflowMenu()
    {
        var m = _toolbar.Overflow;
        m.Items.Clear();
        // Everything but "Text & tags" is done with the text being typed.
        Action Done(Action act) => () => { CommitText(); act(); };
        if (!_overflowWired)
        {
            _overflowWired = true;
            m.Closed += (_, _) => ActingEditor?.Refocus(); // the text stayed open for "Text & tags"
        }

        MenuKit.Item(m, "Quick switch…", "\uE721", Done(() => OpenCommandPalette(PaletteTab.All)), "QuickSwitch");
        MenuKit.Item(m, "New page", "\uE710", Done(() => Run(NewPageAsync(0))), "NewPage");
        MenuKit.Item(m, "Page from a template…", "\uE7C3", Done(() => Run(NewPageFromTemplateAsync())));
        MenuKit.Separator(m);

        MenuKit.Item(m, "Picture…", "\uEB9F", Done(() => Run(InsertPictureAsync())));
        MenuKit.Item(m, "PDF to write on…", "\uEA90", Done(() => Run(ImportPdfAsync())));
        MenuKit.Item(m, "Tape", "\uE8A5", Done(() => SelectTool(ToolKind.Tape)));
        MenuKit.Item(m, _toolbar.RulerOn ? "Put the ruler away" : "Ruler", "\uED5E", Done(ToggleRuler), "ToolRuler");
        MenuKit.Item(m, "Insert space", "\uE75B", Done(() => SelectTool(ToolKind.InsertSpace)));
        var text = MenuKit.Sub(m, "Text & tags", "\uE8D2");
        var para = MenuKit.Sub(text, "Paragraph style");
        MenuKit.Item(para, "Normal", null, () => ActingEditor?.SetParagraphKind(ParagraphKind.Normal));
        MenuKit.Item(para, "Heading 1", null, () => ActingEditor?.SetParagraphKind(ParagraphKind.Heading1));
        MenuKit.Item(para, "Heading 2", null, () => ActingEditor?.SetParagraphKind(ParagraphKind.Heading2));
        MenuKit.Item(para, "Heading 3", null, () => ActingEditor?.SetParagraphKind(ParagraphKind.Heading3));
        MenuKit.Separator(para);
        MenuKit.Item(para, "Bulleted list", null, () => ActingEditor?.SetParagraphKind(ParagraphKind.Bullet));
        MenuKit.Item(para, "Numbered list", null, () => ActingEditor?.SetParagraphKind(ParagraphKind.Numbered));
        var tags = MenuKit.Sub(text, "Tag");
        foreach (var t in TagDefinition.BuiltIn)
        {
            int shortcut = t.Shortcut;
            MenuKit.Item(tags, t.Name, null, () => ApplyTagShortcut(shortcut), "Tag" + shortcut);
        }
        MenuKit.Separator(tags);
        MenuKit.Item(tags, "Tag summary", null, Done(() => OpenCommandPalette(PaletteTab.Tags)));
        MenuKit.Separator(m);

        MenuKit.Item(m, SideOpen ? "Close the page at the side" : "Two pages side by side", "\uE89F", Done(ToggleSide));
        MenuKit.Item(m, LayersOpen ? "Hide layers" : "Layers", "\uE81E", Done(ToggleLayers), "Layers");
        MenuKit.Item(m, "Page setup…", "\uE7C3", Done(() => Run(PageSetupAsync())));
        var dock = MenuKit.Sub(m, "Toolbar position", "\uE8A0");
        foreach (var side in new[] { DockSide.Top, DockSide.Bottom, DockSide.Left, DockSide.Right })
        {
            var s = side;
            MenuKit.Radio(dock, s.ToString(), "OverflowToolbarDock", Settings.ToolbarDock == s,
                () => { ApplyDock(s, animate: true); _lastEffectiveDock = s; _settings.SaveSoon(); });
        }
        MenuKit.Separator(dock);
        MenuKit.Item(dock, "Customize toolbar…", null, Done(() => Run(SettingsDialogAsync("Workspace"))));
        FillExport(MenuKit.Sub(m, "Export", "\uEA90"));
        MenuKit.Item(m, "Focus mode", "\uE740", Done(ToggleFocusMode), "FullPage");
        MenuKit.Separator(m);

        MenuKit.Item(m, "Recycle bin…", "\uE74D", Done(() => Run(RecycleBinAsync())));
        MenuKit.Item(m, "Settings…", "\uE713", Done(() => Run(SettingsDialogAsync())));
    }

    private void FillZoom(object parent)
    {
        MenuKit.Item(parent, "Zoom in", null, () => Acting?.ZoomBy(1.25f), "ZoomIn");
        MenuKit.Item(parent, "Zoom out", null, () => Acting?.ZoomBy(0.8f), "ZoomOut");
        MenuKit.Separator(parent);
        MenuKit.Item(parent, "Actual size", null, () => Acting?.ZoomPreset(ZoomPreset.Actual), "Zoom100");
        MenuKit.Item(parent, "Page width", null, () => Acting?.ZoomPreset(ZoomPreset.PageWidth));
        MenuKit.Item(parent, "Whole page", null, () => Acting?.ZoomPreset(ZoomPreset.FitPage));
    }

    private void FillExport(object parent)
    {
        MenuKit.Item(parent, "This page", null, () => Run(ExportPageAsync()));
        MenuKit.Item(parent, "This section", null, () => { if (_section is not null) Run(SectionCommandAsync(_section, "export")); });
        MenuKit.Item(parent, "This notebook", null, () => Run(ExportNotebookAsync()));
        MenuKit.Separator(parent);

        // The format used by the three commands above (also in Settings → Saving).
        var format = MenuKit.Sub(parent, "Format");
        foreach (var (fmt, label) in new[] { (ExportFormat.Pdf, "PDF document"), (ExportFormat.Png, "PNG image"), (ExportFormat.Svg, "SVG drawing") })
        {
            var f = fmt;
            MenuKit.Radio(format, label, "NibExportFormat", Settings.ExportFormat == f, () => { Settings.ExportFormat = f; _settings.SaveSoon(); });
        }
        MenuKit.Toggle(parent, "Include page background", Settings.ExportBackground, on => { Settings.ExportBackground = on; _settings.SaveSoon(); });
        MenuKit.Separator(parent);
        MenuKit.Item(parent, "Back up all notebooks…", null, () => Run(BackUpAsync()));
    }

    /// <summary>Handles the toolbar's command buttons (the ones that are not drawing tools).</summary>
    private void OnToolbarCommand(string id, FrameworkElement anchor)
    {
        switch (id)
        {
            case "zoom":
            {
                var f = new MenuFlyout();
                FillZoom(f);
                f.ShowAt(anchor);
                break;
            }
            case "export":
            {
                var f = new MenuFlyout();
                FillExport(f);
                f.ShowAt(anchor);
                break;
            }
            case "insert": ShowInsertMenu(anchor); break;
            case "ruler": ToggleRuler(); break;
            case "side-by-side": ToggleSide(); break;
            case "layers": ToggleLayers(); break;
            case "page-setup": Run(PageSetupAsync()); break;
            case "focus": ToggleFocusMode(); break;
            case "sidebar": ToggleNavigator(fromButton: true); break;
            case "settings": Run(SettingsDialogAsync()); break;
            case "nav": OpenCommandPalette(PaletteTab.All); break;
            case "exit-focus": ToggleFocusMode(); break;
        }
    }

    // ---------------------------------------------------------------- export


    private async Task ExportPageAsync()
    {
        if (_export is null || _engine is null) return;
        CommitText();
        await RunExportAsync(() => _export.ExportPage(Acting!));
    }

    private async Task ExportNotebookAsync()
    {
        if (_export is null || _engine is null || _notebook is null) return;
        CommitText();
        await StorePagesAsync();
        await RunExportAsync(() => _export.ExportNotebook(_engine, _notebook));
    }

    private async Task BackUpAsync()
    {
        if (_export is null || _engine is null) return;
        await StorePagesAsync();
        await RunExportAsync(() => _export.BackUpAll(_engine));
    }

    /// <summary>Runs an export, then tells the user what was written (or what went wrong).</summary>
    internal async Task RunExportAsync(Func<Task<string?>> export)
    {
        try
        {
            ShowToast("Exporting…");
            var path = await export();
            if (path is null) { _toastTimer?.Stop(); UiAnimator.HideOverlay(Toast, slideY: 8f, originX: 0.5f, originY: 1f, scaleFromOrigin: true); return; }
            ShowToast("Saved " + System.IO.Path.GetFileName(path.TrimEnd('\\', '/')));
        }
        catch (Exception e)
        {
            Services.CrashLog.Write(e);
            ShowToast("Could not save: " + e.Message);
        }
    }

    private async Task PageSetupAsync()
    {
        if (Acting is not { } engine) return;
        var snapshot = await engine.SnapshotCurrentPage();
        if (snapshot is null) return;
        var result = await PageSetupDialogAsync(snapshot.Layout, forDefaults: false);
        if (result is not { } r) return;
        if (engine == _engine) _currentLayout = r.Layout;
        engine.SetLayout(r.Layout);
        var d = ToDefaults(r.Layout);
        if (r.Scope == 1 && _section is not null)
        {
            var sec = _section;
            await _storage!.Write(s => s.SetSectionDefaults(sec.Id, d));
            _section = sec with { Defaults = d };
            await ReloadTreeAsync();
        }
        else if (r.Scope == 2 && _notebook is not null)
        {
            var nb = _notebook;
            await _storage!.Write(s => s.SetNotebookDefaults(nb.Id, d));
            _notebook = nb with { Defaults = d };
            await ReloadTreeAsync();
        }
    }

    /// <summary>Paper, background and page mode. Scope 0 = this page, 1 = also section default, 2 = also notebook default.</summary>
    private async Task<(PageLayout Layout, int Scope)?> PageSetupDialogAsync(PageLayout current, bool forDefaults)
    {
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var bg = current.Background;
        var panel = new StackPanel { Spacing = 10, MinWidth = 430 };

        Border SectionCard(string title, params UIElement[] items)
        {
            var stack = new StackPanel { Spacing = 4 };
            stack.Children.Add(new TextBlock { Text = title, FontSize = 13.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            for (int i = 0; i < items.Length; i++) stack.Children.Add(items[i]);
            return new Border
            {
                Background = DesignTokens.SettingsCardBackground(dark),
                BorderBrush = DesignTokens.CardBorder(dark),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(16, 12, 16, 12),
                Child = stack,
            };
        }

        Grid Row(string label, UIElement control)
        {
            var g = new Grid { ColumnSpacing = 16, Padding = new Thickness(0, 5, 0, 5) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock { Text = label, FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center });
            if (control is FrameworkElement fe) Grid.SetColumn(fe, 1);
            g.Children.Add(control);
            return g;
        }

        var kind = new ComboBox { MinWidth = 190, HorizontalAlignment = HorizontalAlignment.Right };
        string[] kinds = { "Blank", "Lined", "Squares", "Dot grid", "Graph paper", "Cornell notes" };
        foreach (var k in kinds) kind.Items.Add(k);
        kind.SelectedIndex = bg.Kind switch
        {
            BackgroundKind.Lined => 1, BackgroundKind.Grid => 2, BackgroundKind.Dots => 3, BackgroundKind.Graph => 4, BackgroundKind.Cornell => 5, _ => 0,
        };

        var rule = new ComboBox { MinWidth = 190, HorizontalAlignment = HorizontalAlignment.Right };
        rule.Items.Add("Narrow ruled (¼ in)"); rule.Items.Add("College ruled (9⁄32 in)"); rule.Items.Add("Wide ruled (11⁄32 in)");
        rule.SelectedIndex = bg.Rule switch { LineRule.Narrow => 0, LineRule.Wide => 2, _ => 1 };

        var grid = new NumberBox
        {
            Width = 140,
            Minimum = 1,
            Maximum = 50,
            SmallChange = 1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            HorizontalAlignment = HorizontalAlignment.Right,
            Value = Math.Round(PageUnits.ToMillimeters(bg.Kind is BackgroundKind.Grid or BackgroundKind.Dots or BackgroundKind.Graph ? bg.Spacing : PageUnits.FromMillimeters(5)), 1),
        };

        var lineColor = new ComboBox { MinWidth = 190, HorizontalAlignment = HorizontalAlignment.Right };
        // Major: the heavier lines of graph paper and the Cornell cue column and summary line.
        var lineColors = new List<(string Name, uint Color, uint Major)>
        {
            ("Blue", 0xFFB9D3EA, 0xFF8FB4DA), ("Gray", 0xFFCFCFD4, 0xFFA6A6AE), ("Green", 0xFFC6E3C8, 0xFF94C99A), ("Dark", 0xFF8C8C96, 0xFF66666F),
        };
        // A color from elsewhere (the 1 mm graph preset, an older page) stays available instead of turning into the first entry.
        if (lineColors.FindIndex(c => c.Color == bg.LineColor) < 0) lineColors.Add(("Current", bg.LineColor, bg.MajorLineColor));
        foreach (var lc in lineColors) lineColor.Items.Add(lc.Name);
        lineColor.SelectedIndex = lineColors.FindIndex(c => c.Color == bg.LineColor);

        var paperColor = new ComboBox { MinWidth = 190, HorizontalAlignment = HorizontalAlignment.Right };
        var papers = new List<(string Name, uint Color)> { ("White", 0xFFFFFFFF), ("Cream", 0xFFFBF6E9), ("Light gray", 0xFFF2F2F4), ("Mint", 0xFFEFF7F1) };
        if (papers.FindIndex(c => c.Color == bg.PaperColor) < 0) papers.Add(("Current", bg.PaperColor));
        foreach (var p in papers) paperColor.Items.Add(p.Name);
        paperColor.SelectedIndex = papers.FindIndex(c => c.Color == bg.PaperColor);

        var margin = new ToggleSwitch { IsOn = bg.MarginLine, MinWidth = 0, OnContent = "", OffContent = "", HorizontalAlignment = HorizontalAlignment.Right };

        bool hasCustomPaper = current.Mode == PageMode.Fixed && current.Paper.Name == "Custom";
        var mode = new ComboBox { MinWidth = 190, HorizontalAlignment = HorizontalAlignment.Right };
        mode.Items.Add("A4"); mode.Items.Add("A5"); mode.Items.Add("Letter"); mode.Items.Add("Infinite canvas");
        if (hasCustomPaper) mode.Items.Add($"Custom ({current.Paper.WidthMm:0.#} × {current.Paper.HeightMm:0.#} mm)");
        mode.SelectedIndex = current.Mode == PageMode.Infinite ? 3
            : hasCustomPaper ? 4
            : current.Paper.Name switch { "A5" => 1, "Letter" => 2, _ => 0 };

        var landscape = new ToggleSwitch { IsOn = current.Landscape, MinWidth = 0, OnContent = "", OffContent = "", HorizontalAlignment = HorizontalAlignment.Right };

        var modeRow = Row("Page size", mode);
        var landscapeRow = Row("Landscape orientation", landscape);
        panel.Children.Add(SectionCard("Paper", modeRow, landscapeRow));

        var kindRow = Row("Background pattern", kind);
        var ruleRow = Row("Line spacing", rule);
        var gridRow = Row("Grid size (mm)", grid);
        var lineColorRow = Row("Line color", lineColor);
        var paperColorRow = Row("Paper tint", paperColor);
        var marginRow = Row("Margin line", margin);
        panel.Children.Add(SectionCard("Pattern & colors", kindRow, ruleRow, gridRow, lineColorRow, paperColorRow, marginRow));

        RadioButtons? scope = null;
        if (!forDefaults)
        {
            scope = new RadioButtons();
            scope.Items.Add("This page only");
            scope.Items.Add("This page and new pages in this section");
            scope.Items.Add("This page and new pages in this notebook");
            scope.SelectedIndex = 0;
            panel.Children.Add(SectionCard("Apply to", scope));
        }

        void Sync()
        {
            int k = kind.SelectedIndex;
            ruleRow.Visibility = k is 1 or 5 ? Visibility.Visible : Visibility.Collapsed;
            gridRow.Visibility = k is 2 or 3 or 4 ? Visibility.Visible : Visibility.Collapsed;
            lineColorRow.Visibility = k == 0 ? Visibility.Collapsed : Visibility.Visible;
            marginRow.Visibility = k == 1 ? Visibility.Visible : Visibility.Collapsed;
            landscapeRow.Visibility = mode.SelectedIndex == 3 ? Visibility.Collapsed : Visibility.Visible;
        }
        kind.SelectionChanged += (_, _) => Sync();
        mode.SelectionChanged += (_, _) => Sync();
        Sync();

        var dialog = new ContentDialog
        {
            Title = forDefaults ? "Default page for new pages" : "Page setup",
            Content = new ScrollViewer { Content = panel, MaxHeight = 560 },
            PrimaryButtonText = "Apply",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
        };
        dialog.Resources["ContentDialogMinWidth"] = 480.0;
        DesignTokens.ApplyDynamicAccentResources(dialog, Root.ActualTheme == ElementTheme.Dark);
        int kindBefore = kind.SelectedIndex, lineBefore = lineColor.SelectedIndex;
        double gridBefore = grid.Value;
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return null;

        var rules = new[] { LineRule.Narrow, LineRule.College, LineRule.Wide };
        var r = rules[Math.Clamp(rule.SelectedIndex, 0, 2)];
        float gridUnits = PageUnits.FromMillimeters((float)(double.IsNaN(grid.Value) ? 5 : grid.Value));
        var newBg = kind.SelectedIndex switch
        {
            1 => new BackgroundSpec { Kind = BackgroundKind.Lined, Rule = r, Spacing = BackgroundSpec.Rules.For(r, 27), MarginLine = margin.IsOn },
            2 => new BackgroundSpec { Kind = BackgroundKind.Grid, Spacing = gridUnits },
            3 => new BackgroundSpec { Kind = BackgroundKind.Dots, Spacing = gridUnits },
            4 => new BackgroundSpec { Kind = BackgroundKind.Graph, Spacing = gridUnits, MajorEvery = gridUnits < 8 ? 10 : 5 },
            5 => new BackgroundSpec { Kind = BackgroundKind.Cornell, Rule = r, Spacing = BackgroundSpec.Rules.For(r, 27) },
            _ => new BackgroundSpec(),
        };
        var line = lineColors[Math.Max(0, lineColor.SelectedIndex)];
        bool sameLines = kind.SelectedIndex == kindBefore && lineColor.SelectedIndex == lineBefore;
        newBg = newBg with { LineColor = line.Color, MajorLineColor = sameLines ? bg.MajorLineColor : line.Major, PaperColor = papers[Math.Max(0, paperColor.SelectedIndex)].Color };
        // The box shows tenths of a millimeter: a grid that was not touched keeps its exact spacing.
        if (kind.SelectedIndex == kindBefore && kindBefore is 2 or 3 or 4 && grid.Value == gridBefore)
            newBg = newBg with { Spacing = bg.Spacing, MajorEvery = bg.MajorEvery };

        var layout = current with
        {
            Background = newBg,
            Mode = mode.SelectedIndex == 3 ? PageMode.Infinite : PageMode.Fixed,
            Paper = mode.SelectedIndex switch
            {
                1 => PaperSize.A5,
                2 => PaperSize.Letter,
                4 when hasCustomPaper => current.Paper,
                _ => PaperSize.A4,
            },
            Landscape = landscape.IsOn,
        };
        return (layout, scope?.SelectedIndex ?? 0);
    }

    private static TextBlock Header(string text) => new()
    {
        Text = text,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Margin = new Thickness(0, 8, 0, 0),
    };
}
