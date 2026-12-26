using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Nib.App.Ink;
using Nib.App.Shell;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Layout;
using Nib.Core.Model;
using Nib.Core.Rendering;
using Windows.Foundation;

namespace Nib.App;

/// <summary>The parts of <c>--ui-check</c> beyond the navigator: titles, popups and dialogs, toolbar docks, long names and large notebooks.</summary>
public sealed partial class MainWindow
{
    private static readonly PenKind[] s_allNibs = Enum.GetValues<PenKind>();

    private static InkPoint[] CheckStroke(float x, float y, float length)
    {
        var pts = new InkPoint[160];
        for (int i = 0; i < pts.Length; i++)
        {
            float t = i / (float)(pts.Length - 1);
            pts[i] = new InkPoint(x + t * length, y + MathF.Sin(t * MathF.PI * 4) * 9f, 0.12f + 0.85f * MathF.Sin(t * MathF.PI), 60f * t, 20f * MathF.Sin(t * 5f), -1, i * 6);
        }
        return pts;
    }

    /// <summary>Every nib on light and dark paper: finished strokes on the left, the same stroke while still being drawn on the right, and how far the two differ.</summary>
    private async Task CheckInkAsync(string folder, StringBuilder report)
    {
        report.AppendLine("== ink");
        const StrokeFlags Flags = StrokeFlags.HasPressure | StrokeFlags.HasTilt;
        const int W = 700, H = 460;
        using var device = new CanvasDevice();
        foreach (var (look, dark, black) in new[] { ("light", false, false), ("dark", true, false), ("oled", true, true) })
        {
            using var sheet = new CanvasRenderTarget(device, W * 2, H, 192);
            using var dry = new CanvasRenderTarget(device, W, H, 192);
            using var wet = new CanvasRenderTarget(device, W, H, 192);
            // Squares and upright pen lines underneath: translucent ink has to let them show through.
            var layout = new PageLayout { Mode = PageMode.Infinite, Background = new BackgroundSpec { Kind = BackgroundKind.Grid, Spacing = 20 } };
            Stroke Post(int i) => new(1000 + i, i - 100, PenKind.Ballpoint, 0xFFD03030, 2f, PenDynamics.Default, StrokeFlags.None,
                new[] { new InkPoint(80 + i * 90, 20, 0.5f, 0, 0, -1, 0), new InkPoint(80 + i * 90, 440, 0.5f, 0, 0, -1, 10) });
            float Width(PenKind k) => k is PenKind.Highlighter or PenKind.Marker or PenKind.Watercolor ? 14f : k == PenKind.Brush ? 8f : 3f;
            uint Ink(int i) => (i % 3) switch { 0 => 0xFFFFE135u, 1 => 0xFF1F6FEBu, _ => 0xFF202020u };

            var strokes = new List<Stroke>();
            for (int i = 0; i < 6; i++) strokes.Add(Post(i));
            var posts = strokes.ToArray();
            for (int i = 0; i < s_allNibs.Length; i++)
                strokes.Add(new Stroke(i + 1, i + 1, s_allNibs[i], Ink(i), Width(s_allNibs[i]), PenDynamics.Default, Flags, CheckStroke(30, 40 + i * 52, 600)));
            using (var r = new PageRenderer(device))
            {
                r.SetDarkMode(dark, black);
                r.SetPage(Nib.Core.Model.Page.Load(1, 1, "ink", layout, strokes, Array.Empty<TextContainer>()));
                r.View = new Nib.Core.Input.ViewState(1f, 0f, 0f);
                r.RenderTo(dry);
            }
            for (int i = 0; i < s_allNibs.Length; i++)
            {
                using var r = new PageRenderer(device);
                r.SetDarkMode(dark, black);
                r.SetPage(Nib.Core.Model.Page.Load(2, 1, "wet", layout, posts, Array.Empty<TextContainer>()));
                r.View = new Nib.Core.Input.ViewState(1f, 0f, 0f);
                var pts = CheckStroke(30, 40 + i * 52, 600);
                int shown = 0;
                r.WetPoints = () => pts.AsSpan(0, shown);
                r.BeginWet(new WetInk { Kind = s_allNibs[i], Color = Ink(i), Width = Width(s_allNibs[i]), Dynamics = PenDynamics.Default, Flags = Flags });
                using var one = new CanvasRenderTarget(device, W, H, 192);
                while (shown < pts.Length) { shown = Math.Min(pts.Length, shown + 3); r.RenderTo(one); }
                int top = (int)((40 + i * 52 - 24) * 2), rows = 48 * 2;
                byte[] a = dry.GetPixelBytes(0, top, W * 2, rows), b = one.GetPixelBytes(0, top, W * 2, rows);
                int max = 0, off = 0;
                for (int p = 0; p < a.Length; p++) { int d = Math.Abs(a[p] - b[p]); if (d > max) max = d; if (d > 24) off++; }
                report.AppendLine($"  {look} {s_allNibs[i]}: largest difference wet/dry {max}, {off / 4.0 / (a.Length / 4) * 100:0.000} % of pixels off by more than 24");
                using var copy = wet.CreateDrawingSession();
                copy.DrawImage(one, new Rect(0, top / 2, W, rows / 2), new Rect(0, top / 2, W, rows / 2));
            }
            using (var ds = sheet.CreateDrawingSession()) { ds.DrawImage(dry); ds.DrawImage(wet, W, 0); }
            await sheet.SaveAsync(Path.Combine(folder, $"ink-{look}.png"));

            // A page full of translucent handwriting, every tile painted from nothing.
            var many = new List<Stroke>();
            for (int i = 0; i < 1500; i++)
                many.Add(new Stroke(i + 1, i + 1, i % 2 == 0 ? PenKind.Pencil : PenKind.Highlighter, Ink(i), i % 2 == 0 ? 2f : 10f, PenDynamics.Default, Flags, CheckStroke(10 + i * 37 % 560, 12 + i * 53 % 430, 110)));
            using (var r = new PageRenderer(device))
            {
                r.SetDarkMode(dark, black);
                r.SetPage(Nib.Core.Model.Page.Load(3, 1, "many", layout, many, Array.Empty<TextContainer>()));
                r.View = new Nib.Core.Input.ViewState(1f, 0f, 0f);
                double first = r.RenderTo(dry);
                r.SetDarkMode(!dark, black); r.SetDarkMode(dark, black); // drops the tiles, keeps the geometry
                long t0 = Stopwatch.GetTimestamp();
                r.RenderTo(dry);
                _ = dry.GetPixelBytes(0, 0, 1, 1); // waits for the GPU
                report.AppendLine($"  {look} 1500 pencil and highlighter strokes: first paint {first:0.0} ms, repaint with GPU {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:0.0} ms");
            }
        }
    }

