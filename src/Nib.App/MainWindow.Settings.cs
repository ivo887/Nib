using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Nib.App.Ink;
using Nib.App.Platform;
using Nib.App.Services;
using Nib.App.Shell;
using Nib.Core.Device;
using Nib.Core.Ink;
using Nib.Core.Layout;
using Nib.Core.Model;
using Windows.System;

namespace Nib.App;

/// <summary>
/// Reordered, searchable Settings dialog:
/// Performance · Look &amp; layout · Pen &amp; touch · Pointer · Saving &amp; export · Shortcuts · About.
/// Everything that trades speed, power and visuals is on Performance, laid out like a game's graphics menu: presets, Custom, and one stepper per option.
/// Every setting card can be found via live cross-section search while keeping live control bindings intact.
/// </summary>
public sealed partial class MainWindow
{
    private static readonly string[] SettingsTabs =
    {
        "Performance",
        "Look & layout",
        "Pen & touch",
        "Pointer",
        "Saving & export",
        "Shortcuts",
        "About",
    };

    private static readonly string[] SettingsGlyphs =
    {
        "\uE945", // SpeedHigh
        "\uE790", // Color
        "\uE76D", // InkingTool / Pen
        "\uE8B0", // Pointer
        "\uE74E", // Save
        "\uE765", // Keyboard
        "\uE946", // Info
    };

    private static int ResolveSettingsTab(string? openTab)
    {
        if (string.IsNullOrWhiteSpace(openTab)) return 0;
        for (int i = 0; i < SettingsTabs.Length; i++)
            if (string.Equals(SettingsTabs[i], openTab, StringComparison.OrdinalIgnoreCase)) return i;
        return openTab.ToLowerInvariant() switch
        {
            "animations" or "device" or "battery" => 0,
            "toolbar" or "layout" or "workspace" or "appearance" or "theme" => 1,
            "pen" or "tilt" or "touch" => 2,
            "saving" or "export" => 4,
            _ => Math.Max(0, Array.FindIndex(SettingsTabs, t => t.Contains(openTab, StringComparison.OrdinalIgnoreCase))),
        };
    }

    // ---- small control helpers -----------------------------------------------------------------

    private static StackPanel Tab() => new() { Spacing = 10, Padding = new Thickness(0, 4, 12, 12) };

    private static TextBlock Hint(string text) => new()
    {
        Text = text, Opacity = 0.65, FontSize = 11.5, TextWrapping = TextWrapping.Wrap,
    };

    private static ToggleSwitch CompactToggle(bool on) => new()
    {
        IsOn = on,
        MinWidth = 0,
        OnContent = "",
        OffContent = "",
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static ComboBox CompactCombo(IEnumerable<string> items, int selected)
    {
        var c = new ComboBox
        {
            MinWidth = 210,
            MaxWidth = 270,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        foreach (var i in items) c.Items.Add(i);
        c.SelectedIndex = Math.Max(0, selected);
        return c;
    }

    private static (StackPanel Host, Slider Slider) CompactSlider(double min, double max, double step, double value, string suffix)
    {
        double clamped = Math.Clamp(value, min, max);
        var s = new Slider
        {
            Minimum = min,
            Maximum = max,
            StepFrequency = step,
            Value = clamped,
            Width = 165,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var readout = new TextBlock
        {
            Text = $"{clamped:0.#}{suffix}",
            Width = 54,
            FontSize = 12,
            Opacity = 0.78,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        DesignTokens.SetTabularNumbers(readout);
        s.ValueChanged += (_, e) => readout.Text = $"{e.NewValue:0.#}{suffix}";
        var host = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        host.Children.Add(s);
        host.Children.Add(readout);
        return (host, s);
    }

    private static Grid SettingRow(string title, string? description, UIElement rightControl)
    {
        var g = new Grid { ColumnSpacing = 16, Padding = new Thickness(0, 6, 0, 6) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new TextBlock { Text = title, FontSize = 13.5, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(description))
            left.Children.Add(new TextBlock { Text = description, FontSize = 11.5, Opacity = 0.62, TextWrapping = TextWrapping.Wrap });
        g.Children.Add(left);

        Grid.SetColumn(rightControl as FrameworkElement ?? throw new InvalidOperationException(), 1);
        g.Children.Add(rightControl);
        return g;
    }

    private static uint[] Swatches => new uint[]
    {
        0xFF000000, 0xFFFFFFFF, 0xFFE53935, 0xFFFB8C00, 0xFFFDD835, 0xFF43A047,
        0xFF00ACC1, 0xFF2B6CB0, 0xFF5E35B1, 0xFFD81B60, 0xFF8D6E63, 0xFF757575,
    };

    private static string Hex(uint argb) => "#" + (argb & 0xFFFFFF).ToString("X6");

    private static bool TryHex(string text, out uint argb)
    {
        argb = 0;
        var t = text.Trim().TrimStart('#');
        if (t.Length != 6 || !uint.TryParse(t, System.Globalization.NumberStyles.HexNumber, null, out var v)) return false;
        argb = 0xFF000000 | v;
        return true;
    }

    private static SolidColorBrush Brush(uint argb) => new(Colors2D.From(argb));

    private sealed class SearchableCard
    {
        public required int TabIndex;
        public required string Section;
        public required string Title;
        public required string SearchText;
        public required StackPanel HomePanel;
        public required FrameworkElement Element;
    }

    // ---- the dialog ----------------------------------------------------------------------------

    private async Task SettingsDialogAsync(string? openTab = null)
    {
        if (_dialogOpen) return; // a double-click on the gear must not build (or show) a second Settings dialog
        var s = Settings;
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var cardBg = DesignTokens.SettingsCardBackground(dark);
        var cardBorder = DesignTokens.CardBorder(dark);
        var rowDivider = DesignTokens.RowDivider(dark);
        var badgeBg = DesignTokens.AccentSubtleFill(dark);

        var searchIndex = new List<SearchableCard>();

        StackPanel Card(StackPanel tab, int tabIndex, string title, string keywords, params UIElement[] children)
        {
            var inner = new StackPanel { Spacing = 2 };
            inner.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4),
            });
            for (int i = 0; i < children.Length; i++)
            {
                // A note between two rows belongs to the first one; it may be hidden, and the rows still need their divider.
                if (children[i] is Grid && (i > 0 && children[i - 1] is Grid || i > 1 && children[i - 1] is TextBlock && children[i - 2] is Grid))
                    inner.Children.Add(new Rectangle { Height = 1, Fill = rowDivider, Margin = new Thickness(0, 1, 0, 1) });
                inner.Children.Add(children[i]);
            }
            var box = new Border
            {
                Background = cardBg,
                BorderBrush = cardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(16, 12, 16, 12),
                Child = inner,
            };
            tab.Children.Add(box);
            searchIndex.Add(new SearchableCard
            {
                TabIndex = tabIndex,
                Section = SettingsTabs[tabIndex],
                Title = title,
                SearchText = $"{SettingsTabs[tabIndex]} {title} {keywords}".ToLowerInvariant(),
                HomePanel = tab,
                Element = box,
            });
            return inner;
        }

        // ===== 0. Performance =====
        var perfTab = Tab();
        OptionStepper Stepper(string name, int selected, params string[] choices) => new(name, choices, selected, dark);
        OptionStepper Switch(string name, bool on) => new(name, on, dark);

        // The presets, as tiles: the one that is on has the accent. Below them, what the options come to.
        var presetTiles = new Dictionary<PerformancePreset, Button>();
        var presetGrid = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 4, 0, 6) };
        foreach (var (preset, glyph) in new[]
        {
            (PerformancePreset.Automatic, "\uE950"), (PerformancePreset.SaveBattery, "\uE83F"), (PerformancePreset.FastestInk, "\uEC4A"),
            (PerformancePreset.RichestVisuals, "\uE790"), (PerformancePreset.Custom, "\uE9E9"),
        })
        {
            var face = new StackPanel { Spacing = 6 };
            face.Children.Add(new FontIcon { Glyph = glyph, FontSize = 20 });
            face.Children.Add(new TextBlock { Text = PerformancePresets.Name(preset), FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Center });
            var tile = new Button
            {
                Content = face, HorizontalAlignment = HorizontalAlignment.Stretch, Height = 74, Padding = new Thickness(2), CornerRadius = new CornerRadius(8),
                Background = DesignTokens.InputWell(dark), BorderThickness = new Thickness(1.5), Tag = preset,
            };
            presetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(tile, presetGrid.Children.Count);
            presetGrid.Children.Add(tile);
            presetTiles[preset] = tile;
        }
        var perfSummary = Hint("");
        var meterRow = new Grid { ColumnSpacing = 24, Margin = new Thickness(0, 8, 0, 2) };
        Action<int> Meter(string name)
        {
            var bars = new Grid { ColumnSpacing = 3, Height = 5 };
            for (int i = 0; i < 5; i++)
            {
                bars.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var bar = new Rectangle { RadiusX = 2, RadiusY = 2 };
                Grid.SetColumn(bar, i);
                bars.Children.Add(bar);
            }
            var cell = new StackPanel { Spacing = 5 };
            cell.Children.Add(new TextBlock { Text = name, FontSize = 11.5, Opacity = 0.78 });
            cell.Children.Add(bars);
            meterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(cell, meterRow.Children.Count);
            meterRow.Children.Add(cell);
            return level =>
            {
                for (int i = 0; i < 5; i++) ((Rectangle)bars.Children[i]).Fill = i < level ? DesignTokens.AccentBrush(dark) : DesignTokens.SubtleBorder(dark);
                AutomationProperties_SetName(cell, $"{name}: {level} of 5");
            };
        }
        var smoothMeter = Meter("Smoothness");
        var visualMeter = Meter("Visuals");
        var powerMeter = Meter("Power use");

        var perfProfile = Stepper("Quality profile", (int)s.PerformanceProfile, "Auto", "Balanced", "Ultra Fast", "Immersive");
        var pacingModes = new[] { LowLatencyMode.BatterySaver75, LowLatencyMode.Off, LowLatencyMode.Fps150, LowLatencyMode.Fps200 };
        int initialPacing = Array.IndexOf(pacingModes, s.LowLatencyMode);
        var lowLatency = Stepper("Frame rate limit", initialPacing < 0 ? 1 : initialPacing,
            pacingModes.Select(m => $"{LowLatencyRules.TargetFps(_device.RefreshHz, m):0} FPS" + (m == LowLatencyMode.Off ? " (display)" : "")).ToArray());
        LowLatencyMode SelectedPacing() => pacingModes[lowLatency.SelectedIndex];
        var verticalSync = Switch("V-Sync", s.VerticalSync);
        var perfMode = Switch("Boost while writing", s.PerformanceModeWhileWriting);
        var autoPrediction = Stepper("Stroke prediction", s.AutoPrediction ? 0 : 1, "Auto", "Manual");
        var (predictionHost, prediction) = CompactSlider(0, 30, 1, s.PredictionMs, " ms");
        var debugToggle = Switch("Performance overlay", s.DebugOverlay);

        var antiAliasing = Stepper("Anti-aliasing", Math.Max(0, Array.IndexOf(AntiAliasingRules.All, s.AntiAliasing)), AntiAliasingRules.All.Select(AntiAliasingRules.Name).ToArray());
        var visualStyle = Stepper("Visual style", (int)s.Style, "Auto", "Fluent", "Aurora");
        var styleNote = Hint("");
        var backdrop = Stepper("Window material", (int)s.Backdrop, "Mica", "Mica Alt", "Acrylic", "Solid color");
        var materialNote = Hint("");
        var anim = s.Animations ?? new AnimationSettings();
        var animEnabled = Switch("Animations", anim.Enabled);
        var animPanes = Switch("Panes & drawers", anim.PaneTransitions);
        var animOverlays = Switch("Overlays & popups", anim.OverlaysAndPopups);
        var animCanvas = Switch("Page zoom & scroll", anim.CanvasMotion);
        var animMicro = Switch("Button feedback", anim.MicroInteractions);
        var animSpeed = Stepper("Animation speed", (int)anim.Speed, "Snappy", "Normal", "Relaxed");
        var animNote = Hint("The Ultra Fast profile turns animations off.");
        var boostNote = Hint("Off while the frame rate is below the display's.");
        var syncNote = Hint("");
        var deviceInfoText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.86, FontSize = 12, IsTextSelectionEnabled = true };

