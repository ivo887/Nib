using System;
using System.Collections.Generic;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Nib.App.Ink;
using Nib.Core.Ink;
using Nib.Core.Model;

namespace Nib.App.Shell;

/// <summary>
/// Settings popovers for Pen (unified slot with saved presets, color swatches, thickness presets, nib kinds,
/// and collapsible dynamics), Highlighter, Eraser, Shapes and Fill. Every change applies immediately to the next stroke.
/// </summary>
internal static class ToolFlyouts
{
    public static readonly uint[] PenColors =
    {
        0xFF1F1F1F, 0xFF5F6368, 0xFF1957C9, 0xFF0F9D58, 0xFFC62828, 0xFFE8710A,
        0xFF8E24AA, 0xFF00838F, 0xFF795548, 0xFF14213D, 0xFFD81B60, 0xFF7CB342,
    };

    public static readonly uint[] HighlighterColors =
    {
        0xFFFFE135, 0xFF7CF57C, 0xFF6EC6FF, 0xFFFF8AD8, 0xFFFFA94D, 0xFFB388FF,
    };

    /// <summary>Fill bucket colors: soft tints first (they sit under ink and keep it readable), then stronger ones.</summary>
    public static readonly uint[] FillColors =
    {
        0xFFFFE08A, 0xFFFFC9A3, 0xFFFFB8C6, 0xFFDCC4FF, 0xFFB3DBFF, 0xFFB5EBC9,
        0xFFFFC107, 0xFFFF7043, 0xFFE53935, 0xFF1E88E5, 0xFF43A047, 0xFFE3E5EA,
    };

    private static readonly float[] PenThicknessPresets = { 0.8f, 1.4f, 2.2f, 4.0f, 7.0f };
    private static readonly float[] EraserSizePresets = { 8f, 16f, 28f, 48f };