    /// <summary>
    /// Every anti-aliasing level against the same ink drawn eight times larger and averaged: how far its edges are off, what a full
    /// repaint costs, and whether a stroke added to a finished tile looks as if it had always been there.
    /// </summary>
    private async Task CheckAntiAliasingAsync(string folder, StringBuilder report)
    {
        report.AppendLine("== anti-aliasing");
        const StrokeFlags Flags = StrokeFlags.HasPressure | StrokeFlags.HasTilt;
        const int W = 640, H = 420, Large = 8;
        using var device = new CanvasDevice();
        var layout = new PageLayout { Mode = PageMode.Infinite, Background = new BackgroundSpec { Kind = BackgroundKind.Blank } };
        var strokes = new List<Stroke>();
        for (int i = 0; i < s_allNibs.Length; i++)
            strokes.Add(new Stroke(i + 1, i + 1, s_allNibs[i], 0xFF202020u, i % 2 == 0 ? 1.5f : 3f, PenDynamics.Default, Flags, CheckStroke(20, 40 + i * 48, 590)));
        var extra = new Stroke(100, 100, PenKind.Ballpoint, 0xFF1F6FEBu, 2f, PenDynamics.Default, Flags, CheckStroke(60, 200, 420));

        byte[] Draw(AntiAliasing level, float zoom, int w, int h, bool addLast, out double paintMs)
        {
            using var target = new CanvasRenderTarget(device, w, h, 96);
            using var r = new PageRenderer(device) { AntiAliasing = level };
            var page = Nib.Core.Model.Page.Load(1, 1, "aa", layout, addLast ? strokes : strokes.Append(extra).ToList(), Array.Empty<TextContainer>());
            r.SetPage(page);
            r.View = new Nib.Core.Input.ViewState(zoom, 0f, 0f);
            r.RenderTo(target);
            r.SetDarkMode(true, false); r.SetDarkMode(false, false); // drops the tiles, keeps the geometry
            _ = target.GetPixelBytes(0, 0, 1, 1);
            long t0 = Stopwatch.GetTimestamp();
            r.RenderTo(target);
            _ = target.GetPixelBytes(0, 0, 1, 1); // waits for the GPU
            paintMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (addLast) { page.BatchReplaceStrokes(null, new[] { extra }); r.RenderTo(target); }
            return target.GetPixelBytes();
        }

        byte[] big = Draw(AntiAliasing.Standard, Large, W * Large, H * Large, addLast: false, out _);
        var ideal = new double[W * H];
        for (int y = 0; y < H * Large; y++)
            for (int x = 0; x < W * Large; x++) ideal[y / Large * W + x / Large] += big[(y * W * Large + x) * 4 + 1];
        for (int i = 0; i < ideal.Length; i++) ideal[i] /= Large * Large;

        using var sheet = new CanvasRenderTarget(device, W * 2, H, 96);
        using (var ds = sheet.CreateDrawingSession())
        {
            ds.Clear(Microsoft.UI.Colors.White);
            for (int n = 0; n < AntiAliasingRules.All.Length; n++)
            {
                var level = AntiAliasingRules.All[n];
                byte[] a = Draw(level, 1f, W, H, addLast: false, out double ms), b = Draw(level, 1f, W, H, addLast: true, out _);
                double sum = 0; int edges = 0, addedOff = 0;
                for (int i = 0; i < ideal.Length; i++)
                {
                    if (ideal[i] is > 4 and < 251) { sum += Math.Pow(a[i * 4 + 1] - ideal[i], 2); edges++; }
                    if (Math.Abs(a[i * 4 + 1] - b[i * 4 + 1]) > 8) addedOff++;
                }
                report.AppendLine($"  {AntiAliasingRules.Name(level)}: edges off by {Math.Sqrt(sum / Math.Max(1, edges)):0.0} of 255, repaint {ms:0.0} ms");
                report.AppendLine($"  {(addedOff == 0 ? "ok  " : "FAIL")} {AntiAliasingRules.Name(level)}: a stroke added later looks the same ({addedOff} pixels differ)");
                using var picture = CanvasBitmap.CreateFromBytes(device, a, W, H, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized);
                ds.DrawImage(picture, new Rect(n % 2 * W, n / 2 * (H / 2), W - 8, H / 2 - 8), new Rect(180, 30, (W - 8) / 5.0, (H / 2 - 8) / 5.0), 1f, CanvasImageInterpolation.NearestNeighbor);
            }
        }
        await sheet.SaveAsync(Path.Combine(folder, "anti-aliasing.png"));
    }

