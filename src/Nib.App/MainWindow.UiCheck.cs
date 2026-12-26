using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Nib.Core.Model;
using Windows.Foundation;

namespace Nib.App;

/// <summary>
/// Development check (<c>--ui-check &lt;folder&gt;</c>, always with <c>--data</c> on a scratch folder): renders the window in
/// every theme × window material × navigator mode to PNGs and reports what sits under points across the navigator, so a
/// pane that looks right but can't be clicked shows up without anyone driving the UI. Exits when done.
/// </summary>
public sealed partial class MainWindow
{
    private void RunUiCheck(string folder) => _ui.TryEnqueue(async () =>
    {
        var report = new StringBuilder();
        try
        {
            Directory.CreateDirectory(folder);
            if (_options.DataFolder is null) throw new InvalidOperationException("--ui-check changes settings and adds pages: run it with --data on a scratch folder.");
            _windows.AppWindow.Resize(new Windows.Graphics.SizeInt32(1500, 940));
            await Task.Delay(2500); // tree load + first layout
            if (OnlyFeatures)
            {
                await CheckFeaturesAsync(folder, report);
                File.WriteAllText(Path.Combine(folder, "report.txt"), report.ToString());
                Application.Current.Exit();
                return;
            }

            // Fluent first, whatever the settings copied into the scratch folder say: with Style = Glass every shot of this
            // pass was Aurora, and the window materials were never really checked.
            Settings.Style = VisualStyle.Fluent;
            Settings.PerformanceProfile = PerformanceProfile.Balanced;
            Settings.AccentSource = AccentSource.Windows;
            ApplyDeviceTuning();
            report.AppendLine($"== fluent pass: tokens glass={Shell.DesignTokens.Glass}");
            var tiles = new System.Collections.Generic.List<(string Name, CanvasRenderTarget Shot)>();
            foreach (var theme in new[] { ThemeMode.Dark, ThemeMode.Light })
            foreach (var material in new[] { BackdropKind.MicaAlt, BackdropKind.Mica, BackdropKind.Acrylic, BackdropKind.None })
            foreach (bool pinned in new[] { false, true })
            {
                string name = $"{theme}-{material}-{(pinned ? "pinned" : "overlay")}".ToLowerInvariant();
                Settings.Theme = theme;
                Settings.Backdrop = material;
                Settings.NavigatorPinned = pinned;
                _navWantOpen = true;
                ApplyBackdrop();
                ApplyResponsiveLayout(instantNav: true);
                await Task.Delay(600);
                var shot = await CaptureRootAsync();
                await shot.SaveAsync(Path.Combine(folder, name + ".png"));
                tiles.Add((name, shot));
                report.AppendLine($"== {name}");
                AppendHitReport(report);
            }

            await SaveSheetAsync(Path.Combine(folder, "sheet-dark.png"), tiles.GetRange(0, 8));
            await SaveSheetAsync(Path.Combine(folder, "sheet-light.png"), tiles.GetRange(8, 8));

            // The Glass style (Immersive profile's default): same probes, plus the toolbar and minimap surfaces it restyles.
            var glassTiles = new System.Collections.Generic.List<(string Name, CanvasRenderTarget Shot)>();
            var savedProfile = Settings.PerformanceProfile;
            Settings.PerformanceProfile = PerformanceProfile.Immersive;
            Settings.Style = VisualStyle.Auto;
            ApplyDeviceTuning();
            report.AppendLine($"== glass: style resolves to {VisualStyleRules.Resolve(Settings.Style, Settings.PerformanceProfile)}, tokens glass={Shell.DesignTokens.Glass}");
            foreach (var theme in new[] { ThemeMode.Dark, ThemeMode.Light })
            foreach (var material in new[] { BackdropKind.None, BackdropKind.Acrylic }) // ignored by Aurora: both must look the same
            foreach (bool pinned in new[] { false, true })
            {
                string name = $"aurora-{theme}-{material}-{(pinned ? "pinned" : "overlay")}".ToLowerInvariant();
                Settings.Theme = theme;
                Settings.Backdrop = material;
                Settings.NavigatorPinned = pinned;
                _navWantOpen = true;
                ApplyBackdrop();
                ApplyResponsiveLayout(instantNav: true);
                await Task.Delay(600);
                var shot = await CaptureRootAsync();
                await shot.SaveAsync(Path.Combine(folder, name + ".png"));
                glassTiles.Add((name, shot));
                report.AppendLine($"== {name}");
                AppendHitReport(report);
            }
            await SaveSheetAsync(Path.Combine(folder, "sheet-aurora.png"), glassTiles);
            // A custom accent (Settings > Look & layout > Accent color) instead of the Windows accent.
            Settings.Theme = ThemeMode.Dark; Settings.NavigatorPinned = true; Settings.AccentColor = 0xFF00A86Bu; Settings.AccentSource = AccentSource.Custom;
            ApplyBackdrop(); ApplyResponsiveLayout(instantNav: true);
            await Task.Delay(600);
            await (await CaptureRootAsync()).SaveAsync(Path.Combine(folder, "aurora-custom-jade-dark.png"));
            report.AppendLine($"== aurora custom jade: fill {Shell.DesignTokens.GlassColors.AccentFillDark:X8}");
            report.AppendLine($"== aurora accent {Shell.DesignTokens.GlassColors.AccentFillDark:X8} / stroke {Shell.DesignTokens.GlassColors.AccentStrokeDark:X8} / panel {Shell.DesignTokens.GlassColors.PanelDark:X8}");
            Settings.PerformanceProfile = savedProfile;
            Settings.Backdrop = BackdropKind.MicaAlt;
            ApplyDeviceTuning();
            ApplyBackdrop();
            await Task.Delay(600);
            await (await CaptureRootAsync()).SaveAsync(Path.Combine(folder, "fluent-custom-jade-dark.png"));
            report.AppendLine($"== fluent custom jade: accent {Shell.DesignTokens.AccentArgb(true):X8}");
            Settings.AccentSource = AccentSource.Wallpaper;
            ApplyBackdrop();
            await Task.Delay(600);
            await (await CaptureRootAsync()).SaveAsync(Path.Combine(folder, "fluent-wallpaper-dark.png"));
            report.AppendLine($"== fluent wallpaper: sampled {(_wallpaperColors is { } wc ? wc.Primary.ToString("X8") : "none")}, accent {Shell.DesignTokens.AccentArgb(true):X8}");
            Settings.AccentColor = null; Settings.AccentSource = AccentSource.Windows;
            ApplyBackdrop();
            report.AppendLine($"== back to {Settings.PerformanceProfile}: tokens glass={Shell.DesignTokens.Glass}");

            // The other navigator views, dark Mica Alt floating (Ivaylo's setup).
            Settings.Theme = ThemeMode.Dark; Settings.Backdrop = BackdropKind.MicaAlt; Settings.NavigatorPinned = false;
            ApplyBackdrop(); ApplyResponsiveLayout(instantNav: true);
            var views = new System.Collections.Generic.List<(string Name, CanvasRenderTarget Shot)>();
            foreach (var view in new[] { Shell.NavigatorView.Recent, Shell.NavigatorView.Favorites, Shell.NavigatorView.Tags, Shell.NavigatorView.Notebooks })
            {
                NavigatorControl.SwitchView(view);
                await Task.Delay(700);
                views.Add((view.ToString(), await CaptureRootAsync()));
            }
            NavigatorControl.UiCheckSearch("untitled");
            await Task.Delay(500);
            views.Add(("search: untitled", await CaptureRootAsync()));
            NavigatorControl.UiCheckSearch("");
            Settings.Theme = ThemeMode.Light; ApplyBackdrop(); ApplyResponsiveLayout(instantNav: true);
            await Task.Delay(500);
            NavigatorControl.SwitchView(Shell.NavigatorView.Recent);
            await Task.Delay(600);
            views.Add(("light Recent", await CaptureRootAsync()));
            NavigatorControl.SwitchView(Shell.NavigatorView.Notebooks);
            await Task.Delay(400);
            report.AppendLine("== light notebooks after switching back");
            AppendHitReport(report);
            await SaveSheetAsync(Path.Combine(folder, "sheet-views.png"), views);

            // Behaviour: browse to the second section, open its first page, come back.
            Settings.NavigatorPinned = true; ApplyResponsiveLayout(instantNav: true);
            await Task.Delay(400);
            report.AppendLine("== behaviour");
            long before = _pageId;
            report.AppendLine("  start            " + NavigatorControl.UiCheckState());
            report.AppendLine($"  browse section 2 -> {NavigatorControl.UiCheckActivate(section: true, 1)}  " + NavigatorControl.UiCheckState());
            await Task.Delay(300);
            report.AppendLine($"  open its page 1  -> {NavigatorControl.UiCheckActivate(section: false, 0)}");
            await Task.Delay(900);
            report.AppendLine($"  page {before} -> {_pageId} ({(_pageId != before ? "switched" : "NOT switched")})  " + NavigatorControl.UiCheckState());
            report.AppendLine($"  back to section 1 -> {NavigatorControl.UiCheckActivate(section: true, 0)}  page 2 -> {NavigatorControl.UiCheckActivate(section: false, 1)}");
            await Task.Delay(900);
            report.AppendLine($"  now page {_pageId}  " + NavigatorControl.UiCheckState());

            report.AppendLine("  section menu: " + NavigatorControl.UiCheckContextMenu(section: true, 0));
            await Task.Delay(300);
            report.AppendLine("  page menu:    " + NavigatorControl.UiCheckContextMenu(section: false, 0));
            await Task.Delay(300);

            // Inline title editing: frame and box sizes at rest and while focused.
            report.AppendLine("== title");
            report.AppendLine($"rest  frame {TitleEditFrame.ActualWidth:0}x{TitleEditFrame.ActualHeight:0}  box {TitleBox.ActualWidth:0}x{TitleBox.ActualHeight:0}");
            TitleBox.Focus(FocusState.Programmatic);
            await Task.Delay(400);
            report.AppendLine($"focus frame {TitleEditFrame.ActualWidth:0}x{TitleEditFrame.ActualHeight:0}  box {TitleBox.ActualWidth:0}x{TitleBox.ActualHeight:0}");
            await (await CaptureRootAsync()).SaveAsync(Path.Combine(folder, "title-focused.png"));

            await CheckInkAsync(folder, report);
            await CheckAntiAliasingAsync(folder, report);
            await CheckTitlesAsync(report);
            await CheckSurfacesAsync(folder, report);
            await CheckWindowSizesAndModesAsync(folder, report);
            await CheckLargeNotebookAsync(folder, report);
            // NIB_UI_CHECK=looks leaves the features to a second run, so both halves can run at once.
            if (Environment.GetEnvironmentVariable("NIB_UI_CHECK") != "looks") await CheckFeaturesAsync(folder, report);
        }
        catch (Exception e)
        {
            report.AppendLine("FAILED: " + e);
        }
        File.WriteAllText(Path.Combine(folder, "report.txt"), report.ToString());
        Application.Current.Exit();
    });