    /// <summary>Unified Pen popover: saved preset pills, colors, quick thickness presets, nib styles, and advanced dynamics.</summary>
    public static Flyout ForPenPopover(
        IList<PenPreset> presets,
        int activeIndex,
        Action<int, PenPreset> changed,
        Action<int> presetSelected,
        Func<int> addPreset,
        Action<int> removePreset,
        bool darkPages = false,
        bool oledBlack = false,
        Action? pickFromPage = null)
    {
        int idx = presets.Count == 0 ? 0 : Math.Clamp(activeIndex, 0, presets.Count - 1);
        var current = presets.Count == 0 ? PenPreset.DefaultFavorites()[0] : presets[idx];
        var root = new StackPanel { Spacing = 10, Width = 304 };
        DesignTokens.ApplyDynamicAccentResources(root); // before the controls load: they resolve their colors only once

        var preview = new CanvasControl
        {
            Height = 56,
            ClearColor = Colors2D.From(darkPages ? (oledBlack ? 0xFF050507u : 0xFF18191Du) : 0xFFFAFAFCu),
        };
        preview.Draw += (s, e) => DrawPreviewStroke(s, e.DrawingSession, current, darkPages, oledBlack);
        root.Children.Add(new Border { Child = preview, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = Toolbar.Divider() });

        bool syncing = false;
        Slider? widthSlider = null, thinSlider = null, tiltSlider = null, stabSlider = null;
        TextBlock? tiltNote = null;
        ToggleSwitch? pressureSwitch = null;
        Action<PressureCurve>? showCurve = null;
        VariableSizedWrapGrid? kindsGrid = null;
        var swatches = new List<(Button Button, uint Color, FontIcon Check)>();
        var thickButtons = new List<(Button Button, Microsoft.UI.Xaml.Shapes.Ellipse Dot, float Width)>();
        var presetChips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        bool initDark = Application.Current.RequestedTheme == ApplicationTheme.Dark;
        var selectedRing = DesignTokens.AccentBrush(initDark);
        var selectedBg = DesignTokens.AccentSubtleFill(initDark);
        var idleRing = DesignTokens.SwatchRing(initDark);
        var clearBg = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        AdvancedColorPicker.Handle? colorHandle = null;

        void SyncColors()
        {
            foreach (var (button, c, check) in swatches)
            {
                bool on = c == (current.Color | 0xFF000000);
                check.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                button.BorderBrush = on ? selectedRing : idleRing;
                button.BorderThickness = new Thickness(on ? 2 : 1);
            }
            colorHandle?.Sync(current.Color);
        }

        void SyncThicknessButtons()
        {
            var colorBrush = new SolidColorBrush(Colors2D.From(current.Color));
            foreach (var (b, dot, w) in thickButtons)
            {
                dot.Fill = colorBrush;
                dot.Stroke = idleRing;
                dot.StrokeThickness = 1;
                bool on = MathF.Abs(current.Width - w) <= 0.15f;
                b.BorderBrush = on ? selectedRing : idleRing;
                b.BorderThickness = new Thickness(on ? 1.5 : 1);
                b.Background = on ? selectedBg : clearBg;
            }
        }

        void SyncControls()
        {
            syncing = true;
            if (kindsGrid is not null)
            {
                int kIdx = 0;
                foreach (var k in AllPenKinds)
                {
                    if (kIdx < kindsGrid.Children.Count && kindsGrid.Children[kIdx] is ToggleButton tb)
                        tb.IsChecked = current.Kind == k;
                    kIdx++;
                }
            }
            if (widthSlider is not null)
            {
                var (lo, hi) = WidthRange(current.Kind);
                widthSlider.Minimum = lo; widthSlider.Maximum = hi;
                widthSlider.Value = Math.Clamp(current.Width, lo, hi);
            }
            if (pressureSwitch is not null) pressureSwitch.IsOn = current.Dynamics.PressureEnabled;
            showCurve?.Invoke(current.Dynamics.Curve);
            if (thinSlider is not null) thinSlider.Value = current.Dynamics.MinWidthRatio * 100;
            if (tiltSlider is not null)
            {
                bool supportsTilt = current.Kind != PenKind.Ballpoint;
                tiltSlider.IsEnabled = supportsTilt;
                tiltSlider.Value = current.Dynamics.TiltSensitivity * 100;
            }
            if (tiltNote is not null)
                tiltNote.Visibility = current.Kind == PenKind.Ballpoint ? Visibility.Visible : Visibility.Collapsed;
            if (stabSlider is not null) stabSlider.Value = current.Stabilizer * 100;
            SyncColors();
            SyncThicknessButtons();
            syncing = false;
        }

        void RebuildPresetChips()
        {
            presetChips.Children.Clear();
            for (int i = 0; i < presets.Count; i++)
            {
                int pi = i;
                var p = presets[i];
                bool active = pi == idx;
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(new FontIcon { Glyph = Toolbar.PenGlyph(p.Kind), FontSize = 12 });
                row.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 8, Height = 8, Fill = new SolidColorBrush(Colors2D.From(p.Color)), Stroke = idleRing, StrokeThickness = 1 });
                var chipWText = new TextBlock { Text = $"{p.Width:0.#}", FontSize = 11 };
                DesignTokens.SetTabularNumbers(chipWText);
                row.Children.Add(chipWText);
                var chip = new Button
                {
                    Height = 28,
                    Padding = new Thickness(7, 0, 7, 0),
                    CornerRadius = new CornerRadius(14),
                    BorderThickness = new Thickness(active ? 1.5 : 1),
                    BorderBrush = active ? selectedRing : idleRing,
                    Background = active ? selectedBg : clearBg,
                    Content = row,
                };
                ToolTipService.SetToolTip(chip, $"Preset {pi + 1}: {p.Kind} ({p.Width:0.#} pt)");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chip, $"Pen preset {pi + 1}");
                UiAnimator.AttachPressFeedback(chip, 0.95f);
                chip.Click += (_, _) =>
                {
                    idx = pi;
                    current = presets[pi];
                    presetSelected(pi);
                    preview.Invalidate();
                    SyncControls();
                    RebuildPresetChips();
                };
                presetChips.Children.Add(chip);
            }
            if (presets.Count < 8)
            {
                var addBtn = new Button
                {
                    Width = 28, Height = 28, Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(14),
                    BorderThickness = new Thickness(1), BorderBrush = idleRing, Background = clearBg,
                    Content = new FontIcon { Glyph = "\uE710", FontSize = 11 },
                };
                ToolTipService.SetToolTip(addBtn, "Save new preset");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(addBtn, "Add preset");
                UiAnimator.AttachPressFeedback(addBtn, 0.92f);
                addBtn.Click += (_, _) =>
                {
                    idx = addPreset();
                    current = presets[Math.Clamp(idx, 0, presets.Count - 1)];
                    preview.Invalidate();
                    SyncControls();
                    RebuildPresetChips();
                };
                presetChips.Children.Add(addBtn);
            }
            if (presets.Count > 1)
            {
                var delBtn = new Button
                {
                    Width = 28, Height = 28, Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(14),
                    BorderThickness = new Thickness(0), Background = clearBg, Opacity = 0.72,
                    Content = new FontIcon { Glyph = "\uE74D", FontSize = 11 },
                };
                DesignTokens.ApplyGhostButtonResources(delBtn, root.ActualTheme == ElementTheme.Dark);
                ToolTipService.SetToolTip(delBtn, "Delete selected preset");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(delBtn, "Delete preset");
                UiAnimator.AttachPressFeedback(delBtn, 0.92f);
                delBtn.Click += (_, _) =>
                {
                    removePreset(idx);
                    idx = Math.Clamp(idx, 0, Math.Max(0, presets.Count - 1));
                    current = presets[idx];
                    preview.Invalidate();
                    SyncControls();
                    RebuildPresetChips();
                };
                presetChips.Children.Add(delBtn);
            }
        }

        void Update(PenPreset p)
        {
            current = p;
            if ((uint)idx < (uint)presets.Count) presets[idx] = p;
            preview.Invalidate();
            changed(idx, p);
            RebuildPresetChips();
            SyncThicknessButtons();
        }

        // 1. Saved presets row
        var presetsWrap = new ScrollViewer
        {
            Content = presetChips,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        RebuildPresetChips();
        root.Children.Add(SectionLabel("Presets"));
        root.Children.Add(presetsWrap);

        // 2. Color swatches
        var palette = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, MaximumRowsOrColumns = 6, ItemWidth = 48, ItemHeight = 38 };
        foreach (uint c in PenColors)
        {
            uint color = c;
            var (btn, check) = ColorSwatch(color, () => { Update(current with { Color = color }); SyncColors(); });
            swatches.Add((btn, c, check));
            palette.Children.Add(btn);
        }
        root.Children.Add(SectionLabel("Color"));
        root.Children.Add(palette);
        root.Children.Add(AdvancedColorPicker.Create(current.Color, c => { Update(current with { Color = c }); SyncColors(); }, pickFromPage, out var penColorHandle));
        colorHandle = penColorHandle;

        // 3. Thickness presets + fine Width slider
        var thickRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (float tw in PenThicknessPresets)
        {
            float wVal = tw;
            double dot = Math.Clamp(4 + tw * 1.9, 4, 15);
            var chipContent = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var dotShape = new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = dot, Height = dot,
                Fill = new SolidColorBrush(Colors2D.From(current.Color)),
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            chipContent.Children.Add(dotShape);
            chipContent.Children.Add(new TextBlock { Text = $"{tw:0.#}", FontSize = 10, Opacity = 0.78, HorizontalAlignment = HorizontalAlignment.Center });
            var tb = new Button { Width = 52, Height = 34, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Content = chipContent };
            ToolTipService.SetToolTip(tb, $"{tw:0.#} pt");
            UiAnimator.AttachPressFeedback(tb, 0.94f);
            tb.Click += (_, _) =>
            {
                var (lo, hi) = WidthRange(current.Kind);
                float clamped = Math.Clamp(wVal, lo, hi);
                Update(current with { Width = clamped });
                if (widthSlider is not null)
                {
                    syncing = true;
                    widthSlider.Value = clamped;
                    syncing = false;
                }
            };
            thickButtons.Add((tb, dotShape, tw));
            thickRow.Children.Add(tb);
        }
        root.Children.Add(SectionLabel("Thickness"));
        root.Children.Add(thickRow);

        var (widthLo, widthHi) = WidthRange(current.Kind);
        root.Children.Add(LabeledSliderWithReadout("Fine size", "{0:0.#} pt", widthLo, widthHi, Math.Clamp(current.Width, widthLo, widthHi), 0.1,
            v => { if (!syncing) Update(current with { Width = (float)v }); }, out widthSlider));

        // 4. Nib picker
        kindsGrid = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, MaximumRowsOrColumns = 4, ItemWidth = 74, ItemHeight = 56 };
        foreach (var k in AllPenKinds)
        {
            var face = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center };
            face.Children.Add(new FontIcon { Glyph = Toolbar.PenGlyph(k), FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center });
            face.Children.Add(new TextBlock { Text = NibLabel(k), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center });
            var tb = new ToggleButton { Content = face, IsChecked = current.Kind == k, Width = 70, Height = 52, Padding = new Thickness(0), CornerRadius = new CornerRadius(8) };
            DesignTokens.ApplySubtleToggleResources(tb, root.ActualTheme == ElementTheme.Dark);
            UiAnimator.AttachPressFeedback(tb, 0.94f);
            ToolTipService.SetToolTip(tb, NibHint(k));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tb, k.ToString());
            tb.Click += (_, _) =>
            {
                for (int ci = 0; ci < kindsGrid.Children.Count; ci++) if (kindsGrid.Children[ci] is ToggleButton other) other.IsChecked = ReferenceEquals(other, tb);
                Update(current.WithKind(k));
                SyncControls();
            };
            kindsGrid.Children.Add(tb);
        }
        void SyncKindTheme()
        {
            bool dark = root.ActualTheme == ElementTheme.Dark;
            selectedRing = DesignTokens.AccentBrush(dark);
            selectedBg = DesignTokens.AccentSubtleFill(dark);
            idleRing = DesignTokens.SwatchRing(dark);
            DesignTokens.ApplyDynamicAccentResources(root, dark);
            for (int ci = 0; ci < kindsGrid.Children.Count; ci++)
                if (kindsGrid.Children[ci] is ToggleButton tb) DesignTokens.ApplySubtleToggleResources(tb, dark);
            SyncColors();
            SyncThicknessButtons();
            RebuildPresetChips();
        }
        root.Loaded += (_, _) => SyncKindTheme();
        root.ActualThemeChanged += (_, _) => SyncKindTheme();
        root.Children.Add(SectionLabel("Nib style"));
        root.Children.Add(kindsGrid);

        // 5. Collapsible dynamics section so common color/thickness changes stay ultra-fast
        var dynamicsPanel = new StackPanel { Spacing = 8 };
        pressureSwitch = new ToggleSwitch { Header = "Pressure", IsOn = current.Dynamics.PressureEnabled, OnContent = "On", OffContent = "Off" };
        pressureSwitch.Toggled += (_, _) => { if (!syncing) Update(current with { Dynamics = Clone(current.Dynamics, pressureEnabled: pressureSwitch.IsOn) }); };
        dynamicsPanel.Children.Add(pressureSwitch);

        dynamicsPanel.Children.Add(CurveSection(current.Dynamics.Curve, v => Update(current with { Dynamics = Clone(current.Dynamics, curve: v) }), out showCurve));

        dynamicsPanel.Children.Add(LabeledSliderWithReadout("Thinnest line", "{0:0}%", 0, 100, current.Dynamics.MinWidthRatio * 100, 1,
            v => { if (!syncing) Update(current with { Dynamics = Clone(current.Dynamics, minWidth: (float)(v / 100)) }); }, out thinSlider));

        dynamicsPanel.Children.Add(LabeledSliderWithReadout("Tilt sensitivity", "{0:0}%", 0, 100, current.Dynamics.TiltSensitivity * 100, 1,
            v => { if (!syncing) Update(current with { Dynamics = Clone(current.Dynamics, tilt: (float)(v / 100)) }); }, out tiltSlider));
        tiltSlider.IsEnabled = current.Kind != PenKind.Ballpoint;

        tiltNote = new TextBlock
        {
            Text = "Ballpoint uses a round tip. Choose Fountain, Pencil, Brush, Calligraphy, Marker or Watercolor for pen tilt.",
            FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap,
            Visibility = current.Kind == PenKind.Ballpoint ? Visibility.Visible : Visibility.Collapsed,
        };
        dynamicsPanel.Children.Add(tiltNote);

        dynamicsPanel.Children.Add(LabeledSliderWithReadout("Stabilizer", "{0:0}%", 0, 100, current.Stabilizer * 100, 1,
            v => { if (!syncing) Update(current with { Stabilizer = (float)(v / 100) }); }, out stabSlider));

        root.Children.Add(new Expander
        {
            Header = "Pressure, tilt & stabilizer",
            IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = dynamicsPanel,
        });

        SyncColors();
        SyncThicknessButtons();

        // Right padding keeps sliders and chips clear of the overlay scrollbar (it drew across their right ends).
        var flyout = new Flyout { Content = new ScrollViewer { Content = root, MaxHeight = 640, Padding = new Thickness(0, 0, 12, 0) } };
        flyout.Closed += (_, _) => preview.RemoveFromVisualTree();
        return flyout;
    }

    private static readonly PenKind[] AllPenKinds =
    {
        PenKind.Ballpoint, PenKind.Fountain, PenKind.Pencil, PenKind.Brush, PenKind.Calligraphy, PenKind.Marker, PenKind.Watercolor,
    };

    private static TextBlock SectionLabel(string text) => new()
    {
        Text = text,
        FontSize = 11.5,
        FontWeight = FontWeights.SemiBold,
        Opacity = 0.72,
    };

    /// <summary>A grid of color swatches with the current one marked (the text format bar uses it too).</summary>
    public static FrameworkElement Palette(uint[] colors, uint now, Action<uint> choose)
    {
        var palette = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, MaximumRowsOrColumns = 6, ItemWidth = 48, ItemHeight = 38 };
        foreach (uint c in colors)
        {
            uint color = c;
            var (b, check) = ColorSwatch(color, () => choose(color));
            if (color == now) check.Visibility = Visibility.Visible;
            palette.Children.Add(b);
        }
        return palette;
    }

    private static (Button Button, FontIcon Check) ColorSwatch(uint color, Action clicked)
    {
        float lum = (((color >> 16) & 0xFF) * 0.299f + ((color >> 8) & 0xFF) * 0.587f + (color & 0xFF) * 0.114f) / 255f;
        var check = new FontIcon { Glyph = "\uE73E", FontSize = 12, Foreground = new SolidColorBrush(Colors2D.From(lum > 0.6f ? 0xFF000000 : 0xFFFFFFFF)), Visibility = Visibility.Collapsed };
        var face = new Grid();
        face.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 24, Height = 24, Fill = new SolidColorBrush(Colors2D.From(color)) });
        face.Children.Add(check);
        var b = new Button { Width = 32, Height = 32, Padding = new Thickness(0), CornerRadius = new CornerRadius(16), Content = face };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, Nib.Core.Rendering.ColorUtil.ToHex(color));
        UiAnimator.AttachPressFeedback(b, 0.92f);
        b.Click += (_, _) => clicked();
        return (b, check);
    }

    private static void DrawPreviewStroke(CanvasControl s, Microsoft.Graphics.Canvas.CanvasDrawingSession ds, PenPreset current, bool darkPages, bool oledBlack)
    {
        var pts = new InkPoint[90];
        float span = MathF.Max(28f, (float)s.ActualWidth - 28f);
        for (int i = 0; i < pts.Length; i++)
        {
            float t = i / (float)(pts.Length - 1);
            float x = 14 + t * span;
            float y = 28 + MathF.Sin(t * MathF.PI * 2.2f) * 12;
            float p = 0.1f + 0.9f * MathF.Sin(t * MathF.PI);
            pts[i] = new InkPoint(x, y, p, 82f * t, 25f * MathF.Sin(t * MathF.PI), -1, i * 6);
        }
        var sink = new Win2DRunSink(ds);
        new StrokeGeometryBuilder().Build(current.Kind, current.Color, current.Width, current.Dynamics, StrokeFlags.HasPressure | StrokeFlags.HasTilt, pts, sink);
        var visual = sink.TakeVisual();
        // Like the page renderer: on dark paper the runs of a translucent stroke replace each other where they overlap.
        bool asOnePiece = darkPages && visual.Runs.Length > 1 && visual.Runs[0].Multiply;
        var layer = asOnePiece ? ds.CreateLayer(PageRenderer.RealLayer) : null;
        if (asOnePiece) ds.Blend = Microsoft.Graphics.Canvas.CanvasBlend.Copy;
        for (int i = 0; i < visual.Geometries.Length; i++)
        {
            var run = visual.Runs[i];
            if (run.Multiply)
            {
                if (!darkPages)
                {
                    ds.Blend = Microsoft.Graphics.Canvas.CanvasBlend.Min;
                    ds.FillGeometry(visual.Geometries[i], Colors2D.From(run.FillColor));
                    ds.Blend = Microsoft.Graphics.Canvas.CanvasBlend.SourceOver;
                }
                else
                {
                    uint c = Nib.Core.Rendering.ColorUtil.ToDarkMode(run.BaseColor, oledBlack);
                    ds.FillGeometry(visual.Geometries[i], Colors2D.From((c & 0x00FFFFFFu) | ((uint)(run.Strength * 200) << 24)));
                }
            }
            else
            {
                uint c = darkPages ? Nib.Core.Rendering.ColorUtil.ToDarkMode(run.FillColor, oledBlack) : run.FillColor;
                ds.FillGeometry(visual.Geometries[i], Colors2D.From(c));
            }
        }
        if (asOnePiece) ds.Blend = Microsoft.Graphics.Canvas.CanvasBlend.SourceOver;
        layer?.Dispose();
        visual.Dispose();
    }

    /// <summary>Pen or highlighter settings with a live preview stroke drawn by the real ink engine.</summary>
    public static Flyout ForPen(PenPreset preset, bool highlighter, Action<PenPreset> changed, Action? remove, bool darkPages = false, bool oledBlack = false, Action? pickFromPage = null)
    {
        var current = preset;
        var root = new StackPanel { Spacing = 10, Width = 280 };
        DesignTokens.ApplyDynamicAccentResources(root); // before the controls load: they resolve their colors only once
        var preview = new CanvasControl
        {
            Height = 64,
            ClearColor = Colors2D.From(darkPages ? (oledBlack ? 0xFF050507u : 0xFF18191Du) : 0xFFFAFAFCu),
        };
        preview.Draw += (s, e) => DrawPreviewStroke(s, e.DrawingSession, current, darkPages, oledBlack);
        root.Children.Add(new Border { Child = preview, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = Toolbar.Divider() });

        bool syncing = false; // true while the flyout itself moves the sliders (a nib change), so they don't echo back
        Slider? widthSlider = null, thinSlider = null, tiltSlider = null, stabSlider = null;
        Action<PressureCurve>? showCurve = null;
        TextBlock? tiltNote = null;
        ToggleSwitch? pressureSwitch = null;
        void Update(PenPreset p)
        {
            current = p;
            preview.Invalidate();
            changed(p);
        }
        void SyncControls()
        {
            syncing = true;
            if (widthSlider is not null)
            {
                var (lo, hi) = WidthRange(current.Kind);
                widthSlider.Minimum = lo; widthSlider.Maximum = hi;
                widthSlider.Value = Math.Clamp(current.Width, lo, hi);
            }
            showCurve?.Invoke(current.Dynamics.Curve);
            if (thinSlider is not null) thinSlider.Value = current.Dynamics.MinWidthRatio * 100;
            if (tiltSlider is not null)
            {
                bool supportsTilt = current.Kind != PenKind.Ballpoint;
                tiltSlider.IsEnabled = supportsTilt;
                tiltSlider.Value = current.Dynamics.TiltSensitivity * 100;
            }
            if (tiltNote is not null)
                tiltNote.Visibility = current.Kind == PenKind.Ballpoint ? Visibility.Visible : Visibility.Collapsed;
            if (pressureSwitch is not null) pressureSwitch.IsOn = current.Dynamics.PressureEnabled;
            if (stabSlider is not null) stabSlider.Value = current.Stabilizer * 100;
            syncing = false;
        }

        if (!highlighter)
        {
            var kinds = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, MaximumRowsOrColumns = 4, ItemWidth = 68, ItemHeight = 58 };
            foreach (var k in AllPenKinds)
            {
                var face = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center };
                face.Children.Add(new FontIcon { Glyph = Toolbar.PenGlyph(k), FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center });
                face.Children.Add(new TextBlock { Text = NibLabel(k), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center });
                var tb = new ToggleButton { Content = face, IsChecked = current.Kind == k, Width = 64, Height = 54, Padding = new Thickness(0), CornerRadius = new CornerRadius(8) };
                DesignTokens.ApplySubtleToggleResources(tb, root.ActualTheme == ElementTheme.Dark);
                UiAnimator.AttachPressFeedback(tb, 0.94f);
                ToolTipService.SetToolTip(tb, NibHint(k));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tb, k.ToString());
                tb.Click += (_, _) =>
                {
                    for (int ci = 0; ci < kinds.Children.Count; ci++) if (kinds.Children[ci] is ToggleButton other) other.IsChecked = ReferenceEquals(other, tb);
                    Update(current.WithKind(k)); // the new nib arrives with its own width and feel
                    SyncControls();
                };
                kinds.Children.Add(tb);
            }
            void SyncKindsTheme()
            {
                bool dark = root.ActualTheme == ElementTheme.Dark;
                for (int ci = 0; ci < kinds.Children.Count; ci++)
                    if (kinds.Children[ci] is ToggleButton tb) DesignTokens.ApplySubtleToggleResources(tb, dark);
            }
            root.Loaded += (_, _) => SyncKindsTheme();
            root.ActualThemeChanged += (_, _) => SyncKindsTheme();
            root.Children.Add(kinds);
        }

        var palette = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, MaximumRowsOrColumns = 6, ItemWidth = 44, ItemHeight = 38 };
        var swatches = new List<(Button Button, uint Color, FontIcon Check)>();
        var selectedRing = DesignTokens.AccentBrush(root.ActualTheme == ElementTheme.Dark);
        var idleRing = DesignTokens.SwatchRing(root.ActualTheme == ElementTheme.Dark);
        AdvancedColorPicker.Handle? colorHandle = null;
        void MarkSelectedColor()
        {
            foreach (var (button, c, check) in swatches)
            {
                bool on = c == (current.Color | 0xFF000000);
                check.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                button.BorderBrush = on ? selectedRing : idleRing;
                button.BorderThickness = new Thickness(on ? 2 : 1);
            }
            colorHandle?.Sync(current.Color);
        }
        void SyncTheme()
        {
            bool dark = root.ActualTheme == ElementTheme.Dark;
            selectedRing = DesignTokens.AccentBrush(dark);
            idleRing = DesignTokens.SwatchRing(dark);
            DesignTokens.ApplyDynamicAccentResources(root, dark);
            MarkSelectedColor();
        }
        root.Loaded += (_, _) => SyncTheme();
        root.ActualThemeChanged += (_, _) => SyncTheme();
        foreach (uint c in highlighter ? HighlighterColors : PenColors)
        {
            uint color = c;
            var (b, check) = ColorSwatch(color, () => { Update(current with { Color = color }); MarkSelectedColor(); });
            swatches.Add((b, c, check));
            palette.Children.Add(b);
        }
        MarkSelectedColor();
        root.Children.Add(palette);
        root.Children.Add(AdvancedColorPicker.Create(current.Color, c => { Update(current with { Color = c }); MarkSelectedColor(); }, pickFromPage, out var penColorHandle));
        colorHandle = penColorHandle;

        var (widthLo, widthHi) = highlighter ? (6f, 36f) : WidthRange(current.Kind);
        root.Children.Add(LabeledSliderWithReadout("Width", "{0:0.#} pt", widthLo, widthHi, Math.Clamp(current.Width, widthLo, widthHi), 0.1,
            v => { if (!syncing) Update(current with { Width = (float)v }); }, out widthSlider));

        var pressure = new ToggleSwitch { Header = "Pressure", IsOn = current.Dynamics.PressureEnabled, OnContent = "On", OffContent = "Off" };
        pressureSwitch = pressure;
        pressure.Toggled += (_, _) => { if (!syncing) Update(current with { Dynamics = Clone(current.Dynamics, pressureEnabled: pressure.IsOn) }); };
        root.Children.Add(pressure);

        root.Children.Add(CurveSection(current.Dynamics.Curve, v => Update(current with { Dynamics = Clone(current.Dynamics, curve: v) }), out showCurve));

        root.Children.Add(LabeledSliderWithReadout("Thinnest line", "{0:0}%", 0, 100, current.Dynamics.MinWidthRatio * 100, 1,
            v => { if (!syncing) Update(current with { Dynamics = Clone(current.Dynamics, minWidth: (float)(v / 100)) }); }, out thinSlider));
        root.Children.Add(LabeledSliderWithReadout("Tilt sensitivity", "{0:0}%", 0, 100, current.Dynamics.TiltSensitivity * 100, 1,
            v => { if (!syncing) Update(current with { Dynamics = Clone(current.Dynamics, tilt: (float)(v / 100)) }); }, out tiltSlider));
        tiltSlider.IsEnabled = current.Kind != PenKind.Ballpoint;
        tiltNote = new TextBlock
        {
            Text = "Ballpoint uses a round tip. Choose Fountain, Pencil, Brush, Calligraphy, Marker or Watercolor for pen tilt.",
            FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap,
            Visibility = current.Kind == PenKind.Ballpoint ? Visibility.Visible : Visibility.Collapsed,
        };
        root.Children.Add(tiltNote);
        root.Children.Add(LabeledSliderWithReadout("Stabilizer", "{0:0}%", 0, 100, current.Stabilizer * 100, 1,
            v => { if (!syncing) Update(current with { Stabilizer = (float)(v / 100) }); }, out stabSlider));

        var flyout = new Flyout();
        if (remove is not null)
        {
            var del = new Button { Content = "Remove this pen", HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(6) };
            del.Click += (_, _) => { flyout.Hide(); remove(); };
            root.Children.Add(del);
        }
        flyout.Content = new ScrollViewer { Content = root, MaxHeight = 640, Padding = new Thickness(0, 0, 12, 0) };
        flyout.Closed += (_, _) => preview.RemoveFromVisualTree();
        return flyout;
    }

    public static Flyout ForEraser(EraserMode mode, float size, Action<EraserMode, float> changed)
    {
        var root = new StackPanel { Spacing = 10, Width = 252 };
        DesignTokens.ApplyDynamicAccentResources(root); // before the controls load: they resolve their colors only once
        var radio = new RadioButtons { Header = "Eraser" };
        radio.Items.Add("Whole strokes");
        radio.Items.Add("Precise (pixel)");
        radio.SelectedIndex = mode == EraserMode.Pixel ? 1 : 0;
        float currentSize = size;
        Slider? sizeSlider = null;
        bool syncing = false;
        radio.SelectionChanged += (_, _) => changed(radio.SelectedIndex == 1 ? EraserMode.Pixel : EraserMode.Stroke, currentSize);
        root.Children.Add(radio);

        var quickRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (float es in EraserSizePresets)
        {
            float sz = es;
            var btn = new Button { Width = 54, Height = 28, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), Content = new TextBlock { Text = $"{es:0} px", FontSize = 11.5 } };
            UiAnimator.AttachPressFeedback(btn, 0.94f);
            btn.Click += (_, _) =>
            {
                currentSize = sz;
                if (sizeSlider is not null) { syncing = true; sizeSlider.Value = sz; syncing = false; }
                changed(radio.SelectedIndex == 1 ? EraserMode.Pixel : EraserMode.Stroke, currentSize);
            };
            quickRow.Children.Add(btn);
        }
        root.Children.Add(quickRow);

        root.Children.Add(LabeledSliderWithReadout("Size", "{0:0} px", 4, 80, size, 1, v =>
        {
            if (syncing) return;
            currentSize = (float)v;
            changed(radio.SelectedIndex == 1 ? EraserMode.Pixel : EraserMode.Stroke, currentSize);
        }, out sizeSlider));
        root.Loaded += (_, _) => DesignTokens.ApplyDynamicAccentResources(root, root.ActualTheme == ElementTheme.Dark);
        root.ActualThemeChanged += (_, _) => DesignTokens.ApplyDynamicAccentResources(root, root.ActualTheme == ElementTheme.Dark);
        return new Flyout { Content = root };
    }

    /// <summary>Fill bucket: color swatches, recent colors, the eyedropper and full color picker, and how wide a gap still closes an area.</summary>
    public static Flyout ForFill(uint color, float gapDips, Action<uint> colorChanged, Action<float> gapChanged, Action pickFromPage)
    {
        var root = new StackPanel { Spacing = 10, Width = 288 };
        DesignTokens.ApplyDynamicAccentResources(root); // before the controls load: they resolve their colors only once
        root.Children.Add(new TextBlock
        {
            Text = "Tap inside a closed area to fill it. Fills sit under your ink, and tapping a filled area again recolors it.",
            FontSize = 12,
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap,
        });

        uint current = color | 0xFF000000u;
        var currentDot = new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 14, Height = 14, StrokeThickness = 1,
            Fill = new SolidColorBrush(Colors2D.From(current)),
            Stroke = DesignTokens.SwatchRing(Application.Current.RequestedTheme == ApplicationTheme.Dark),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(SectionLabel("Color"));
        Grid.SetColumn(currentDot, 1);
        header.Children.Add(currentDot);

        var swatches = new List<(uint Color, FontIcon Check)>();
        AdvancedColorPicker.Handle? colorHandle = null;
        void Mark()
        {
            currentDot.Fill = new SolidColorBrush(Colors2D.From(current));
            foreach (var (c, check) in swatches) check.Visibility = c == current ? Visibility.Visible : Visibility.Collapsed;
            colorHandle?.Sync(current);
        }
        var palette = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, MaximumRowsOrColumns = 6, ItemWidth = 48, ItemHeight = 38 };
        foreach (uint c in FillColors)
        {
            uint col = c;
            var (b, check) = ColorSwatch(col, () => { current = col; colorChanged(col); Mark(); });
            swatches.Add((col, check));
            palette.Children.Add(b);
        }
        root.Children.Add(header);
        root.Children.Add(palette);
        Mark();

        var flyout = new Flyout();
        root.Children.Add(AdvancedColorPicker.Create(current, c => { current = c; colorChanged(c); Mark(); },
            () => { flyout.Hide(); pickFromPage(); }, out var fillColorHandle));
        colorHandle = fillColorHandle;

        root.Children.Add(LabeledSliderWithReadout("Close gaps up to", "{0:0} px", 0, 16, gapDips, 1, v => gapChanged((float)v), out _));
        root.Loaded += (_, _) => DesignTokens.ApplyDynamicAccentResources(root, root.ActualTheme == ElementTheme.Dark);
        root.ActualThemeChanged += (_, _) => DesignTokens.ApplyDynamicAccentResources(root, root.ActualTheme == ElementTheme.Dark);
        flyout.Content = root;
        return flyout;
    }

    public static Flyout ForNote(uint color, Action<uint> choose)
    {
        var root = new StackPanel { Spacing = 10, Width = 288 };
        root.Children.Add(Explain("Tap the page to put a note there, and tap a note to write in it. Use the lasso to move, resize or recolor one."));
        root.Children.Add(SectionLabel("Color"));
        var flyout = new Flyout { Content = root };
        root.Children.Add(Palette(TextContainer.NoteColors, color, c => { choose(c); flyout.Hide(); }));
        return flyout;
    }

    public static Flyout ForTape(uint color, float width, Action<uint> choose, Action<float> widthChanged, Action<bool> liftAll)
    {
        var root = new StackPanel { Spacing = 10, Width = 288 };
        DesignTokens.ApplyDynamicAccentResources(root); // before the controls load: they resolve their colors only once
        root.Children.Add(Explain("Drag over words or a drawing to cover them. Tap the tape to peek, and tap again to cover it."));
        root.Children.Add(SectionLabel("Color"));
        var flyout = new Flyout { Content = root };
        root.Children.Add(Palette(TapeStrip.Colors, color, c => { choose(c); flyout.Hide(); }));
        root.Children.Add(LabeledSliderWithReadout("Width", "{0:0}", 12, 80, width, 2, v => widthChanged((float)v), out _));
        var both = new Grid { ColumnSpacing = 8 };
        both.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        both.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var lift = new Button { Content = "Peek under all", HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(6) };
        var cover = new Button { Content = "Cover all", HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(6) };
        lift.Click += (_, _) => liftAll(true);
        cover.Click += (_, _) => liftAll(false);
        UiAnimator.AttachPressFeedback(lift);
        UiAnimator.AttachPressFeedback(cover);
        Grid.SetColumn(cover, 1);
        both.Children.Add(lift);
        both.Children.Add(cover);
        root.Children.Add(both);
        root.Loaded += (_, _) => DesignTokens.ApplyDynamicAccentResources(root, root.ActualTheme == ElementTheme.Dark);
        return flyout;
    }

    private static TextBlock Explain(string text) => new() { Text = text, FontSize = 12, Opacity = 0.78, TextWrapping = TextWrapping.Wrap };

    public static Flyout ForShapes(bool snapAngles, bool penHoldSnap, int holdMs, Action<bool, bool, int> changed, bool fillShapes = false, Action<bool>? fillChanged = null,
        LineEnds lineEnds = LineEnds.None, Action<LineEnds>? lineEndsChanged = null)
    {
        var root = new StackPanel { Spacing = 10, Width = 264 };
        DesignTokens.ApplyDynamicAccentResources(root); // before the controls load: they resolve their colors only once
        root.Children.Add(new TextBlock
        {
            Text = "Draw a shape roughly and it becomes a clean one, in the color of your pen: lines, arrows, curves, circles, polygons, stars, hearts, clouds and more.",
            FontSize = 12,
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap,
        });
        if (lineEndsChanged is not null)
        {
            root.Children.Add(SectionLabel("Line ends"));
            var row = new Grid { ColumnSpacing = 6 };
            var made = new List<ToggleButton>();
            foreach (var (value, name) in new[] { (LineEnds.None, "Plain line"), (LineEnds.End, "Arrow"), (LineEnds.Both, "Arrow on both ends") })
            {
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var path = ShapeRecognizer.LinePath(new System.Numerics.Vector2(3, 8), new System.Numerics.Vector2(45, 8), value, 1f);
                var line = new Microsoft.UI.Xaml.Shapes.Polyline { StrokeThickness = 1.75, Width = 48, Height = 16, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                foreach (var v in path) line.Points.Add(new Windows.Foundation.Point(v.X, v.Y));
                var b = new ToggleButton { Content = line, IsChecked = value == lineEnds, Height = 40, HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0), CornerRadius = new CornerRadius(8) };
                void Ink() => line.Stroke = DesignTokens.PrimaryText(b.ActualTheme == ElementTheme.Dark);
                DesignTokens.ApplySubtleToggleResources(b, dark: false); // both themes are in it; the colors are resolved once, on load
                b.Loaded += (_, _) => Ink();
                b.ActualThemeChanged += (_, _) => Ink();
                b.Click += (_, _) =>
                {
                    foreach (var o in made) o.IsChecked = ReferenceEquals(o, b);
                    lineEndsChanged(value);
                };
                ToolTipService.SetToolTip(b, name);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, name);
                UiAnimator.AttachPressFeedback(b);
                Grid.SetColumn(b, made.Count);
                made.Add(b);
                row.Children.Add(b);
            }
            root.Children.Add(row);
        }
        var angles = new ToggleSwitch { Header = "Lock angles to 0° / 45° / 90°", IsOn = snapAngles };
        var holdInPen = new ToggleSwitch { Header = "Also hold-to-snap when using Pen", IsOn = penHoldSnap };
        int delay = holdMs;
        angles.Toggled += (_, _) => changed(angles.IsOn, holdInPen.IsOn, delay);
        holdInPen.Toggled += (_, _) => changed(angles.IsOn, holdInPen.IsOn, delay);
        root.Children.Add(angles);
        root.Children.Add(holdInPen);
        root.Children.Add(LabeledSliderWithReadout("Hold delay", "{0:0} ms", 250, 1500, holdMs, 50, v =>
        {
            delay = (int)v;
            changed(angles.IsOn, holdInPen.IsOn, delay);
        }, out _));
        if (fillChanged is not null)
        {
            var fill = new ToggleSwitch { Header = "Fill closed shapes with the fill color", IsOn = fillShapes };
            fill.Toggled += (_, _) => fillChanged(fill.IsOn);
            root.Children.Add(fill);
        }
        root.Loaded += (_, _) => DesignTokens.ApplyDynamicAccentResources(root, root.ActualTheme == ElementTheme.Dark);
        root.ActualThemeChanged += (_, _) => DesignTokens.ApplyDynamicAccentResources(root, root.ActualTheme == ElementTheme.Dark);
        return new Flyout { Content = root };
    }

    /// <summary>Sensible width limits per nib (page units).</summary>
    private static (float Min, float Max) WidthRange(PenKind kind) => kind switch
    {
        PenKind.Watercolor => (4f, 40f),
        PenKind.Marker => (1.5f, 24f),
        PenKind.Brush => (0.8f, 24f),
        PenKind.Calligraphy => (1f, 16f),
        PenKind.Highlighter => (6f, 36f),
        _ => (0.4f, 14f),
    };

    private static string NibLabel(PenKind k) => k switch
    {
        PenKind.Calligraphy => "Calligraphy",
        PenKind.Watercolor => "Watercolor",
        _ => k.ToString(),
    };

    private static string NibHint(PenKind k) => k switch
    {
        PenKind.Ballpoint => "Ballpoint: even line (ignores tilt)",
        PenKind.Fountain => "Fountain: flat nib, thick and thin by direction; tilt swings the nib",
        PenKind.Pencil => "Pencil: lean it to shade with the side of the lead",
        PenKind.Brush => "Brush: press to spread the bristles, lean to lay them flat",
        PenKind.Calligraphy => "Calligraphy: crisp chisel edge; tilt or twist turns it",
        PenKind.Marker => "Marker: translucent felt tip; lean to broaden it",
        PenKind.Watercolor => "Watercolor: pale wash under your ink; press for pigment, lean to spread",
        _ => k.ToString(),
    };

    private static PenDynamics Clone(PenDynamics d, bool? pressureEnabled = null, PressureCurve? curve = null, float? minWidth = null, float? tilt = null) => new()
    {
        Curve = curve ?? d.Curve,
        PressureEnabled = pressureEnabled ?? d.PressureEnabled,
        MinWidthRatio = minWidth ?? d.MinWidthRatio,
        TiltSensitivity = tilt ?? d.TiltSensitivity,
        SpeedSensitivity = d.SpeedSensitivity,
    };

    /// <summary>The ready-made pressure curves and the graph to shape your own; moving a point turns the choice into "Custom".</summary>
    private static StackPanel CurveSection(PressureCurve curve, Action<PressureCurve> changed, out Action<PressureCurve> show)
    {
        var current = curve;
        bool syncing = false;
        var box = new ComboBox { Header = "Pressure curve", HorizontalAlignment = HorizontalAlignment.Stretch };
        box.Items.Add("Linear"); box.Items.Add("Soft (light touch)"); box.Items.Add("Firm"); box.Items.Add("Custom");
        PressureCurveEditor? editor = null;
        void Mark()
        {
            syncing = true;
            box.SelectedIndex = (int)current.Kind;
            syncing = false;
        }
        editor = new PressureCurveEditor(current, c => { current = c; Mark(); changed(c); });
        Mark();
        box.SelectionChanged += (_, _) =>
        {
            if (syncing || box.SelectedIndex < 0) return;
            var kind = (PressureCurveKind)box.SelectedIndex;
            current = kind == PressureCurveKind.Custom
                ? PressureCurveEdit.AsCustom(current)
                : PressureCurve.FromKind(kind).WithCalibration(current.InputMin, current.InputMax);
            editor.Show(current);
            changed(current);
        };
        show = c =>
        {
            current = c;
            editor.Show(c);
            Mark();
        };
        var labels = new Grid();
        labels.Children.Add(new TextBlock { Text = "Light touch", FontSize = 11, Opacity = 0.68 });
        labels.Children.Add(new TextBlock { Text = "Hard press", FontSize = 11, Opacity = 0.68, HorizontalAlignment = HorizontalAlignment.Right });
        var root = new StackPanel { Spacing = 6 };
        root.Children.Add(box);
        root.Children.Add(editor);
        root.Children.Add(labels);
        root.Children.Add(new TextBlock
        {
            Text = "Higher means a thicker line. Drag a point, press on the line to add one, double-tap a point to remove it.",
            FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap,
        });
        return root;
    }

    private static StackPanel LabeledSliderWithReadout(
        string label,
        string unitFormat,
        double min,
        double max,
        double value,
        double step,
        Action<double> changed,
        out Slider slider)
    {
        var readout = new TextBlock
        {
            Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, unitFormat, value),
            FontSize = 11.5,
            Opacity = 0.68,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        DesignTokens.SetTabularNumbers(readout);
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock { Text = label, FontSize = 12.5, Opacity = 0.90, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(readout, 1);
        header.Children.Add(readout);

        slider = new Slider { Minimum = min, Maximum = max, StepFrequency = step, Value = value, Margin = new Thickness(0, -2, 0, -4) };
        slider.ValueChanged += (_, e) =>
        {
            readout.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, unitFormat, e.NewValue);
            changed(e.NewValue);
        };

        var wrap = new StackPanel { Spacing = 1 };
        wrap.Children.Add(header);
        wrap.Children.Add(slider);
        return wrap;
    }
}