    /// <summary>A title must end up on the page it was typed on, however quickly the next page follows.</summary>
    private async Task CheckTitlesAsync(StringBuilder report)
    {
        report.AppendLine("== page titles");
        async Task<string> Stored(long id) => await _storage!.Read(s => s.GetPageInfo(id)?.Title ?? "(gone)");
        void Expect(string what, string expected, string actual) =>
            report.AppendLine($"  {(expected == actual ? "ok  " : "FAIL")} {what}: '{actual}'{(expected == actual ? "" : $" instead of '{expected}'")}");

        // Typing a title, then Ctrl+N before the 400 ms pause that saves it.
        await NewPageAsync(0);
        await Task.Delay(700);
        long first = _pageId;
        TitleBox.Text = "Typed, then Ctrl+N";
        await NewPageAsync(0);
        long second = _pageId;
        await Task.Delay(900);
        Expect("title typed before Ctrl+N", "Typed, then Ctrl+N", await Stored(first));
        Expect("new page stays untitled", "", await Stored(second));
        Expect("title box on the new page", "", TitleBox.Text);

        // Typing, then switching to another page straight away.
        TitleBox.Text = "Typed, then switched";
        OpenPage(first);
        await Task.Delay(900);
        Expect("title typed before a switch", "Typed, then switched", await Stored(second));
        Expect("page switched to keeps its title", "Typed, then Ctrl+N", await Stored(first));
        Expect("title box after the switch", "Typed, then Ctrl+N", TitleBox.Text);

        // Typing into the new page's title before its ink has loaded.
        OpenPage(second);
        TitleBox.Text = "Typed while loading";
        await Task.Delay(900);
        Expect("title typed while the page loads", "Typed while loading", TitleBox.Text);
        Expect("  and stored", "Typed while loading", await Stored(second));

        // A cached page renamed from the navigator, then opened.
        StoreTitle(first, "Renamed in the navigator");
        OpenPage(first);
        await Task.Delay(900);
        Expect("renamed while cached, then opened", "Renamed in the navigator", TitleBox.Text);
        Expect("  and stored", "Renamed in the navigator", await Stored(first));
        Expect("  and in the tree", "Renamed in the navigator", CurrentPageInfo()?.Title ?? "");
        foreach (long id in new[] { second, first })
        {
            await _storage!.Write(s => s.DeletePage(id));
            _engine?.ForgetPage(id, deleted: true);
        }
        await ReloadTreeAsync();
        if (CurrentSectionPages().FirstOrDefault() is { } p) OpenPage(p.Id);
        await Task.Delay(500);
    }