    /// <summary>Lays the left 400 x 760 DIPs of each shot side by side (4 per row) at 60 %, labelled.</summary>
    private async Task SaveSheetAsync(string path, System.Collections.Generic.List<(string Name, CanvasRenderTarget Shot)> shots)
    {
        double s = Root.XamlRoot?.RasterizationScale ?? 1;
        float tw = 360f * 0.6f, th = 760f * 0.6f;
        int cols = 4, rows = (shots.Count + cols - 1) / cols;
        using var sheet = new CanvasRenderTarget(CanvasDevice.GetSharedDevice(), cols * (tw + 8), rows * (th + 26), 96);
        using (var ds = sheet.CreateDrawingSession())
        {
            ds.Clear(Windows.UI.Color.FromArgb(255, 0x80, 0x80, 0x80));
            for (int i = 0; i < shots.Count; i++)
            {
                float x = (i % cols) * (tw + 8), y = (i / cols) * (th + 26);
                ds.DrawText(shots[i].Name, x + 4, y + 2, Windows.UI.Color.FromArgb(255, 0, 0, 0), s_sheetLabel);
                ds.DrawImage(shots[i].Shot, new Rect(x, y + 22, tw, th), new Rect(0, 0, 360 * s, 760 * s));
            }
        }
        await sheet.SaveAsync(path);
    }