        Card(perfTab, 0, "Preset",
            "performance mode preset automatic auto fastest ink performance save battery richest visuals quality custom speed power graphics",
            presetGrid, perfSummary, meterRow);

        Card(perfTab, 0, "Frame rate & ink",
            "prediction latency p-core refresh rate drr 120hz 240 boost writing performance low latency 150 200 fps frame rate limit vsync v-sync vertical sync tearing oversample hz battery saver 75 eco power",
            SettingRow("Frame rate limit", "While something moves; Nib draws nothing when idle", lowLatency.Element),
            SettingRow("V-Sync", "Whole pictures only. Off shows new frames at once, with a possible tear line in fast motion", verticalSync.Element),
            syncNote,
            SettingRow("Boost while writing", "Raise the display's refresh rate and keep ink on the fast CPU cores", perfMode.Element),
            boostNote,
            SettingRow("Stroke prediction", "Draws slightly ahead of the pen; Auto matches the display and frame rate", autoPrediction.Element),
            SettingRow("Prediction distance", "For Manual; 0 ms turns prediction off", predictionHost));

        Card(perfTab, 0, "Graphics quality",
            "performance profile ultra fast balanced immersive light resources speed ram vram cpu gpu window material mica acrylic solid backdrop anti-aliasing antialiasing aa ssaa supersampling smooth edges ink visual style appearance aurora fluent glass",
            SettingRow("Quality profile", "Memory, background work and how much the interface may use the GPU", perfProfile.Element),
            SettingRow("Anti-aliasing", "Smooth ink edges. SSAA draws finished ink larger and scales it down", antiAliasing.Element),
            SettingRow("Visual style", "Windows' Fluent look, or Aurora's floating glass; Auto follows the quality profile", visualStyle.Element),
            styleNote,
            SettingRow("Window material", "Backdrop behind the window's bars and panels", backdrop.Element),
            materialNote);

        Card(perfTab, 0, "Animations",
            "animation smooth motion transitions panes drawers overlays toast zoom scroll inertia micro speed snappy",
            SettingRow("Animations", "Smooth motion of the interface and the page", animEnabled.Element),
            animNote,
            SettingRow("Panes & drawers", "Side menu, section tabs and settings", animPanes.Element),
            SettingRow("Overlays & popups", "Messages, selection bar, minimap and toolbar", animOverlays.Element),
            SettingRow("Page zoom & scroll", "Eased zoom steps, arrow keys and flings", animCanvas.Element),
            SettingRow("Button feedback", "Buttons press down; in Aurora also hover lift and pointer light", animMicro.Element),
            SettingRow("Animation speed", null, animSpeed.Element));

        Card(perfTab, 0, "This device",
            $"device hardware tuning cpu gpu pen digitizer display oled refresh {_device.ModelName} {_device.CpuName}",
            Hint("What Nib found, and what the options above make of it."),
            deviceInfoText);

        Card(perfTab, 0, "Diagnostics",
            "debug overlay fps latency telemetry tilt readout",
            SettingRow("Developer performance overlay", MenuKit.WithShortcut("Live FPS, latency & tilt", "DebugOverlay"), debugToggle.Element));

        // ===== 2. Pen & touch =====
        var penTab = Tab();
        var tiltCfg = s.Tilt;
        var tiltOn = CompactToggle(tiltCfg.Enabled);
        var (tiltDeadHost, tiltDead) = CompactSlider(0, 20, 1, tiltCfg.DeadZoneDeg, "°");
        var tiltFlipX = CompactToggle(tiltCfg.InvertX);
        var tiltFlipY = CompactToggle(tiltCfg.InvertY);