    /// <summary>The window plus every open popup (menus, flyouts, dialogs live outside Root).</summary>
    private async Task<CanvasRenderTarget> CaptureWithPopupsAsync(StringBuilder? log = null)
    {
        var target = await CaptureRootAsync();
        double s = Root.XamlRoot.RasterizationScale;
        var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot);
        for (int i = popups.Count - 1; i >= 0; i--)
        {
            log?.AppendLine($"    popup: {popups[i].Child?.GetType().Name} {(popups[i].Child as FrameworkElement)?.ActualWidth}x{(popups[i].Child as FrameworkElement)?.ActualHeight}");
            if (popups[i].Child is not FrameworkElement child || child.ActualWidth < 1 || child.ActualHeight < 1) continue;
            try
            {
                var rtb = new RenderTargetBitmap();
                await rtb.RenderAsync(child);
                if (rtb.PixelWidth == 0 && child is ContentControl { Content: FrameworkElement inner })
                {
                    // A flyout in its own window does not render as a whole; its content does.
                    child = inner;
                    await rtb.RenderAsync(child);
                }
                log?.AppendLine($"    {rtb.PixelWidth}x{rtb.PixelHeight} px at {child.TransformToVisual(null).TransformPoint(new Point(0, 0))}");
                if (rtb.PixelWidth == 0) continue;
                var pixels = (await rtb.GetPixelsAsync()).ToArray();
                using var bmp = CanvasBitmap.CreateFromBytes(CanvasDevice.GetSharedDevice(), pixels, rtb.PixelWidth, rtb.PixelHeight,
                    Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized);
                var at = child.TransformToVisual(null).TransformPoint(new Point(0, 0));
                using var ds = target.CreateDrawingSession();
                ds.DrawImage(bmp, (float)(at.X * s), (float)(at.Y * s));
            }
            catch (Exception e) { log?.AppendLine("    popup not captured: " + e.Message); }
        }
        return target;
    }

    private void UseLook(VisualStyle style, ThemeMode theme, BackdropKind material = BackdropKind.MicaAlt)
    {
        Settings.Style = style;
        Settings.Theme = theme;
        Settings.Backdrop = material;
        ApplyDeviceTuning();
        ApplyBackdrop();
        ApplyResponsiveLayout(instantNav: true);
    }

    private async Task CheckSurfacesAsync(string folder, StringBuilder report)
    {
        report.AppendLine("== surfaces");
        async Task Shot(string name)
        {
            using var shot = await CaptureWithPopupsAsync(name.Contains("flyout", StringComparison.Ordinal) ? report : null);
            await shot.SaveAsync(Path.Combine(folder, name + ".png"));
        }
        void CloseToolFlyout() => _toolFlyout?.Hide();

        foreach (var style in new[] { VisualStyle.Fluent, VisualStyle.Glass })
        foreach (var theme in new[] { ThemeMode.Dark, ThemeMode.Light })
        {
            string look = $"{(style == VisualStyle.Glass ? "aurora" : "fluent")}-{theme}".ToLowerInvariant();
            Settings.NavigatorPinned = false;
            _navWantOpen = false;
            UseLook(style, theme);
            foreach (var dock in new[] { DockSide.Bottom, DockSide.Left, DockSide.Right, DockSide.Top })
            {
                ApplyDock(dock);
                await Task.Delay(350);
                await Shot($"s-{look}-dock-{dock}".ToLowerInvariant());
            }
            OnSelectionChanged(new Rect(500, 320, 260, 140));
            ShowToast("Saved Lecture notes.pdf");
            await Task.Delay(450);
            await Shot($"s-{look}-selection-toast");
            OnSelectionChanged(null);

            foreach (var kind in new[] { ToolKind.Pen, ToolKind.Highlighter, ToolKind.Eraser, ToolKind.Shapes, ToolKind.Fill })
            {
                ShowToolSettings(kind, 0, _toolbar);
                await Task.Delay(400);
                await Shot($"s-{look}-flyout-{kind}".ToLowerInvariant());
                CloseToolFlyout();
                await Task.Delay(250);
            }
            _toolbar.Overflow.ShowAt(_toolbar);
            await Task.Delay(400);
            await Shot($"s-{look}-overflow");
            _toolbar.Overflow.Hide();

            foreach (var tab in new[] { PaletteTab.All, PaletteTab.Tags, PaletteTab.Commands })
            {
                OpenCommandPalette(tab, fromKeyboard: true);
                await Task.Delay(450);
                await Shot($"s-{look}-palette-{tab}".ToLowerInvariant());
                PaletteControl.Close(instant: true);
                await Task.Delay(120);
            }

            foreach (string tab in SettingsTabs)
            {
                var open = SettingsDialogAsync(tab);
                await Task.Delay(750);
                await Shot($"s-{look}-settings-{new string(tab.Where(char.IsLetter).ToArray())}".ToLowerInvariant());
                if (tab == "Pointer" && theme == ThemeMode.Dark && style == VisualStyle.Fluent) ReportPointerColor(report);
                HideDialogs();
                await open;
                await Task.Delay(150);
            }
            var setup = PageSetupDialogAsync(new PageLayout { Background = BackgroundSpec.Graph1mm }, forDefaults: false);
            await Task.Delay(700);
            await Shot($"s-{look}-page-setup");
            HideDialogs();
            await setup;
        }

        // Does the "Text & tags" menu keep the text being edited open?
        UseLook(VisualStyle.Fluent, ThemeMode.Dark);
        _engine!.TagAtCursor(1);
        await Task.Delay(600);
        report.AppendLine($"  text editor open: {_editor?.IsEditing}");
        await Shot("s-text-editor");
        _toolbar.Overflow.ShowAt(_toolbar);
        await Task.Delay(400);
        report.AppendLine($"  still open with the toolbar menu open: {_editor?.IsEditing}");
        _editor?.SetParagraphKind(ParagraphKind.Heading1);
        _toolbar.Overflow.Hide();
        await Task.Delay(400);
        report.AppendLine($"  and after it closed: {_editor?.IsEditing}");
        await Shot("s-text-editor-heading");
        _engine.Undo();
        await Task.Delay(400);
    }

    private void ReportPointerColor(StringBuilder report)
    {
        // Opening the Pointer section must not change its choices (the hex box raises TextChanged when it first shows).
        var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot);
        var combos = new List<string>();
        void Walk(DependencyObject d)
        {
            if (d is ComboBox { SelectedItem: string t }) combos.Add(t);
            for (int i = 0, n = VisualTreeHelper.GetChildrenCount(d); i < n; i++) Walk(VisualTreeHelper.GetChild(d, i));
        }
        for (int i = 0; i < popups.Count; i++) if (popups[i].Child is { } c) Walk(c);
        report.AppendLine($"  pointer choices: {string.Join(" | ", combos)} (stored color mode: {Settings.Pointer.ColorMode})");
    }

    /// <summary>Settings > Performance: a mode sets every option, changing an option makes it Custom, and Save keeps the choice.</summary>
    private async Task CheckPerformanceTabAsync(Func<string, Task> shot, Action<string, bool> check)
    {
        var before = PerformanceOptions.From(Settings);
        var found = new List<FrameworkElement>();
        void Walk(DependencyObject d)
        {
            if (d is ScrollViewer or Button or Border { Tag: Shell.OptionStepper }) found.Add((FrameworkElement)d);
            for (int i = 0, n = VisualTreeHelper.GetChildrenCount(d); i < n; i++) Walk(VisualTreeHelper.GetChild(d, i));
        }
        async Task<Task> OpenAsync()
        {
            var open = SettingsDialogAsync("Performance");
            await Task.Delay(750);
            found.Clear();
            var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot);
            for (int i = 0; i < popups.Count; i++) if (popups[i].Child is { } c) Walk(c);
            return open;
        }
        void Click(Button b) => ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(b)).Invoke();
        string NameOf(DependencyObject d) => Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(d);
        Button Tile(PerformancePreset preset) => found.OfType<Button>().First(b => b.Tag is PerformancePreset p && p == preset);
        bool Chosen(PerformancePreset preset) => found.OfType<Button>().Where(b => b.Tag is PerformancePreset && NameOf(b).EndsWith("selected", StringComparison.Ordinal)).Select(b => (PerformancePreset)b.Tag).SequenceEqual(new[] { preset });
        // The arrow to the next choice, named after the option and what it is now.
        Button Next(string option) => found.OfType<Button>().First(b => NameOf(b).StartsWith(option + ": ", StringComparison.Ordinal));

        foreach (var (style, theme) in new[] { (VisualStyle.Fluent, ThemeMode.Dark), (VisualStyle.Fluent, ThemeMode.Light), (VisualStyle.Glass, ThemeMode.Dark), (VisualStyle.Glass, ThemeMode.Light) })
        {
            UseLook(style, theme);
            string look = $"{(style == VisualStyle.Glass ? "aurora" : "fluent")}-{theme}".ToLowerInvariant();
            var open = await OpenAsync();
            await shot($"performance-{look}-1");
            var scroller = found.OfType<ScrollViewer>().Where(v => v.ScrollableHeight > 0).OrderByDescending(v => v.ScrollableHeight).First();
            scroller.ChangeView(null, 430, null, disableAnimation: true);
            await Task.Delay(300);
            await shot($"performance-{look}-2");
            scroller.ChangeView(null, scroller.ScrollableHeight, null, disableAnimation: true);
            await Task.Delay(300);
            await shot($"performance-{look}-3");
            HideDialogs();
            await open;
            await Task.Delay(150);
        }

        UseLook(VisualStyle.Fluent, ThemeMode.Dark);
        Settings.CustomPerformance = null;
        async Task SaveAsync(Task open)
        {
            Click(found.OfType<Button>().First(b => b.Name == "PrimaryButton"));
            await open;
            await Task.Delay(300);
        }
        foreach (var mode in PerformancePresets.All)
        {
            var open = await OpenAsync();
            Click(Tile(mode));
            await Task.Delay(150);
            await shot($"performance-mode-{mode}".ToLowerInvariant());
            check($"preset {mode} shows as chosen", Chosen(mode));
            await SaveAsync(open);
            check($"preset {mode} is saved with all its options", PerformanceOptions.From(Settings) == PerformancePresets.Options(mode));
        }
        var quality = PerformancePresets.Options(PerformancePreset.RichestVisuals); // chosen last
        {
            var open = await OpenAsync();
            Click(Next("Frame rate limit"));
            await Task.Delay(150);
            check("changing one option shows Custom", Chosen(PerformancePreset.Custom));
            await shot("performance-mode-custom");
            Click(Next("V-Sync"));
            Click(Tile(PerformancePreset.Automatic));
            check("a preset replaces it", Chosen(PerformancePreset.Automatic));
            HideDialogs();
            await open;
            check("Cancel changes nothing", PerformanceOptions.From(Settings) == quality && Settings.CustomPerformance is null);
        }
        var mine = quality with { FrameRate = LowLatencyMode.Fps150, VerticalSync = true };
        {
            var open = await OpenAsync();
            Click(Next("Frame rate limit"));
            Click(Next("V-Sync"));
            Click(Tile(PerformancePreset.Automatic));
            await SaveAsync(open);
            check("a custom mix is remembered behind a preset", Settings.CustomPerformance == mine && PerformanceOptions.From(Settings) == PerformancePresets.Options(PerformancePreset.Automatic));
            open = await OpenAsync();
            Click(Tile(PerformancePreset.Custom));
            check("Custom brings it back", Chosen(PerformancePreset.Custom));
            await SaveAsync(open);
            check("and saves it", PerformanceOptions.From(Settings) == mine);
        }
        before.ApplyTo(Settings);
        Settings.CustomPerformance = null;
        ApplyDeviceTuning();
        ApplyBackdrop();
    }

    private void HideDialogs()
    {
        var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot);
        for (int i = 0; i < popups.Count; i++)
            if (popups[i].Child is ContentDialog d) d.Hide();
    }

    /// <summary>Long names everywhere, and a section with 1000 pages: what it looks like and how long the navigator takes.</summary>
    private async Task CheckLargeNotebookAsync(string folder, StringBuilder report)
    {
        report.AppendLine("== large notebook");
        const string Long = "A really long name that cannot possibly fit into the column it is shown in";
        var (nb, sec, page) = await _storage!.Write(s =>
        {
            var n = s.CreateNotebook(Long + " (notebook)", 0xFF8AA8E4);
            var first = s.CreateSection(n.Id, null, Long + " (section)", 0xFF91BAAE);
            for (int i = 0; i < 30; i++) s.CreateSection(n.Id, null, $"Section {i + 2}", SectionColors.ForIndex(i));
            PageInfo last = null!;
            for (int i = 0; i < 1000; i++)
                last = s.CreatePage(first.Id, i % 50 == 0 ? $"{Long} {i}" : $"Lecture {i}", new PageLayout(), i % 7 == 3 ? 1 : 0);
            s.SetFavorite(last.Id, true);
            s.MarkOpened(last.Id);
            return (n, first, last);
        });
        Settings.NavigatorPinned = true;
        _navWantOpen = true;
        var lap = Stopwatch.StartNew();
        async Task Time(string what, Func<Task> act)
        {
            lap.Restart();
            await act();
            double call = lap.Elapsed.TotalMilliseconds;
            NavigatorControl.UpdateLayout();
            report.AppendLine($"  {what}: {call:0.0} ms, with layout {lap.Elapsed.TotalMilliseconds:0.0} ms");
            await Task.Delay(400);
        }
        Task Sync(Action a) { a(); return Task.CompletedTask; }
        await Time("show the notebook (1000 pages)", () => ReloadTreeAsync(nb.Id, sec.Id, page.Id));
        await Time("open its last page", () => Sync(() => OpenPage(page.Id)));
        foreach (var theme in new[] { ThemeMode.Dark, ThemeMode.Light })
        {
            UseLook(VisualStyle.Fluent, theme);
            await Task.Delay(400);
            using var shot = await CaptureRootAsync();
            await shot.SaveAsync(Path.Combine(folder, $"long-names-{theme}.png".ToLowerInvariant()));
        }
        report.AppendLine("  " + NavigatorControl.UiCheckScroll());
        await Time("reload (a star, a rename)", () => ReloadTreeAsync());
        report.AppendLine("  after the reload " + NavigatorControl.UiCheckScroll());
        await Time("previous page", () => Sync(() => OpenAdjacentPage(-1)));
        await Time("search 'e' (every page matches)", () => Sync(() => { NavigatorControl.UiCheckSearch("e"); NavigatorControl.UiCheckRebuild(); }));
        using (var shot = await CaptureRootAsync()) await shot.SaveAsync(Path.Combine(folder, "long-names-search.png"));
        NavigatorControl.UiCheckSearch("");
        await Time("palette", () => OpenCommandPaletteAsync(PaletteTab.All, true));
        using (var shot = await CaptureRootAsync()) await shot.SaveAsync(Path.Combine(folder, "long-names-palette.png"));
        PaletteControl.Close(instant: true);
        NavigatorControl.SwitchView(NavigatorView.Recent);
        await Task.Delay(500);
        using (var shot = await CaptureRootAsync()) await shot.SaveAsync(Path.Combine(folder, "long-names-recent.png"));
    }

    /// <summary>Checks compact, narrow, laptop, and wide window sizes, right-hand sidebar, section tabs, low-latency mode persistence, and real PDF/PNG/SVG exports.</summary>
    private async Task CheckWindowSizesAndModesAsync(string folder, StringBuilder report)
    {
        report.AppendLine("== window sizes, low latency & exports");
        void Check(string what, bool ok, string detail = "") =>
            report.AppendLine($"  {(ok ? "ok  " : "FAIL")} {what}{(detail.Length > 0 ? ": " + detail : "")}");

        var prevSize = _windows.AppWindow.Size;
        var prevRight = Settings.SidebarOnRight;
        var prevTabs = Settings.ShowSectionTabs;
        var prevLowLat = Settings.LowLatencyMode;
        var prevDock = Settings.ToolbarDock;
        try
        {
            var sizes = new[] { (800, 620, "compact"), (640, 960, "narrow"), (1280, 720, "laptop"), (1860, 1040, "wide") };
            foreach (var (w, h, label) in sizes)
            {
                _windows.AppWindow.Resize(new Windows.Graphics.SizeInt32(w, h));
                UseLook(label is "narrow" or "wide" ? VisualStyle.Glass : VisualStyle.Fluent,
                        label is "compact" or "wide" ? ThemeMode.Dark : ThemeMode.Light);
                Settings.SidebarOnRight = label == "narrow";
                Settings.ShowSectionTabs = label == "laptop";
                ApplyDock(label == "compact" ? DockSide.Bottom : DockSide.Top);
                await Task.Delay(350);
                using var shot = await CaptureRootAsync();
                await shot.SaveAsync(Path.Combine(folder, $"size-{label}-{w}x{h}.png"));
                Check($"window {label} ({w}x{h}) Root valid", Root.ActualWidth > 100 && Root.ActualHeight > 100,
                    $"{Root.ActualWidth:0}x{Root.ActualHeight:0}, PageHost {PageHost.ActualWidth:0}x{PageHost.ActualHeight:0}");
            }

            // Battery saver 75% and low-latency 150% / 200% apply & JSON persistence check
            foreach (var mode in new[] { LowLatencyMode.BatterySaver75, LowLatencyMode.Fps150, LowLatencyMode.Fps200, LowLatencyMode.Off })
            {
                Settings.LowLatencyMode = mode;
                ApplyDeviceTuning();
                _settings.SaveNow();
                var reloaded = Nib.Core.Serialization.NibJson.DeserializeSettings(File.ReadAllText(Nib.App.Services.AppPaths.Settings));
                await Task.Delay(120);
                Check($"low-latency {mode} persisted", reloaded?.LowLatencyMode == mode,
                    $"target={Nib.Core.Diagnostics.PerfCounters.Instance.TargetFps:0} fps");
            }

            // Real PDF / PNG / SVG export checks on a fresh sample page
            string expDir = Path.Combine(folder, "exports");
            Directory.CreateDirectory(expDir);
            var samplePts = new[]
            {
                new InkPoint(80, 120, 0.5f, 0, 0, -1, 0),
                new InkPoint(240, 180, 0.8f, 15, -10, -1, 16),
                new InkPoint(420, 130, 0.4f, 0, 0, -1, 32),
            };
            var samplePage = new Nib.Core.Export.ExportPage("Export check",
                new PageLayout { Mode = PageMode.Fixed, Paper = PaperSize.A4, Background = BackgroundSpec.CollegeRuled },
                new[] { new Stroke(999902, 1, PenKind.Fountain, 0xFF1F6FEBu, 3f, PenDynamics.Default, StrokeFlags.HasPressure | StrokeFlags.HasTilt, samplePts) },
                new[] { new TextContainer(999903, 2, 80, 260, 420, RichText.FromPlain("Nib export verification — low latency build")) });
            string pdfPath = Path.Combine(expDir, "page.pdf");
            string svgPath = Path.Combine(expDir, "page.svg");
            string pngPath = Path.Combine(expDir, "page.png");
            var pdfOpts = new Nib.Core.Export.PdfExportOptions { Title = "Export check", IncludeBackground = true };
            var outliner = new GlyphOutliner(CanvasDevice.GetSharedDevice(), _tags);
            using (var fs = File.Create(pdfPath))
                await Task.Run(() => Nib.Core.Export.PdfExporter.Export(new[] { samplePage }, fs, pdfOpts, outliner));
            byte[] pdfBytes = File.ReadAllBytes(pdfPath);
            Check("export PDF valid", pdfBytes.Length > 500 && System.Text.Encoding.ASCII.GetString(pdfBytes, 0, 5) == "%PDF-", $"{pdfBytes.Length} bytes");

            var sheets = Nib.Core.Export.PdfExporter.Paginate(samplePage, pdfOpts);
            using (var sw = new StringWriter())
            {
                Nib.Core.Export.SvgExporter.WriteSheet(samplePage, sheets[0], true, outliner, sw, "Export check");
                string svg = sw.ToString();
                File.WriteAllText(svgPath, svg);
                Check("export SVG valid", svg.Length > 200 && svg.Contains("<svg", StringComparison.Ordinal) && svg.Contains("</svg>", StringComparison.Ordinal), $"{svg.Length} chars");
            }

            await Nib.App.Services.PngExporter.WriteSheetAsync(samplePage, sheets[0], true, 120, _tags, pngPath);
            byte[] pngBytes = File.ReadAllBytes(pngPath);
            Check("export PNG valid", pngBytes.Length > 1000 && pngBytes[0] == 0x89 && pngBytes[1] == 0x50 && pngBytes[2] == 0x4E && pngBytes[3] == 0x47, $"{pngBytes.Length} bytes");
        }
        finally
        {
            Settings.SidebarOnRight = prevRight;
            Settings.ShowSectionTabs = prevTabs;
            Settings.LowLatencyMode = prevLowLat;
            ApplyDock(prevDock);
            ApplyDeviceTuning();
            _windows.AppWindow.Resize(prevSize);
            await Task.Delay(200);
        }
    }
}