    private static readonly Microsoft.Graphics.Canvas.Text.CanvasTextFormat s_sheetLabel = new() { FontSize = 13, WordWrapping = Microsoft.Graphics.Canvas.Text.CanvasWordWrapping.NoWrap };

    private async Task<CanvasRenderTarget> CaptureRootAsync()
    {
        var rtb = new RenderTargetBitmap();
        await rtb.RenderAsync(Root);
        var pixels = (await rtb.GetPixelsAsync()).ToArray();
        var device = CanvasDevice.GetSharedDevice();
        using var bmp = CanvasBitmap.CreateFromBytes(device, pixels, rtb.PixelWidth, rtb.PixelHeight,
            Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized);
        // The system backdrop and the page swap chain aren't captured: lay the window over a stand-in for Mica
        // (Windows' Mica base colors) and a stand-in page so translucent chrome reads as it does on screen.
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var target = new CanvasRenderTarget(device, rtb.PixelWidth, rtb.PixelHeight, 96);
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(dark ? Windows.UI.Color.FromArgb(255, 0x20, 0x1C, 0x2A) : Windows.UI.Color.FromArgb(255, 0xF1, 0xEE, 0xF5));
            var page = PageCard.TransformToVisual(Root).TransformPoint(new Point(0, 0));
            double s = Root.XamlRoot?.RasterizationScale ?? 1;
            ds.FillRectangle((float)(page.X * s), (float)(page.Y * s), (float)(PageCard.ActualWidth * s), (float)(PageCard.ActualHeight * s),
                _darkPages ? Windows.UI.Color.FromArgb(255, 0x05, 0x05, 0x07) : Windows.UI.Color.FromArgb(255, 0xFA, 0xFA, 0xFC));
            ds.DrawImage(bmp);
        }
        return target;
    }

    private void AppendHitReport(StringBuilder report)
    {
        if (NavDrawerHost.Visibility != Visibility.Visible) { report.AppendLine("navigator not visible"); return; }
        var origin = NavDrawerHost.TransformToVisual(null).TransformPoint(new Point(0, 0));
        int inside = 0, total = 0;
        foreach (double y in new[] { 20.0, 60, 100, 140, 180, 220, 260, 300, 340 })
        foreach (double x in new[] { 30.0, 140, 250 })
        {
            var p = new Point(origin.X + x, origin.Y + y);
            var hits = new System.Collections.Generic.List<UIElement>(3);
            foreach (var el in VisualTreeHelper.FindElementsInHostCoordinates(p, Root)) // no LINQ over WinRT collections under AOT
            {
                hits.Add(el);
                if (hits.Count == 3) break;
            }
            bool inNav = hits.Count > 0 && IsWithin(hits[0], NavigatorControl);
            total++;
            if (inNav) inside++;
            else report.AppendLine($"  ({x:0},{y:0}) top: {string.Join(" > ", hits.Select(Describe))}");
        }
        report.AppendLine($"  {inside}/{total} probe points land in the navigator; drawer {NavDrawerHost.ActualWidth:0}x{NavDrawerHost.ActualHeight:0} hit={NavDrawerHost.IsHitTestVisible} opacity={NavDrawerHost.Opacity}");
    }

    private static bool IsWithin(DependencyObject? d, DependencyObject ancestor)
    {
        for (; d is not null; d = VisualTreeHelper.GetParent(d))
            if (ReferenceEquals(d, ancestor)) return true;
        return false;
    }

    private static string Describe(UIElement e) =>
        e is FrameworkElement f && !string.IsNullOrEmpty(f.Name) ? $"{e.GetType().Name}#{f.Name}" : e.GetType().Name;
}