        // Live interactive Tilt Test Pad: hover or tilt the pen here to verify hardware tilt & nib reaction immediately.
        // All child visuals are IsHitTestVisible=false and animated purely via pre-allocated RenderTransforms so
        // PointerMoved never triggers XAML hit-test re-entrancy or ContentDialog layout loops.
        var tiltCanvas = new Canvas { Width = 140, Height = 76, IsHitTestVisible = false };
        var tiltPadBorder = new Border
        {
            Height = 86,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = cardBorder,
            Background = DesignTokens.InputWell(dark), // an interactive pad reads as a well, like the other inputs on the card
            ManipulationMode = Microsoft.UI.Xaml.Input.ManipulationModes.None,
        };
        var tiltPadGrid = new Grid { ColumnSpacing = 12, Padding = new Thickness(10, 4, 10, 4), IsHitTestVisible = false };
        tiltPadGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
        tiltPadGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tiltPadGrid.Children.Add(tiltCanvas);
        var tiltReadout = new TextBlock
        {
            Text = "Hover or tilt your pen over this pad to test live tilt.\nFountain, Pencil, Brush, Calligraphy, Marker & Watercolor respond.",
            FontSize = 11.5, Height = 54, Opacity = 0.8, TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        Grid.SetColumn(tiltReadout, 1);
        tiltPadGrid.Children.Add(tiltReadout);
        tiltPadBorder.Child = tiltPadGrid;

        var tiltCrossH = new Line { X1 = 56, Y1 = 38, X2 = 84, Y2 = 38, Stroke = Toolbar.Divider(), StrokeThickness = 1, IsHitTestVisible = false };
        var tiltCrossV = new Line { X1 = 70, Y1 = 24, X2 = 70, Y2 = 52, Stroke = Toolbar.Divider(), StrokeThickness = 1, IsHitTestVisible = false };
        var nibTransform = new CompositeTransform { CenterX = 10, CenterY = 10, ScaleX = 1.0, ScaleY = 0.45, Rotation = -45 };
        var tiltNibShape = new Ellipse
        {
            Width = 20, Height = 20,
            Fill = DesignTokens.AccentSubtleFill(dark),
            Stroke = DesignTokens.AccentBrush(dark),
            StrokeThickness = 1.5,
            RenderTransform = nibTransform,
            IsHitTestVisible = false,
        };
        var dotTransform = new TranslateTransform();
        var tiltDot = new Ellipse
        {
            Width = 6, Height = 6,
            Fill = new SolidColorBrush(Colors2D.From(0xFFE53935)),
            RenderTransform = dotTransform,
            IsHitTestVisible = false,
        };
        tiltCanvas.Children.Add(tiltCrossH);
        tiltCanvas.Children.Add(tiltCrossV);
        tiltCanvas.Children.Add(tiltNibShape);
        tiltCanvas.Children.Add(tiltDot);
        Canvas.SetLeft(tiltNibShape, 70 - 10); Canvas.SetTop(tiltNibShape, 38 - 10);
        Canvas.SetLeft(tiltDot, 70 - 3); Canvas.SetTop(tiltDot, 38 - 3);

        TiltSettings ReadTilt() => new()
        {
            Enabled = tiltOn.IsOn,
            DeadZoneDeg = (float)tiltDead.Value,
            InvertX = tiltFlipX.IsOn,
            InvertY = tiltFlipY.IsOn,
        };

        bool padClosed = false, updatingTiltPad = false;
        long lastTiltPadTicks = 0;
        float lastPadRawX = float.NaN, lastPadRawY = float.NaN;
        var previewKind = s.ActivePenPreset.Kind == PenKind.Ballpoint ? PenKind.Fountain : s.ActivePenPreset.Kind;
        var previewDyn = s.ActivePenPreset.Kind == PenKind.Ballpoint
            ? new PenDynamics { TiltSensitivity = 0.85f }
            : s.ActivePenPreset.Dynamics;

        void UpdateTiltPad(Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e, bool force = false)
        {
            if (padClosed || updatingTiltPad) return;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!force && lastTiltPadTicks != 0 && (now - lastTiltPadTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency < 25.0)
                return;
            updatingTiltPad = true;
            try
            {
                var pt = e.GetCurrentPoint(tiltPadBorder);
                if (pt.PointerDeviceType != PointerDeviceType.Pen) return;
                var (rawX, rawY, _, src) = PenTiltReader.Read(pt);
                if (!force && MathF.Abs(rawX - lastPadRawX) < 0.25f && MathF.Abs(rawY - lastPadRawY) < 0.25f) return;
                lastTiltPadTicks = now;
                lastPadRawX = rawX; lastPadRawY = rawY;

                var (ax, ay) = ReadTilt().Apply(rawX, rawY);
                var (lean, az) = TiltMath.ToLeanAndAzimuth(ax, ay);
                var sample = new InkPoint(0, 0, MathF.Max(pt.Properties.Pressure, 0.45f), ax, ay);
                var flags = StrokeFlags.HasPressure | (ax != 0 || ay != 0 ? StrokeFlags.HasTilt : 0);
                NibModel.Compute(previewKind, 5f, previewDyn, flags, sample, 0f, out var fp);

                double sx = Math.Clamp(fp.Rx * 0.42, 0.4, 4.8);
                double sy = Math.Clamp(fp.Ry * 0.42, 0.2, 2.4);
                double deg = float.IsFinite(fp.Angle) ? fp.Angle * 180.0 / Math.PI : 0.0;
                nibTransform.ScaleX = sx;
                nibTransform.ScaleY = sy;
                nibTransform.Rotation = deg;

                dotTransform.X = Math.Clamp(ax / 90.0 * 32.0, -32.0, 32.0);
                dotTransform.Y = Math.Clamp(ay / 90.0 * 24.0, -24.0, 24.0);

                tiltReadout.Text =
                    $"Source: {src} · Lean: {lean:0.0}° · Azimuth: {az:0.0}°\n" +
                    $"Raw: ({rawX:0.0}°, {rawY:0.0}°) → Applied: ({ax:0.0}°, {ay:0.0}°)\n" +
                    $"Preview ({previewKind}): {fp.Rx * 2:0.0} × {fp.Ry * 2:0.0} DIPs";
            }
            catch (Exception) { /* never let pointer telemetry crash the Settings dialog */ }
            finally { updatingTiltPad = false; }
        }
        tiltPadBorder.PointerEntered += (_, e) => UpdateTiltPad(e, force: true);
        tiltPadBorder.PointerMoved += (_, e) => UpdateTiltPad(e);
        tiltPadBorder.PointerPressed += (_, e) => { e.Handled = true; UpdateTiltPad(e, force: true); };

        void TiltEnable() { tiltDead.IsEnabled = tiltFlipX.IsEnabled = tiltFlipY.IsEnabled = tiltOn.IsOn; }
        tiltOn.Toggled += (_, _) => TiltEnable();
        TiltEnable();

        Card(penTab, 2, "Pen tilt",
            "tilt angle lean shade azimuth invert flip dead zone fountain pencil brush calligraphy marker watercolor",
            SettingRow("Use pen tilt", "Fountain, Pencil, Brush, Calligraphy, Marker & Watercolor respond to lean", tiltOn),
            SettingRow("Upright dead zone", "Ignore minor lean around upright", tiltDeadHost),
            SettingRow("Flip tilt horizontally", "Invert left / right axis", tiltFlipX),
            SettingRow("Flip tilt vertically", "Invert up / down axis", tiltFlipY),
            tiltPadBorder,
            Hint("Per-pen tilt strength is in each pen's popover (tap the active pen on the toolbar). Ballpoint ignores tilt."));

        var eraserMode = CompactCombo(new[] { "Stroke (whole strokes)", "Pixel (part of a stroke)" }, (int)s.EraserMode);
        var (eraserSizeHost, eraserSize) = CompactSlider(4, 60, 1, s.EraserSize, " px");
        Card(penTab, 2, "Eraser",
            "eraser stroke pixel size radius",
            SettingRow("Eraser type", "Erase whole strokes or parts of a stroke", eraserMode),
            SettingRow("Eraser diameter", "Screen DIPs regardless of zoom", eraserSizeHost));

        var snapOn = CompactToggle(s.ShapeSnap);
        var (snapHoldHost, snapHold) = CompactSlider(300, 1500, 50, s.ShapeSnapHoldMs, " ms");
        snapHold.IsEnabled = s.ShapeSnap;
        snapOn.Toggled += (_, _) => snapHold.IsEnabled = snapOn.IsOn;
        var snapAngles = CompactToggle(s.SnapLineAngles);
        Card(penTab, 2, "Shape & line snapping",
            "shape snap line arrow circle ellipse triangle rectangle star heart polygon curve hold angle lock",
            SettingRow("Hold-to-snap when using Pen", "Pause pen at the end of a line or shape to snap", snapOn),
            SettingRow("Hold delay", "Time stationary before snapping", snapHoldHost),
            SettingRow("Lock straight angles", "Snap near horizontal, vertical & 45°", snapAngles));

        var barrel = CompactCombo(new[] { "Eraser", "Lasso select", "Right-click", "Nothing" }, (int)s.BarrelButton);
        var readInk = CompactToggle(s.ReadHandwriting);
        var inkLanguages = Handwriting.Languages();
        // Windows can be late with the list: the chosen language stays in it, or closing the settings would reset the choice.
        if (s.HandwritingLanguage is { } chosen && !inkLanguages.Contains(chosen)) inkLanguages.Add(chosen);
        var inkLanguage = CompactCombo(inkLanguages.Prepend("Same as Windows").ToArray(), s.HandwritingLanguage is { } il ? inkLanguages.IndexOf(il) + 1 : 0);
        int learned = OwnWriting.Letters.Count;
        var forgetLetters = new Button { Content = learned == 0 ? "None yet" : $"Forget {learned}", IsEnabled = learned > 0, CornerRadius = new CornerRadius(6), HorizontalAlignment = HorizontalAlignment.Right };
        forgetLetters.Click += (_, _) =>
        {
            if (_storage is null) return;
            OwnWriting.Forget();
            Run(_storage.Write(st => { OwnWriting.Save(st); }));
            ApplyHandwriting(readAgain: true);
            forgetLetters.Content = "None yet";
            forgetLetters.IsEnabled = false;
        };
        Card(penTab, 2, "Handwriting",
            "learn correct letters teach forget handwriting recognition ocr search ink to text convert language read words",
            SettingRow("Find handwriting in the search", "Nib reads your pages in the background, only on this computer", readInk),
            SettingRow("Handwriting language", "Add a language in Windows settings to see it here", inkLanguage),
            SettingRow("Letters learned from you", "Select some English handwriting, then choose Correct what Nib reads in its menu", forgetLetters));

        Card(penTab, 2, "Pen hardware",
            "barrel button side button eraser lasso right click",
            SettingRow("Barrel button action", "Action while holding stylus side button", barrel));

        // ===== 3. Pointer =====
        var p = s.Pointer.Sanitized();
        var pointerTab = Tab();
        var preview = new Canvas { Width = 150, Height = 90 };
        var previewBox = new Border
        {
            Width = 150, Height = 90, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            BorderBrush = cardBorder, HorizontalAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(Colors2D.From(_darkPages ? (s.OledBlackPages ? 0xFF08080Au : 0xFF18191Du) : 0xFFFAFAF7u)), Child = preview,
        };
        var style = CompactCombo(new[] { "Nib outline", "Dot", "Crosshair", "Ring", "None" }, (int)p.Style);
        var sysCursor = CompactCombo(new[] { "Automatic (hidden on hover)", "Cross", "Arrow", "Hidden" }, (int)p.SystemCursor);
        var sizeMode = CompactCombo(new[] { "Follow pen width", "Fixed size" }, (int)p.SizeMode);
        var (fixedSizeHost, fixedSize) = CompactSlider(4, 80, 1, p.FixedSize, " px");
        fixedSize.IsEnabled = p.SizeMode == PointerSizeMode.Fixed;
        var colorMode = CompactCombo(new[] { "Same as pen", "Custom color" }, (int)p.ColorMode);
        uint custom = p.CustomColor;
        var hexBox = new TextBox { Text = Hex(custom), Width = 110, HorizontalAlignment = HorizontalAlignment.Right };
        var swatchRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 2) };
        var (opacityHost, opacity) = CompactSlider(10, 100, 5, p.Opacity * 100, "%");
        var (lineWidthHost, lineWidth) = CompactSlider(0.5, 4, 0.5, p.LineWidth, " px");
        var centerDot = CompactToggle(p.CenterDot);
        var showWhileDrawing = CompactToggle(p.ShowWhileDrawing);

        PointerSettings ReadPointer() => new PointerSettings
        {
            Style = (PointerStyle)Math.Max(0, style.SelectedIndex),
            SystemCursor = (SystemCursorMode)Math.Max(0, sysCursor.SelectedIndex),
            SizeMode = (PointerSizeMode)Math.Max(0, sizeMode.SelectedIndex),
            FixedSize = (float)fixedSize.Value,
            ColorMode = (PointerColorMode)Math.Max(0, colorMode.SelectedIndex),
            CustomColor = custom,
            Opacity = (float)(opacity.Value / 100.0),
            LineWidth = (float)lineWidth.Value,
            CenterDot = centerDot.IsOn,
            ShowWhileDrawing = showWhileDrawing.IsOn,
        }.Sanitized();

        void DrawPreview()
        {
            var cur = ReadPointer();
            preview.Children.Clear();
            fixedSize.IsEnabled = cur.SizeMode == PointerSizeMode.Fixed;
            uint penSampleArgb = _darkPages
                ? Nib.Core.Rendering.ColorUtil.ToDarkMode(s.ActivePenPreset.Color, s.OledBlackPages)
                : s.ActivePenPreset.Color;
            uint argb = cur.ColorMode == PointerColorMode.Custom ? cur.CustomColor : penSampleArgb;
            var color = Colors2D.From(argb);
            color.A = (byte)(color.A * cur.Opacity);
            float lum = (0.299f * color.R + 0.587f * color.G + 0.114f * color.B) / 255f;
            var haloColor = lum > 0.55f
                ? Windows.UI.Color.FromArgb((byte)Math.Clamp(145f * cur.Opacity, 0f, 255f), 0x18, 0x18, 0x18)
                : Windows.UI.Color.FromArgb((byte)Math.Clamp(175f * cur.Opacity, 0f, 255f), 0xFF, 0xFF, 0xFF);
            var brush = new SolidColorBrush(color);
            var haloBrush = new SolidColorBrush(haloColor);
            double cx = 75, cy = 45;
            double r = cur.SizeMode == PointerSizeMode.Fixed ? cur.FixedSize / 2.0 : 2.5;
            preview.Children.Add(new Rectangle { Width = 70, Height = 5, RadiusX = 2.5, RadiusY = 2.5, Fill = new SolidColorBrush(Colors2D.From(penSampleArgb)) });
            Canvas.SetLeft(preview.Children[0], 4); Canvas.SetTop(preview.Children[0], cy - 2.5);
            void Add(UIElement e, double x, double y) { preview.Children.Add(e); Canvas.SetLeft(e, x); Canvas.SetTop(e, y); }
            double haloW = cur.LineWidth + 1.5;
            switch (cur.Style)
            {
                case PointerStyle.Dot:
                {
                    double dr = Math.Max(r, 2.25);
                    Add(new Ellipse { Width = dr * 2 + 1, Height = dr * 2 + 1, Stroke = haloBrush, StrokeThickness = 1.25 }, cx - dr - 0.5, cy - dr - 0.5);
                    Add(new Ellipse { Width = dr * 2, Height = dr * 2, Fill = brush }, cx - dr, cy - dr);
                    break;
                }
                case PointerStyle.Ring:
                {
                    double rr = Math.Max(r, 2.25);
                    Add(new Ellipse { Width = rr * 2, Height = rr * 2, Stroke = haloBrush, StrokeThickness = haloW }, cx - rr, cy - rr);
                    Add(new Ellipse { Width = rr * 2, Height = rr * 2, Stroke = brush, StrokeThickness = cur.LineWidth }, cx - rr, cy - rr);
                    break;
                }
                case PointerStyle.Crosshair:
                {
                    double arm = Math.Max(r, 5) + 3.5, gap = cur.CenterDot ? 3 : 2;
                    Add(new Rectangle { Width = arm - gap, Height = haloW, Fill = haloBrush }, cx - arm, cy - haloW / 2);
                    Add(new Rectangle { Width = arm - gap, Height = haloW, Fill = haloBrush }, cx + gap, cy - haloW / 2);
                    Add(new Rectangle { Width = haloW, Height = arm - gap, Fill = haloBrush }, cx - haloW / 2, cy - arm);
                    Add(new Rectangle { Width = haloW, Height = arm - gap, Fill = haloBrush }, cx - haloW / 2, cy + gap);
                    Add(new Rectangle { Width = arm - gap, Height = cur.LineWidth, Fill = brush }, cx - arm, cy - cur.LineWidth / 2);
                    Add(new Rectangle { Width = arm - gap, Height = cur.LineWidth, Fill = brush }, cx + gap, cy - cur.LineWidth / 2);
                    Add(new Rectangle { Width = cur.LineWidth, Height = arm - gap, Fill = brush }, cx - cur.LineWidth / 2, cy - arm);
                    Add(new Rectangle { Width = cur.LineWidth, Height = arm - gap, Fill = brush }, cx - cur.LineWidth / 2, cy + gap);
                    break;
                }
                case PointerStyle.None:
                    Add(new TextBlock { Text = "no pointer", Opacity = 0.5, FontSize = 11 }, 80, 70);
                    break;
                default:
                {
                    double rx = Math.Max(r, 2.25);
                    double ry = cur.SizeMode == PointerSizeMode.Fixed ? rx : Math.Max(rx * 0.45, 1.0);
                    var rot = cur.SizeMode == PointerSizeMode.Fixed ? null : new RotateTransform { Angle = -35, CenterX = rx, CenterY = ry };
                    Add(new Ellipse { Width = rx * 2, Height = ry * 2, Stroke = haloBrush, StrokeThickness = haloW, RenderTransform = rot }, cx - rx, cy - ry);
                    Add(new Ellipse { Width = rx * 2, Height = ry * 2, Stroke = brush, StrokeThickness = cur.LineWidth, RenderTransform = rot }, cx - rx, cy - ry);
                    break;
                }
            }
            if (cur.CenterDot)
            {
                if (cur.Style == PointerStyle.Dot)
                {
                    var contrast = lum > 0.55f ? Windows.UI.Color.FromArgb(color.A, 0x18, 0x18, 0x18) : Windows.UI.Color.FromArgb(color.A, 0xFF, 0xFF, 0xFF);
                    Add(new Ellipse { Width = 2.7, Height = 2.7, Fill = new SolidColorBrush(contrast) }, cx - 1.35, cy - 1.35);
                }
                else
                {
                    Add(new Ellipse { Width = 4.2, Height = 4.2, Fill = haloBrush }, cx - 2.1, cy - 2.1);
                    Add(new Ellipse { Width = 2.7, Height = 2.7, Fill = brush }, cx - 1.35, cy - 1.35);
                }
            }
        }

        foreach (uint sw in Swatches)
        {
            uint c = sw;
            var b = new Button
            {
                Width = 26, Height = 26, Padding = new Thickness(0), Background = Brush(c),
                BorderBrush = Toolbar.Divider(), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(13),
            };
            AutomationProperties_SetName(b, Hex(c));
            b.Click += (_, _) => { custom = c; hexBox.Text = Hex(c); colorMode.SelectedIndex = 1; DrawPreview(); };
            swatchRow.Children.Add(b);
        }
        hexBox.TextChanged += (_, _) => { if (TryHex(hexBox.Text, out var v) && v != custom) { custom = v; colorMode.SelectedIndex = 1; DrawPreview(); } };
        foreach (var cb in new[] { style, sizeMode, colorMode }) cb.SelectionChanged += (_, _) => DrawPreview();
        foreach (var sl in new[] { fixedSize, opacity, lineWidth }) sl.ValueChanged += (_, _) => DrawPreview();
        centerDot.Toggled += (_, _) => DrawPreview();
        DrawPreview();

        Card(pointerTab, 3, "Hover pointer & cursor",
            "pointer cursor hover nib dot crosshair ring hidden windows cross preview",
            Hint("Preview (a 5 DIP pen, ink shown beside it)"),
            previewBox,
            SettingRow("Pointer style", "Shape drawn beneath hovering stylus", style),
            SettingRow("Windows system cursor", "Override OS pointer on canvas", sysCursor),
            SettingRow("Show while drawing", "Keep pointer visible after contact", showWhileDrawing));

        Card(pointerTab, 3, "Pointer size & styling",
            "pointer size fixed color hex opacity thickness center dot",
            SettingRow("Pointer sizing", "Match active nib or use a fixed size", sizeMode),
            SettingRow("Fixed size", "Diameter in screen pixels", fixedSizeHost),
            SettingRow("Pointer color", "Follow pen or custom hex color", colorMode),
            swatchRow,
            SettingRow("Custom color hex", "RGB hex (#RRGGBB)", hexBox),
            SettingRow("Opacity", "Translucent cursor outline", opacityHost),
            SettingRow("Stroke thickness", "Outline line width", lineWidthHost),
            SettingRow("Center contact dot", "Exact point indicator", centerDot));

        // ----- Touch, after the pen -----
        var touchDraws = CompactToggle(s.TouchDraws);
        var (palmMsHost, palmMs) = CompactSlider(0, 1500, 50, s.PalmRejectionMs, " ms");
        var (palmSizeHost, palmSize) = CompactSlider(20, 80, 1, s.PalmSizeDips, " px");
        var twoTap = CompactToggle(s.TwoFingerTapUndo);
        var threeTap = CompactToggle(s.ThreeFingerTapRedo);

        Card(penTab, 2, "Finger input", "touch finger draw scroll pan",
            SettingRow("Draw with finger", "When on, two fingers scroll the canvas", touchDraws));
        Card(penTab, 2, "Palm rejection", "palm rejection touch grace delay size hand",
            SettingRow("Palm rejection delay", "Grace period after pen leaves range", palmMsHost),
            SettingRow("Palm width threshold", "Ignore contacts larger than this", palmSizeHost));
        Card(penTab, 2, "Touch gestures", "gestures two finger undo three finger redo tap",
            SettingRow("Two-finger tap", "Undo last action", twoTap),
            SettingRow("Three-finger tap", "Redo last undone action. Needs \"Three- and four-finger touch gestures\" turned off in Windows Settings, under Touch", threeTap));

        // ===== 1. Look & layout =====
        var lookTab = Tab();
        var dock = CompactCombo(new[] { "Top", "Bottom", "Left", "Right" }, (int)s.ToolbarDock);
        int[] sizes = { 0, 32, 40, 48, 56 };
        var btnSize = CompactCombo(new[] { "Auto (larger in tablet mode)", "Small (32 px)", "Medium (40 px)", "Large (48 px)", "Extra large (56 px)" },
            Math.Max(0, Array.IndexOf(sizes, s.ToolbarButtonSize)));
        var sidebarRight = CompactToggle(s.SidebarOnRight);
        var navPinned = CompactToggle(s.NavigatorPinned);
        var showTabs = CompactToggle(s.ShowSectionTabs);
        var showMinimap = CompactToggle(s.ShowMinimap);

        Card(lookTab, 1, "Layout & navigator",
            "workspace toolbar dock position button size left handed sidebar navigator pin overlay tabs minimap",
            SettingRow("Toolbar position", "Dock edge (Left/Right avoids your writing hand)", dock),
            SettingRow("Toolbar button size", "Touch/pen hit target sizing", btnSize),
            SettingRow("Left-handed layout", "Open navigator drawer on the right side", sidebarRight),
            SettingRow("Pin navigator beside canvas", "Inline split layout on wide displays", navPinned),
            SettingRow("Show section tabs bar", "Display horizontal section strip above page", showTabs),
            SettingRow("Show page minimap", "Corner navigation overview when zoomed or multi-sheet", showMinimap));

        var rows = new List<(string Id, bool On)>();
        void ResetRows(IEnumerable<string> visible)
        {
            rows.Clear();
            var vis = ToolbarLayout.Normalize(visible);
            foreach (var id in vis) rows.Add((id, true));
            foreach (var id in ToolbarLayout.AllIds) if (!vis.Contains(id)) rows.Add((id, false));
        }
        ResetRows(s.ToolbarItems);
        // The toolbar shows every change at once; Cancel puts it back.
        var toolbarBefore = (Items: s.ToolbarItems, Size: s.ToolbarButtonSize, Dock: s.ToolbarDock);
        void ShowToolbar()
        {
            s.ToolbarItems = ToolbarLayout.Normalize(rows.Where(r => r.On).Select(r => r.Id));
            s.ToolbarButtonSize = sizes[Math.Clamp(btnSize.SelectedIndex, 0, sizes.Length - 1)];
            _lastEffectiveDock = (DockSide)Math.Max(0, dock.SelectedIndex);
            ApplyDock(_lastEffectiveDock);
        }
        dock.SelectionChanged += (_, _) => ShowToolbar();
        btnSize.SelectionChanged += (_, _) => ShowToolbar();
        var rowHost = new StackPanel { Spacing = 2 };
        void RenderRows()
        {
            rowHost.Children.Clear();
            for (int i = 0; i < rows.Count; i++)
            {
                int idx = i;
                var (id, on) = rows[i];
                bool divider = id == ToolbarLayout.Separator;
                var g = new Grid { ColumnSpacing = 4 };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });

                if (divider)
                {
                    g.Children.Add(new FontIcon { Glyph = "\uE76F", FontSize = 14, Opacity = 0.6 });
                    var t = new TextBlock { Text = "── divider ──", Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center };
                    Grid.SetColumn(t, 1); g.Children.Add(t);
                }
                else
                {
                    var info = Toolbar.Catalog.TryGetValue(id, out var ii) ? ii : null;
                    var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Opacity = on ? 1 : 0.55 };
                    label.Children.Add(new FontIcon { Glyph = info?.Glyph ?? "\uE10C", FontSize = 14 });
                    label.Children.Add(new TextBlock { Text = info?.Label ?? id });
                    var cb = new CheckBox { IsChecked = on, MinWidth = 0, IsEnabled = id != "more" };
                    void Tick(bool show) { rows[idx] = (id, show); label.Opacity = show ? 1 : 0.55; ShowToolbar(); }
                    cb.Checked += (_, _) => Tick(true);
                    cb.Unchecked += (_, _) => Tick(false);
                    g.Children.Add(cb);
                    Grid.SetColumn(label, 1); g.Children.Add(label);
                }

                Button Mini(string glyph, string name, int col, Action act, bool enabled = true)
                {
                    var b = new Button { Content = new FontIcon { Glyph = glyph, FontSize = 11 }, Width = 30, Height = 28, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), IsEnabled = enabled };
                    AutomationProperties_SetName(b, name);
                    b.Click += (_, _) => act();
                    Grid.SetColumn(b, col); g.Children.Add(b);
                    return b;
                }
                Mini("\uE70E", "Move up", 2, () => { (rows[idx], rows[idx - 1]) = (rows[idx - 1], rows[idx]); RenderRows(); ShowToolbar(); }, idx > 0);
                Mini("\uE70D", "Move down", 3, () => { (rows[idx], rows[idx + 1]) = (rows[idx + 1], rows[idx]); RenderRows(); ShowToolbar(); }, idx < rows.Count - 1);
                if (divider) Mini("\uE711", "Remove divider", 4, () => { rows.RemoveAt(idx); RenderRows(); ShowToolbar(); });
                rowHost.Children.Add(g);
            }
        }
        RenderRows();
        var rowButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var addDivider = new Button { Content = "Add divider", CornerRadius = new CornerRadius(6) };
        addDivider.Click += (_, _) =>
        {
            int firstHidden = rows.FindIndex(r => !r.On && r.Id != ToolbarLayout.Separator);
            rows.Insert(firstHidden < 0 ? rows.Count : firstHidden, (ToolbarLayout.Separator, true));
            RenderRows();
            ShowToolbar();
        };
        var resetToolbar = new Button { Content = "Reset to default", CornerRadius = new CornerRadius(6) };
        resetToolbar.Click += (_, _) => { ResetRows(ToolbarLayout.Default); RenderRows(); ShowToolbar(); };
        rowButtons.Children.Add(addDivider);
        rowButtons.Children.Add(resetToolbar);

        Card(lookTab, 1, "Toolbar buttons",
            "customize toolbar buttons reorder divider pen highlighter eraser lasso text shapes undo redo zoom focus",
            Hint("Tick what you want, then move it up or down. Navigator, Search, Zoom, View and Settings stay in the top bar."),
            rowHost, rowButtons);

        // ----- Theme, above the layout -----
        var theme = CompactCombo(new[] { "Use system setting", "Light", "Dark" }, (int)s.Theme);
        // Accent color for every style: Windows accent (default) or a custom color picked with the same picker the pens use.
        uint auroraCustom = s.AccentColor ?? DesignTokens.AccentArgb(false);
        var auroraMode = CompactCombo(new[] { "Windows accent color", "Wallpaper colors", "Custom color" }, (int)s.AccentSource);
        var auroraDot = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
            BorderBrush = DesignTokens.SwatchRing(Root.ActualTheme == ElementTheme.Dark), Background = Brush(auroraCustom) };
        var auroraPick = new Button { Padding = new Thickness(6), Content = auroraDot, VerticalAlignment = VerticalAlignment.Center };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(auroraPick, "Choose accent color");
        ToolTipService.SetToolTip(auroraPick, "Choose accent color");
        var auroraFlyout = new Flyout
        {
            Content = AdvancedColorPicker.Create(auroraCustom, c =>
            {
                auroraCustom = c | 0xFF000000u;
                auroraDot.Background = Brush(auroraCustom);
            }, pickFromPage: null, out _, expanded: true),
        };
        auroraPick.Flyout = auroraFlyout;
        var auroraControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        auroraControls.Children.Add(auroraPick);
        auroraControls.Children.Add(auroraMode);
        var auroraRow = SettingRow("Accent color", "Follow Windows' accent, your wallpaper, or pick your own (every visual style)", auroraControls);
        void SyncAuroraPick() => auroraPick.Visibility = auroraMode.SelectedIndex == (int)AccentSource.Custom ? Visibility.Visible : Visibility.Collapsed;
        auroraMode.SelectionChanged += (_, _) => SyncAuroraPick();
        SyncAuroraPick();
        var invert = CompactToggle(s.InvertPagesInDarkTheme);
        var oled = CompactToggle(s.OledBlackPages);
        // Dependent options read as unavailable instead of silently doing nothing: dark pages only exist in a dark theme
        // (forced Light disables both), and pure black is a variant of dark pages. Values are kept, only greyed out.
        void SyncPageToggles()
        {
            bool lightLocked = theme.SelectedIndex == (int)ThemeMode.Light;
            invert.IsEnabled = !lightLocked;
            oled.IsEnabled = !lightLocked && invert.IsOn;
        }
        theme.SelectionChanged += (_, _) => SyncPageToggles();
        invert.Toggled += (_, _) => SyncPageToggles();
        SyncPageToggles();

        Card(lookTab, 1, "Theme",
            "appearance theme light dark accent color oled pure black invert paper",
            SettingRow("App theme", "Follow Windows or lock Light / Dark", theme),
            auroraRow,
            SettingRow("Dark pages in dark theme", "Invert paper & ink colors on screen (exports keep real colors)", invert),
            SettingRow("Pure black dark pages", "Switch off black pixels on OLED panels", oled));
        lookTab.Children.Move((uint)(lookTab.Children.Count - 1), 0); // the theme comes first

        // Every performance option goes through here: the mode shows what the options amount to, and options that can't have an
        // effect are greyed out with the reason instead of silently doing nothing.
        PerformanceOptions ReadPerformance() => new((PerformanceProfile)Math.Max(0, perfProfile.SelectedIndex), SelectedPacing(), perfMode.IsOn, autoPrediction.SelectedIndex == 0, animEnabled.IsOn, verticalSync.IsOn, AntiAliasingRules.All[antiAliasing.SelectedIndex]);
        bool settingMode = false, customOpen = false; // customOpen: Custom was clicked, though nothing differs from a preset yet
        var customOptions = s.CustomPerformance;
        void SyncPerformance()
        {
            if (settingMode) return;
            var options = ReadPerformance();
            var matching = PerformancePresets.Of(options);
            if (matching == PerformancePreset.Custom) customOptions = options;
            var mode = customOpen ? PerformancePreset.Custom : matching;
            foreach (var (preset, tile) in presetTiles)
            {
                tile.BorderBrush = preset == mode ? DesignTokens.AccentBrush(dark) : DesignTokens.CardBorder(dark);
                tile.Background = preset == mode ? DesignTokens.AccentSubtleFill(dark) : DesignTokens.InputWell(dark);
                AutomationProperties_SetName(tile, PerformancePresets.Name(preset) + " preset" + (preset == mode ? ", selected" : ""));
            }
            perfSummary.Text = PerformancePresets.Describe(mode);
            var (smooth, visuals, power) = options.Estimate();
            smoothMeter(smooth);
            visualMeter(visuals);
            powerMeter(power);

            var preview = new AppSettings { PerformanceProfile = options.Profile, LowLatencyMode = options.FrameRate, AutoPrediction = options.AutoPrediction, PredictionMs = (float)prediction.Value };
            deviceInfoText.Text = string.Join("\n", DeviceTuner.Describe(_device, preview));

            verticalSync.IsEnabled = options.VerticalSyncApplies;
            syncNote.Text = !options.VerticalSyncApplies ? "Only for frame rates above the display's. At this one, pictures are always whole."
                : $"With V-Sync on, Nib mostly stays at the display's {_device.RefreshHz:0} FPS.";
            syncNote.Visibility = options.VerticalSyncApplies && !options.VerticalSync ? Visibility.Collapsed : Visibility.Visible;
            perfMode.IsEnabled = options.BoostApplies;
            boostNote.Visibility = options.BoostApplies ? Visibility.Collapsed : Visibility.Visible;
            prediction.IsEnabled = !options.AutoPrediction;

            var picked = (VisualStyle)Math.Max(0, visualStyle.SelectedIndex);
            bool aurora = VisualStyleRules.Resolve(picked, options.Profile) == VisualStyle.Glass;
            bool solid = DeviceTuner.ComputeTuning(_device, preview).ForceSolidBackdrop;
            backdrop.IsEnabled = !aurora && !solid;
            materialNote.Text = aurora ? "Aurora brings its own backdrop." : "Solid color for now: the profile or frame rate above saves power, or Windows battery saver is on.";
            materialNote.Visibility = backdrop.IsEnabled ? Visibility.Collapsed : Visibility.Visible;

            animEnabled.IsEnabled = options.AnimationsApply;
            animNote.Visibility = options.AnimationsApply ? Visibility.Collapsed : Visibility.Visible;
            animPanes.IsEnabled = animOverlays.IsEnabled = animCanvas.IsEnabled = animMicro.IsEnabled = animSpeed.IsEnabled = options.AnimationsApply && options.Animations;

            styleNote.Text = picked == VisualStyle.Glass && !aurora
                ? "The Ultra Fast profile always shows Fluent: Aurora needs translucency and blur."
                : aurora
                    ? (picked == VisualStyle.Auto ? "Showing Aurora because the quality profile is Immersive. " : "")
                      + "Aurora uses your accent color; pages and ink keep their own colors. Pointer light and hover lift follow the animations below and Windows' animation setting."
                    : picked == VisualStyle.Auto
                        ? "Showing Fluent. Auto shows Aurora only with the Immersive quality profile; pick Aurora here to use it with any other profile but Ultra Fast."
                        : "Showing Fluent.";
        }
        void SetPerformance(PerformanceOptions o)
        {
            settingMode = true;
            perfProfile.SelectedIndex = (int)o.Profile;
            lowLatency.SelectedIndex = Array.IndexOf(pacingModes, o.FrameRate);
            verticalSync.IsOn = o.VerticalSync;
            antiAliasing.SelectedIndex = Array.IndexOf(AntiAliasingRules.All, o.AntiAliasing);
            perfMode.IsOn = o.BoostWhileWriting;
            autoPrediction.SelectedIndex = o.AutoPrediction ? 0 : 1;
            animEnabled.IsOn = o.Animations;
            settingMode = false;
        }
        foreach (var (preset, tile) in presetTiles)
            tile.Click += (_, _) =>
            {
                customOpen = preset == PerformancePreset.Custom;
                if (!customOpen) SetPerformance(PerformancePresets.Options(preset));
                else if (customOptions is { } mine) SetPerformance(mine);
                SyncPerformance();
            };
        foreach (var option in new[] { perfProfile, lowLatency, verticalSync, antiAliasing, perfMode, autoPrediction, animEnabled, visualStyle }) option.Changed += SyncPerformance;
        prediction.ValueChanged += (_, _) => SyncPerformance();
        SyncPerformance();

        // ===== 4. Saving & Export =====
        var savingTab = Tab();
        ContentDialog? settingsDialog = null;
        bool restartRequested = false;
        Action? pendingAction = null;

        var folderText = new TextBlock { Text = AppPaths.DataFolder, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var confirmBox = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed, Padding = new Thickness(12), CornerRadius = new CornerRadius(8), Background = badgeBg };
        var confirmText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var confirmButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var confirmYes = new Button { Content = "Restart and apply", CornerRadius = new CornerRadius(6) };
        var confirmAlt = new Button { Content = "", Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(6) };
        var confirmNo = new Button { Content = "Cancel", CornerRadius = new CornerRadius(6) };
        confirmButtons.Children.Add(confirmYes); confirmButtons.Children.Add(confirmAlt); confirmButtons.Children.Add(confirmNo);
        confirmBox.Children.Add(confirmText); confirmBox.Children.Add(confirmButtons);
        Action? altAction = null;
        void AskRestart(string text, Action apply, string? altLabel = null, Action? alt = null)
        {
            confirmText.Text = text;
            pendingAction = apply; altAction = alt;
            confirmAlt.Content = altLabel ?? ""; confirmAlt.Visibility = altLabel is null ? Visibility.Collapsed : Visibility.Visible;
            UiAnimator.ShowOverlay(confirmBox, slideY: -4f);
        }
        void Restart() { restartRequested = true; settingsDialog?.Hide(); }
        confirmYes.Click += (_, _) => { pendingAction?.Invoke(); Restart(); };
        confirmAlt.Click += (_, _) => { altAction?.Invoke(); Restart(); };
        confirmNo.Click += (_, _) => { UiAnimator.HideOverlay(confirmBox, slideY: -4f); pendingAction = null; };

        var folderButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var changeFolder = new Button { Content = "Change folder…", CornerRadius = new CornerRadius(6) };
        var openFolder = new Button { Content = "Open folder", CornerRadius = new CornerRadius(6) };
        var defaultFolderBtn = new Button { Content = "Use default", CornerRadius = new CornerRadius(6), IsEnabled = DataLocation.Configured() is not null };
        folderButtons.Children.Add(changeFolder); folderButtons.Children.Add(openFolder); folderButtons.Children.Add(defaultFolderBtn);

        openFolder.Click += (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{AppPaths.DataFolder}\"") { UseShellExecute = true });
        changeFolder.Click += (_, _) => Run(async () =>
        {
            var to = await ExportService.PickFolder(_windows.Hwnd);
            if (to is null) return;
            string from = AppPaths.DataFolder;
            if (string.Equals(System.IO.Path.GetFullPath(to).TrimEnd('\\'), System.IO.Path.GetFullPath(from).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            { confirmBox.Visibility = Visibility.Collapsed; ShowToast("That is already the notebook folder"); return; }
            if (IsNetworkFolder(to))
            {
                confirmBox.Visibility = Visibility.Collapsed;
                ShowToast("Notebooks need a folder on this PC: the database can be damaged on a network drive. A OneDrive folder works.", 6000);
                return;
            }
            if (!IsWritableFolder(to)) { confirmBox.Visibility = Visibility.Collapsed; ShowToast("Nib cannot write to that folder"); return; }
            string synced = IsCloudSyncedFolder(to)
                ? " OneDrive syncs the whole database file, so never have these notebooks open on two PCs at the same time."
                : "";
            if (DataLocation.HasNotebooks(to))
                AskRestart($"{to} already contains Nib notebooks. Switch to them? (Your current notebooks stay untouched in {from}.){synced}",
                    () => DataLocation.ScheduleMove(from, to, copyData: false));
            else
                AskRestart($"Copy your notebooks and settings to {to} and use that folder from now on? Your current copy stays in {from} until you delete it.{synced}",
                    () => DataLocation.ScheduleMove(from, to, copyData: true),
                    "Start empty there", () => DataLocation.ScheduleMove(from, to, copyData: false));
        });
        defaultFolderBtn.Click += (_, _) =>
        {
            string from = AppPaths.DataFolder, to = DataLocation.DefaultFolder;
            AskRestart(DataLocation.HasNotebooks(to)
                    ? $"Switch back to the notebooks in the default folder ({to})?"
                    : $"Copy your notebooks back to the default folder ({to}) and use it from now on?",
                () => DataLocation.ScheduleMove(from, to, copyData: !DataLocation.HasNotebooks(to)));
        };

        Card(savingTab, 4, "Notebook storage folder",
            "storage folder location data path onedrive dropbox sync database",
            folderText,
            Hint("Notebooks and settings live together in this folder. Point it at OneDrive or Dropbox to sync between PCs (open Nib on one PC at a time)."),
            folderButtons, confirmBox);

        var backupButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var backUp = new Button { Content = "Back up all notebooks…", CornerRadius = new CornerRadius(6) };
        var restore = new Button { Content = "Restore from backup…", CornerRadius = new CornerRadius(6) };
        backupButtons.Children.Add(backUp); backupButtons.Children.Add(restore);
        backUp.Click += async (_, _) =>
        {
            if (_export is null || _engine is null) return;
            try
            {
                await StorePagesAsync();
                var path = await _export.BackUpAll(_engine);
                if (path is not null) ShowToast("Backup saved: " + System.IO.Path.GetFileName(path));
            }
            catch (Exception e) { Services.CrashLog.Write(e); ShowToast("Could not back up: " + e.Message); }
        };
        restore.Click += (_, _) => Run(async () =>
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".nibpkg");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _windows.Hwnd);
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            string package = file.Path, data = AppPaths.DataFolder;
            AskRestart($"Replace your notebooks with the backup \"{file.Name}\"? A copy of your current notebooks is kept next to them.",
                () => DataLocation.ScheduleRestore(package, data));
        });

        Card(savingTab, 4, "Backup & restore",
            "backup restore nibpkg archive copy",
            Hint("A backup is a single .nibpkg file holding every notebook. Restoring keeps a copy of your current notebooks."),
            backupButtons);

        var autoBackup = CompactToggle(s.AutoBackup);
        int[] keeps = { 3, 7, 14, 30 };
        var autoKeep = CompactCombo(new[] { "Last 3", "Last 7", "Last 14", "Last 30" }, Math.Max(0, Array.IndexOf(keeps, s.AutoBackupKeep)));
        string? autoFolder = s.AutoBackupFolder;
        var autoList = new ComboBox { MinWidth = 190, MaxWidth = 270, VerticalAlignment = VerticalAlignment.Center };
        autoList.PlaceholderText = "None yet";
        AutomationProperties_SetName(autoList, "Automatic backups");
        var autoRestore = new Button { Content = "Restore…", CornerRadius = new CornerRadius(6), IsEnabled = false };
        var autoFolderText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.72, FontSize = 11.5, Margin = new Thickness(0, 6, 0, 0) };
        var autoBackups = new List<(string Path, DateTime Time)>();
        void ShowAutoBackups()
        {
            string folder = AutoBackup.Folder(new AppSettings { AutoBackupFolder = autoFolder });
            try { autoBackups = Nib.Storage.AutoBackupPlan.List(folder); }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { autoBackups = new(); }
            long bytes = 0;
            foreach (string f in autoBackups.Select(b => b.Path).Distinct())
                try { bytes += new System.IO.FileInfo(f).Length; } catch (System.IO.IOException) { }
            autoFolderText.Text = "Backup folder: " + folder + (bytes == 0 ? "" : $"\n{autoBackups.Count} {(autoBackups.Count == 1 ? "day" : "days")}, {Math.Max(0.1, bytes / 1048576.0):0.0} MB together");
            autoList.Items.Clear();
            foreach (var b in autoBackups) autoList.Items.Add(b.Time.ToString("ddd d MMM yyyy, HH:mm"));
            if (autoBackups.Count > 0) autoList.SelectedIndex = 0;
            autoList.IsEnabled = autoRestore.IsEnabled = autoBackups.Count > 0;
        }
        ShowAutoBackups();
        autoRestore.Click += (_, _) =>
        {
            int i = autoList.SelectedIndex;
            if (i < 0 || i >= autoBackups.Count) return;
            string package = autoBackups[i].Path, data = AppPaths.DataFolder;
            var day = autoBackups[i].Time;
            AskRestart($"Replace your notebooks with the backup from {autoBackups[i].Time:d MMMM yyyy, HH:mm}? A copy of your current notebooks is kept next to them.",
                () => DataLocation.ScheduleRestore(package, data, day));
            confirmBox.StartBringIntoView();
        };
        var autoRestoreRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        autoRestoreRow.Children.Add(autoList); autoRestoreRow.Children.Add(autoRestore);
        var autoFolderButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        var chooseAuto = new Button { Content = "Choose backup folder…", CornerRadius = new CornerRadius(6) };
        var clearAuto = new Button { Content = "Use default", CornerRadius = new CornerRadius(6) };
        autoFolderButtons.Children.Add(chooseAuto); autoFolderButtons.Children.Add(clearAuto);
        chooseAuto.Click += (_, _) => Run(async () => { var f = await ExportService.PickFolder(_windows.Hwnd); if (f is not null) { autoFolder = f; ShowAutoBackups(); } });
        clearAuto.Click += (_, _) => { autoFolder = null; ShowAutoBackups(); };

        Card(savingTab, 4, "Automatic backups",
            "automatic backup daily every day schedule keep history restore folder",
            SettingRow("Back up every day", "Once a day while you use Nib. Only pages that changed take up more space", autoBackup),
            SettingRow("Keep", "Older automatic backups are deleted", autoKeep),
            SettingRow("Go back to a backup", "Nib restarts with the notebooks as they were", autoRestoreRow),
            autoFolderText, autoFolderButtons);

        int[] binDays = { 0, 30, 60, 180 };
        var binKeep = CompactCombo(new[] { "Never", "After 30 days", "After 60 days", "After 180 days" }, Math.Max(0, Array.IndexOf(binDays, s.RecycleBinDays)));
        Card(savingTab, 4, "Recycle bin",
            "recycle bin trash deleted restore purge empty",
            SettingRow("Delete for good", "How long deleted pages, sections and notebooks can be restored", binKeep));

        var exportFormat = CompactCombo(new[] { "PDF document (vector)", "PNG image", "SVG drawing (vector)" }, (int)s.ExportFormat);
        int[] dpis = { 96, 150, 200, 300, 600 };
        var pngDpi = CompactCombo(new[] { "96 dpi (screen)", "150 dpi", "200 dpi", "300 dpi (print)", "600 dpi (very large)" }, Math.Max(0, Array.IndexOf(dpis, s.PngDpi)));
        var exportBg = CompactToggle(s.ExportBackground);
        var askWhere = CompactToggle(s.AskExportLocation);
        string? exportFolder = s.ExportFolder;
        var exportFolderText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.72, FontSize = 11.5 };
        void ShowExportFolder() => exportFolderText.Text = "Export folder: " + (exportFolder ?? "Documents");
        ShowExportFolder();
        var exportFolderButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        var chooseExport = new Button { Content = "Choose export folder…", CornerRadius = new CornerRadius(6) };
        var clearExport = new Button { Content = "Use Documents", CornerRadius = new CornerRadius(6) };
        exportFolderButtons.Children.Add(chooseExport); exportFolderButtons.Children.Add(clearExport);
        chooseExport.Click += (_, _) => Run(async () => { var f = await ExportService.PickFolder(_windows.Hwnd); if (f is not null) { exportFolder = f; ShowExportFolder(); } });
        clearExport.Click += (_, _) => { exportFolder = null; ShowExportFolder(); };

        Card(savingTab, 4, "Exporting pages",
            "export pdf png svg dpi resolution background paper documents folder",
            SettingRow("Default export format", "Format used by Export page / section / notebook", exportFormat),
            SettingRow("PNG resolution", "Pixel density for raster exports", pngDpi),
            SettingRow("Include paper pattern", "Include lines, dots or grids in exports", exportBg),
            SettingRow("Ask where to save", "Choose folder and filename on each export", askWhere),
            exportFolderText, exportFolderButtons);

        // ===== 5. Shortcuts =====
        var shortcutTab = Tab();
        shortcutTab.Children.Add(Hint("Click a box and press the new shortcut. Use Reset to restore the default. The number keys 1 to 9 also pick tools, Backspace deletes what is selected, the arrow keys move it (with Shift in bigger steps), and Enter opens a selected note."));
        var gestureBoxes = new List<(string Action, string Default, TextBox Box)>();
        foreach (var (action, def) in KeyMap.Defaults)
        {
            var current = s.KeyMap.TryGetValue(action, out var ov) && !string.IsNullOrWhiteSpace(ov) ? ov : def;
            var labelText = ActionLabel(action);
            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock { Text = labelText, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            var box = new TextBox { Text = current, IsReadOnly = true, Width = 150, PlaceholderText = def, CornerRadius = new CornerRadius(6) };
            string a = action, d = def;
            box.PreviewKeyDown += (_, e) =>
            {
                string? gesture = GestureFromKey(e.Key);
                if (gesture is null || gesture is "Tab" or "Shift+Tab") return; // Tab still moves on to the next box
                e.Handled = true;
                if (e.Key == VirtualKey.Escape) return;
                box.Text = gesture;
            };
            Grid.SetColumn(box, 1); g.Children.Add(box);
            var reset = new Button { Content = new FontIcon { Glyph = "\uE777", FontSize = 11 }, Width = 30, Height = 28, Padding = new Thickness(0), CornerRadius = new CornerRadius(6) };
            AutomationProperties_SetName(reset, "Reset " + labelText);
            reset.Click += (_, _) => box.Text = d;
            Grid.SetColumn(reset, 2); g.Children.Add(reset);
            gestureBoxes.Add((a, d, box));

            var rowCard = new Border
            {
                Background = cardBg, BorderBrush = cardBorder, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 6, 8, 6), Child = g,
            };
            shortcutTab.Children.Add(rowCard);
            searchIndex.Add(new SearchableCard
            {
                TabIndex = 7,
                Section = SettingsTabs[5],
                Title = labelText,
                SearchText = $"shortcuts keyboard hotkey keymap {labelText} {current} {def} {action}".ToLowerInvariant(),
                HomePanel = shortcutTab,
                Element = rowCard,
            });
        }
        var shortcutError = new TextBlock { Foreground = Brush(0xFFD13438), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };

        // ===== 6. About =====
        var aboutTab = Tab();
        Card(aboutTab, 6, "About Nib",
            "about version data folder",
            new TextBlock
            {
                Text = $"Nib {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)} · data: {AppPaths.DataFolder}",
                TextWrapping = TextWrapping.Wrap, Opacity = 0.78, IsTextSelectionEnabled = true,
            });

        // ===== Assemble navigation + live cross-section search =====
        var panels = new[] { perfTab, lookTab, penTab, pointerTab, savingTab, shortcutTab, aboutTab };
        // Capture exact original order in each tab so search can lift matching cards and cleanly restore them.
        var homeOrders = panels.ToDictionary(panel => panel, panel => panel.Children.ToList());

        var searchResultsPanel = Tab();
        var scroller = new ScrollViewer { MaxHeight = 500, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalAlignment = HorizontalAlignment.Stretch };
        var content = new ContentPresenter { HorizontalAlignment = HorizontalAlignment.Stretch, Content = scroller };

        var nav = new ListView { SelectionMode = ListViewSelectionMode.Single, Width = 188, VerticalAlignment = VerticalAlignment.Top };
        // The dialog already animates in; the default entrance transition would slide the nav list in a second time behind it.
        nav.ItemContainerTransitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection();
        AutomationProperties_SetName(nav, "Settings sections");
        for (int i = 0; i < panels.Length; i++)
        {
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Padding = new Thickness(0, 4, 0, 4) };
            label.Children.Add(new FontIcon { Glyph = SettingsGlyphs[i], FontSize = 14 });
            label.Children.Add(new TextBlock { Text = SettingsTabs[i], FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            var navItem = new ListViewItem
            {
                Content = label,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 1, 0, 1),
                MinHeight = 0,
            };
            AutomationProperties_SetName(navItem, SettingsTabs[i]);
            nav.Items.Add(navItem);
        }

        // Top search box with icon and clear button.
        var searchBox = new TextBox
        {
            PlaceholderText = "Search settings (e.g. tilt, performance, animation, eraser, mica, shortcuts…)",
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties_SetName(searchBox, "Search settings");
        var clearSearchBtn = new Button
        {
            Content = new FontIcon { Glyph = "\uE711", FontSize = 11 },
            Width = 32, Height = 32, Padding = new Thickness(0), CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
            Visibility = Visibility.Collapsed,
        };
        DesignTokens.ApplyGhostButtonResources(clearSearchBtn, dark);
        AutomationProperties_SetName(clearSearchBtn, "Clear search");
        clearSearchBtn.Click += (_, _) => { searchBox.Text = ""; searchBox.Focus(FocusState.Programmatic); };

        // Icon and clear button sit INSIDE the input well, like the navigator filter and the palette (the icon used to float
        // outside the box's left edge, the only search field in the app built that way).
        var searchBar = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        searchBox.Padding = new Thickness(32, 5, 36, 6);
        var searchIcon = new FontIcon
        {
            Glyph = "\uE721", FontSize = 13, Opacity = 0.65, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(11, 0, 0, 0),
        };
        clearSearchBtn.HorizontalAlignment = HorizontalAlignment.Right;
        clearSearchBtn.VerticalAlignment = VerticalAlignment.Center;
        clearSearchBtn.Width = 26; clearSearchBtn.Height = 26; clearSearchBtn.CornerRadius = new CornerRadius(5);
        clearSearchBtn.Margin = new Thickness(0, 0, 4, 0);
        searchBar.Children.Add(searchBox);
        searchBar.Children.Add(searchIcon);
        searchBar.Children.Add(clearSearchBtn);

        bool inSearch = false;
        void RestoreAllCards()
        {
            if (!inSearch) return;
            inSearch = false;
            // Detach lifted elements from search wrapper containers first so WinUI never sees a dual parent.
            for (int i = 0; i < searchResultsPanel.Children.Count; i++)
                if (searchResultsPanel.Children[i] is StackPanel wrapper) wrapper.Children.Clear();
            searchResultsPanel.Children.Clear();
            foreach (var (panel, original) in homeOrders)
            {
                panel.Children.Clear();
                foreach (var el in original) panel.Children.Add(el);
            }
        }

        void ShowTab(int i)
        {
            RestoreAllCards();
            i = Math.Clamp(i, 0, panels.Length - 1);
            if (nav.SelectedIndex != i) nav.SelectedIndex = i;
            scroller.Content = panels[i];
            scroller.ChangeView(0, 0, null, true);
        }

        void ApplySearch(string query)
        {
            var trimmed = query.Trim();
            if (trimmed.Length > 0)
            {
                if (clearSearchBtn.Visibility != Visibility.Visible || UiAnimator.IsHiding(clearSearchBtn))
                    UiAnimator.ShowOverlay(clearSearchBtn, slideY: 0f, slideX: 4f);
            }
            else if (clearSearchBtn.Visibility == Visibility.Visible && !UiAnimator.IsHiding(clearSearchBtn))
            {
                UiAnimator.HideOverlay(clearSearchBtn, slideY: 0f, slideX: 4f);
            }
            if (trimmed.Length == 0)
            {
                ShowTab(Math.Max(0, nav.SelectedIndex));
                return;
            }
            RestoreAllCards();
            var tokens = trimmed.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var matches = searchIndex.Where(entry => tokens.All(tok => entry.SearchText.Contains(tok, StringComparison.Ordinal))).ToList();
            inSearch = true;
            searchResultsPanel.Children.Clear();

            if (matches.Count == 0)
            {
                var empty = new StackPanel { Spacing = 8, Padding = new Thickness(8, 20, 8, 20), HorizontalAlignment = HorizontalAlignment.Center };
                empty.Children.Add(new FontIcon { Glyph = "\uE721", FontSize = 24, Opacity = 0.45, HorizontalAlignment = HorizontalAlignment.Center });
                empty.Children.Add(new TextBlock { Text = $"No settings match \"{trimmed}\"", Opacity = 0.78, HorizontalAlignment = HorizontalAlignment.Center });
                var resetBtn = new Button { Content = "Clear search", HorizontalAlignment = HorizontalAlignment.Center, CornerRadius = new CornerRadius(6) };
                resetBtn.Click += (_, _) => searchBox.Text = "";
                empty.Children.Add(resetBtn);
                searchResultsPanel.Children.Add(empty);
            }
            else
            {
                searchResultsPanel.Children.Add(Hint($"{matches.Count} matching setting{(matches.Count == 1 ? "" : "s")}"));
                foreach (var m in matches)
                {
                    m.HomePanel.Children.Remove(m.Element);
                    var wrapper = new StackPanel { Spacing = 4 };
                    var meta = new Grid();
                    var sectionBadge = new Border
                    {
                        Background = badgeBg, CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 2, 7, 2),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Child = new TextBlock { Text = m.Section, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                    };
                    var jumpBtn = new Button
                    {
                        Content = $"Open {m.Section}",
                        FontSize = 11, Height = 24, Padding = new Thickness(8, 0, 8, 0), CornerRadius = new CornerRadius(4),
                        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
                        HorizontalAlignment = HorizontalAlignment.Right, Opacity = 0.8,
                    };
                    int targetTab = m.TabIndex;
                    jumpBtn.Click += (_, _) => { searchBox.Text = ""; ShowTab(targetTab); };
                    meta.Children.Add(sectionBadge);
                    meta.Children.Add(jumpBtn);
                    wrapper.Children.Add(meta);
                    wrapper.Children.Add(m.Element);
                    searchResultsPanel.Children.Add(wrapper);
                }
            }
            scroller.Content = searchResultsPanel;
            scroller.ChangeView(0, 0, null, true);
        }

        searchBox.TextChanged += (_, _) => ApplySearch(searchBox.Text);
        nav.SelectionChanged += (_, _) =>
        {
            if (nav.SelectedIndex < 0) return;
            if (inSearch) { searchBox.Text = ""; return; }
            ShowTab(nav.SelectedIndex);
        };
        ShowTab(ResolveSettingsTab(openTab));

        // Fixed width: the dialog used to size to each section's text, so switching Performance → another one shrank it by
        // ~130 px and the whole dialog jumped sideways. One width for every section (clamped for narrow windows).
        double settingsWidth = Math.Clamp((Root.ActualWidth > 0 ? Root.ActualWidth : 1200) - 120, 560, 860);
        var split = new Grid { ColumnSpacing = 18, Width = settingsWidth };
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        split.Children.Add(nav);
        Grid.SetColumn(content, 1); split.Children.Add(content);

        var host = new StackPanel { Spacing = 4 };
        host.Children.Add(searchBar);
        host.Children.Add(split);
        host.Children.Add(shortcutError);

        var dialog = new ContentDialog
        {
            Title = "Settings",
            Content = host,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 980.0;
        dialog.Resources["ContentDialogMinWidth"] = Math.Min(780.0, settingsWidth + 48);
        DesignTokens.ApplyDynamicAccentResources(dialog, dark);
        dialog.PrimaryButtonClick += (_, e) =>
        {
            string? problem = FindShortcutConflict(gestureBoxes.Select(b => (b.Action, b.Box.Text)));
            shortcutError.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
            shortcutError.Text = problem ?? "";
            if (problem is not null)
            {
                e.Cancel = true;
                searchBox.Text = "";
                ShowTab(Array.IndexOf(SettingsTabs, "Shortcuts"));
            }
        };
        settingsDialog = dialog;
        var prevAccelStates = _accelerators.Select(a => a.Accelerator.IsEnabled).ToArray();
        foreach (var (_, acc) in _accelerators) acc.IsEnabled = false;
        ContentDialogResult shown;
        try { shown = await ShowDialogAsync(dialog); }
        finally
        {
            for (int i = 0; i < prevAccelStates.Length && i < _accelerators.Count; i++)
                _accelerators[i].Accelerator.IsEnabled = prevAccelStates[i];
        }
        padClosed = true;
        RestoreAllCards();
        if (shown != ContentDialogResult.Primary && !restartRequested)
        {
            if (!s.ToolbarItems.SequenceEqual(toolbarBefore.Items) || s.ToolbarButtonSize != toolbarBefore.Size || s.ToolbarDock != toolbarBefore.Dock)
            {
                (s.ToolbarItems, s.ToolbarButtonSize) = (toolbarBefore.Items, toolbarBefore.Size);
                _lastEffectiveDock = toolbarBefore.Dock;
                ApplyDock(toolbarBefore.Dock);
            }
            return;
        }

        // ===== Apply =====
        ReadPerformance().ApplyTo(s);
        s.CustomPerformance = customOptions;
        s.PredictionMs = (float)prediction.Value;
        s.DebugOverlay = debugToggle.IsOn;
        _debug.Toggle(s.DebugOverlay);

        s.Tilt = ReadTilt();
        s.EraserMode = (EraserMode)Math.Max(0, eraserMode.SelectedIndex);
        s.EraserSize = (float)eraserSize.Value;
        s.BarrelButton = (BarrelButtonAction)Math.Max(0, barrel.SelectedIndex);
        s.ShapeSnap = snapOn.IsOn;
        s.ShapeSnapHoldMs = (int)snapHold.Value;
        s.SnapLineAngles = snapAngles.IsOn;

        s.Pointer = ReadPointer();

        s.TouchDraws = touchDraws.IsOn;
        s.PalmRejectionMs = (int)palmMs.Value;
        s.PalmSizeDips = (float)palmSize.Value;
        s.TwoFingerTapUndo = twoTap.IsOn;
        s.ThreeFingerTapRedo = threeTap.IsOn;

        s.ToolbarButtonSize = sizes[Math.Clamp(btnSize.SelectedIndex, 0, sizes.Length - 1)];
        s.ToolbarItems = ToolbarLayout.Normalize(rows.Where(r => r.On).Select(r => r.Id));
        s.SidebarOnRight = sidebarRight.IsOn;
        s.NavigatorPinned = navPinned.IsOn;
        s.ShowSectionTabs = showTabs.IsOn;
        s.ShowMinimap = showMinimap.IsOn;
        MinimapControl.Enabled = s.ShowMinimap;

        s.Theme = (ThemeMode)Math.Max(0, theme.SelectedIndex);
        s.Style = (VisualStyle)Math.Max(0, visualStyle.SelectedIndex);
        s.AccentSource = (AccentSource)Math.Clamp(auroraMode.SelectedIndex, 0, 2);
        if (s.AccentSource == AccentSource.Custom) s.AccentColor = auroraCustom; // kept when switching away, for next time
        s.Backdrop = (BackdropKind)Math.Max(0, backdrop.SelectedIndex);
        s.InvertPagesInDarkTheme = invert.IsOn;
        s.OledBlackPages = oled.IsOn;
        s.Animations = new AnimationSettings
        {
            Enabled = animEnabled.IsOn,
            PaneTransitions = animPanes.IsOn,
            OverlaysAndPopups = animOverlays.IsOn,
            CanvasMotion = animCanvas.IsOn,
            MicroInteractions = animMicro.IsOn,
            Speed = (AnimationSpeed)Math.Clamp(animSpeed.SelectedIndex, 0, 2),
        };

        s.ExportFormat = (ExportFormat)Math.Clamp(exportFormat.SelectedIndex, 0, 2);
        s.PngDpi = dpis[Math.Clamp(pngDpi.SelectedIndex, 0, dpis.Length - 1)];
        s.ExportBackground = exportBg.IsOn;
        s.AskExportLocation = askWhere.IsOn;
        s.ExportFolder = exportFolder;
        string? newInkLanguage = inkLanguage.SelectedIndex > 0 ? inkLanguages[inkLanguage.SelectedIndex - 1] : null;
        if (s.ReadHandwriting != readInk.IsOn || s.HandwritingLanguage != newInkLanguage)
        {
            bool again = s.HandwritingLanguage != newInkLanguage;
            s.ReadHandwriting = readInk.IsOn;
            s.HandwritingLanguage = newInkLanguage;
            ApplyHandwriting(readAgain: again);
        }
        bool backupNow = autoBackup.IsOn && (!s.AutoBackup || s.AutoBackupFolder != autoFolder);
        s.AutoBackup = autoBackup.IsOn;
        s.AutoBackupKeep = keeps[Math.Clamp(autoKeep.SelectedIndex, 0, keeps.Length - 1)];
        s.AutoBackupFolder = autoFolder;
        s.RecycleBinDays = binDays[Math.Clamp(binKeep.SelectedIndex, 0, binDays.Length - 1)];
        if (backupNow && !restartRequested) Run(BackUpIfDueAsync());

        s.KeyMap.Clear();
        foreach (var (action, def, box) in gestureBoxes)
            if (!string.Equals(box.Text, def, StringComparison.OrdinalIgnoreCase)) s.KeyMap[action] = box.Text;
        ReRegisterAccelerators();

        ApplyDeviceTuning(); // updates _tuning, UiAnimator, engine hardware tuning & canvas motion, pushes ToolState
        var prevDock = Settings.ToolbarDock;
        var nextDock = (DockSide)Math.Max(0, dock.SelectedIndex);
        ApplyDock(nextDock, animate: nextDock != prevDock); // rebuilds the toolbar with the new buttons and size
        _lastEffectiveDock = nextDock;
        ApplyBackdrop();
        ApplyResponsiveLayout();
        BuildOverflowMenu();
        _settings.SaveSoon();
        if (restartRequested) await RestartNowAsync();
    }

    // ---- shortcuts -----------------------------------------------------------------------------

    private static string ActionLabel(string action) => action switch
    {
        "NewPage" => "New page",
        "NewSubpage" => "New subpage",
        "NewSection" => "New section",
        "Undo" => "Undo",
        "Redo" => "Redo",
        "NextPage" => "Next page",
        "PreviousPage" => "Previous page",
        "DemotePage" => "Make page a subpage",
        "PromotePage" => "Promote subpage",
        "ZoomIn" => "Zoom in",
        "ZoomOut" => "Zoom out",
        "Zoom100" => "Zoom to 100%",
        "FullPage" => "Focus mode",
        "Copy" => "Copy",
        "Cut" => "Cut",
        "Paste" => "Paste",
        "Delete" => "Delete selection",
        "SelectAll" => "Select everything on the page",
        "Duplicate" => "Duplicate selection",
        "BringToFront" => "Bring selection to front",
        "SendToBack" => "Send selection to back",
        "Layers" => "Show / hide layers",
        "NewLayer" => "New layer",
        "InsertPicture" => "Insert picture",
        "NewFromTemplate" => "New page from a template",
        "DeletePage" => "Delete page",
        "Settings" => "Settings",
        "ToolPen" => "Tool: Pen",
        "ToolHighlighter" => "Tool: Highlighter",
        "ToolEraser" => "Tool: Eraser",
        "ToolLasso" => "Tool: Lasso",
        "ToolText" => "Tool: Type text",
        "ToolShapes" => "Tool: Shapes",
        "ToolFill" => "Tool: Fill",
        "ToolNote" => "Tool: Sticky note",
        "ToolTape" => "Tool: Tape",
        "ToolRuler" => "Ruler on / off",
        "ToolInsertSpace" => "Tool: Insert space",
        "ExportPdf" => "Export page as PDF",
        "QuickSwitch" => "Quick switch (pages, tags, commands)",
        "ToggleSidebar" => "Show / hide navigator",
        "DebugOverlay" => "Debug overlay",
        _ when action.StartsWith("Tag", StringComparison.Ordinal) && int.TryParse(action.AsSpan(3), out int n) =>
            TagDefinition.BuiltIn.FirstOrDefault(t => t.Shortcut == n)?.Name is { } name ? $"Tag: {name}" : $"Custom tag {n}",
        _ => action,
    };

    /// <summary>Turns the key just pressed plus the held modifiers into a gesture string ("Ctrl+Shift+N"), or null for a bare modifier.</summary>
    private static string? GestureFromKey(VirtualKey key)
    {
        if (key is VirtualKey.Control or VirtualKey.Shift or VirtualKey.Menu or VirtualKey.LeftControl or VirtualKey.RightControl
            or VirtualKey.LeftShift or VirtualKey.RightShift or VirtualKey.LeftMenu or VirtualKey.RightMenu
            or VirtualKey.LeftWindows or VirtualKey.RightWindows or VirtualKey.None) return null;
        static bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var parts = new List<string>();
        if (Down(VirtualKey.Control)) parts.Add("Ctrl");
        if (Down(VirtualKey.Menu)) parts.Add("Alt");
        if (Down(VirtualKey.Shift)) parts.Add("Shift");
        int k = (int)key;
        string name = k switch
        {
            187 => "Plus",
            189 => "Minus",
            188 => ",",
            219 => "[",
            221 => "]",
            >= 48 and <= 57 => ((char)k).ToString(),
            >= 65 and <= 90 => ((char)k).ToString(),
            _ => key.ToString(),
        };
        parts.Add(name);
        return string.Join("+", parts);
    }

    private static string? FindShortcutConflict(IEnumerable<(string Action, string Gesture)> all)
    {
        var seen = new Dictionary<(VirtualKeyModifiers, VirtualKey), string>();
        foreach (var (action, gesture) in all)
        {
            if (!KeyMap.TryParse(gesture, out var mods, out var key) || key == VirtualKey.None)
                return $"\"{gesture}\" is not a valid shortcut for {ActionLabel(action)}.";
            if (!KeyMap.IsToolKey(action) && (mods & (VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu | VirtualKeyModifiers.Windows)) == 0 && TypesText(key))
                return $"{gesture} needs Ctrl or Alt for {ActionLabel(action)}: on its own it would also run while you type.";
            if (seen.TryGetValue((mods, key), out var other))
                return $"{gesture} is used by both {ActionLabel(other)} and {ActionLabel(action)}.";
            seen[(mods, key)] = action;
        }
        return null;
    }

    /// <summary>Keys that write or edit in a text box when pressed without Ctrl or Alt.</summary>
    private static bool TypesText(VirtualKey key) =>
        key is >= VirtualKey.Number0 and <= VirtualKey.Number9 or >= VirtualKey.A and <= VirtualKey.Z
            or >= VirtualKey.NumberPad0 and <= VirtualKey.Divide or VirtualKey.Space or VirtualKey.Enter or VirtualKey.Back or VirtualKey.Tab
        || (int)key is >= 186 and <= 226;

    private void ReRegisterAccelerators()
    {
        foreach (var (_, acc) in _accelerators) Root.KeyboardAccelerators.Remove(acc);
        _accelerators.Clear();
        RegisterAccelerators();
    }

    // ---- restarting after a location change ----

    /// <summary>
    /// A UNC path or a mapped network drive. SQLite's WAL journal needs shared memory and file locking that network file
    /// systems do not provide reliably, so a database there can be damaged.
    /// </summary>
    internal static bool IsNetworkFolder(string folder)
    {
        try
        {
            string full = System.IO.Path.GetFullPath(folder);
            if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return true;
            if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) full = full[4..];
            if (full.StartsWith(@"\\", StringComparison.Ordinal)) return true; // \\server\share
            string? root = System.IO.Path.GetPathRoot(full);
            return !string.IsNullOrEmpty(root) && new System.IO.DriveInfo(root).DriveType == System.IO.DriveType.Network;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Inside a OneDrive folder (personal or work), where the database file is synced as a whole.</summary>
    private static bool IsCloudSyncedFolder(string folder)
    {
        string full;
        try { full = System.IO.Path.GetFullPath(folder).TrimEnd('\\') + "\\"; }
        catch (Exception) { return false; }
        foreach (var name in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
        {
            if (Environment.GetEnvironmentVariable(name) is not { Length: > 0 } root) continue;
            if (full.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsWritableFolder(string folder)
    {
        try
        {
            string probe = System.IO.Path.Combine(folder, $".nib-write-test-{Guid.NewGuid():N}");
            System.IO.File.WriteAllText(probe, "x");
            System.IO.File.Delete(probe);
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Saves everything, starts a new Nib that waits for this one to exit, and closes this window.</summary>
    private async Task RestartNowAsync()
    {
        _settings.SaveNow();
        if (_storage is not null) await Task.Run(() => _storage.Flush(TimeSpan.FromSeconds(5)));
        DataLocation.LaunchSuccessor();
        SaveAndClose(); // also what is still on its way to storage: an open text box, the last strokes
    }
}
