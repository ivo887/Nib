using System.Collections.Generic;
using System.Linq;

namespace Nib.Core.Model;

public enum PointerStyle : byte
{
    /// <summary>Outline of the nib footprint at the current tilt (the original behaviour).</summary>
    Nib = 0,
    Dot = 1,
    Crosshair = 2,
    Ring = 3,
    /// <summary>No Nib-drawn pointer at all.</summary>
    None = 4,
}

/// <summary>Material behind the window chrome. Mica picks up the wallpaper tint (Windows 11).</summary>
public enum BackdropKind : byte { Mica = 0, MicaAlt = 1, Acrylic = 2, None = 3 }

/// <summary>The Windows cursor shown over the page. Automatic hides it whenever Nib draws its own pointer.</summary>
public enum SystemCursorMode : byte { Auto = 0, Cross = 1, Arrow = 2, Hidden = 3 }

/// <summary>File format for exporting pages.</summary>
public enum ExportFormat : byte { Pdf = 0, Png = 1, Svg = 2 }

public enum PointerSizeMode : byte { FollowPen = 0, Fixed = 1 }
public enum PointerColorMode : byte { PenColor = 0, Custom = 1 }

/// <summary>How the hover pointer looks while the pen (or mouse) is over the page. Applied live.</summary>
public sealed record PointerSettings
{
    public PointerStyle Style { get; init; } = PointerStyle.Nib;
    /// <summary>The ordinary Windows cursor (the cross) shown under or instead of the Nib pointer.</summary>
    public SystemCursorMode SystemCursor { get; init; } = SystemCursorMode.Auto;
    public PointerSizeMode SizeMode { get; init; } = PointerSizeMode.FollowPen;
    /// <summary>Diameter on screen in DIPs when <see cref="SizeMode"/> is Fixed.</summary>
    public float FixedSize { get; init; } = 14f;
    public PointerColorMode ColorMode { get; init; } = PointerColorMode.PenColor;
    /// <summary>ARGB, used when <see cref="ColorMode"/> is Custom.</summary>
    public uint CustomColor { get; init; } = 0xFF2B6CB0;
    /// <summary>0.1 to 1.</summary>
    public float Opacity { get; init; } = 1f;
    /// <summary>Outline thickness in DIPs.</summary>
    public float LineWidth { get; init; } = 1f;
    /// <summary>A small dot at the exact contact point, drawn on top of any style.</summary>
    public bool CenterDot { get; init; }
    /// <summary>Keep showing the pointer while the pen is touching the page. Off: it shows only while hovering.</summary>
    public bool ShowWhileDrawing { get; init; }

    public PointerSettings Sanitized() => this with
    {
        FixedSize = System.Single.IsFinite(FixedSize) ? System.Math.Clamp(FixedSize, 4f, 80f) : 14f,
        Opacity = System.Single.IsFinite(Opacity) ? System.Math.Clamp(Opacity, 0.1f, 1f) : 1f,
        LineWidth = System.Single.IsFinite(LineWidth) ? System.Math.Clamp(LineWidth, 0.5f, 4f) : 1f,
    };
}

/// <summary>Overall speed and resource footprint target.</summary>
public enum PerformanceProfile : byte
{
    /// <summary>Tuned automatically for the detected CPU and GPU (e.g. Lunar Lake 256V or Kaby Lake-R i5-8250U).</summary>
    Auto = 0,
    /// <summary>Smooth visual polish (window material, animations, full tile cache) with low-latency ink.</summary>
    Balanced = 1,
    /// <summary>Ultra-fast and ultra-light on CPU, GPU and RAM: solid chrome, animations off, lean caches, fast tessellation.</summary>
    UltraFast = 2,
    /// <summary>
    /// Richest visuals: the Glass style by default, translucent chrome on every surface, pointer lighting and spring hover
    /// motion. Ink latency, prediction and the frame pacer are the same as Balanced; only the shell spends more GPU.
    /// </summary>
    Immersive = 3,
}

/// <summary>Frame pacing &amp; power mode relative to the display refresh rate.</summary>
public enum LowLatencyMode : byte
{
    /// <summary>Standard compositor-synced pacing at 100% of display refresh rate.</summary>
    Off = 0,
    /// <summary>Oversampled pacing at 150% of display refresh rate (e.g. 90 FPS on 60 Hz, 180 FPS on 120 Hz).</summary>
    Fps150 = 1,
    /// <summary>Ultra-low latency oversampled pacing at 200% of display refresh rate (e.g. 120 FPS on 60 Hz, 240 FPS on 120 Hz).</summary>
    Fps200 = 2,
    /// <summary>Battery saver pacing at 75% of display refresh rate (e.g. 45 FPS on 60 Hz, 90 FPS on 120 Hz) with EcoQoS and lean GPU/shell budgets.</summary>
    BatterySaver75 = 3,
}

public static class LowLatencyRules
{
    public static double Multiplier(LowLatencyMode mode) => mode switch
    {
        LowLatencyMode.BatterySaver75 => 0.75,
        LowLatencyMode.Fps150 => 1.5,
        LowLatencyMode.Fps200 => 2.0,
        _ => 1.0,
    };

    public static bool IsOversampled(LowLatencyMode mode) => mode is LowLatencyMode.Fps150 or LowLatencyMode.Fps200;

    public static bool IsBatterySaver(LowLatencyMode mode) => mode == LowLatencyMode.BatterySaver75;

    public static bool UsesTimerPacing(LowLatencyMode mode) =>
        mode is LowLatencyMode.BatterySaver75 or LowLatencyMode.Fps150 or LowLatencyMode.Fps200;

    public static double NormalizeHz(double refreshHz) => double.IsFinite(refreshHz) && refreshHz > 1 ? refreshHz : 60.0;

    public static double TargetFps(double refreshHz, LowLatencyMode mode) =>
        System.Math.Clamp(NormalizeHz(refreshHz) * Multiplier(mode), 24.0, 1000.0);

    public static double FramePeriodMs(double refreshHz, LowLatencyMode mode) =>
        1000.0 / TargetFps(refreshHz, mode);

    /// <summary>
    /// When the next paced frame is due. Frame slots lie one period apart, counted from the last slot, so the time a frame takes
    /// to draw is not added to the period. Slots that were missed are skipped: no frames in a burst to catch up.
    /// </summary>
    /// <param name="last">The last slot, or 0 when there was none.</param>
    /// <param name="offSlot">When a frame was last shown outside the slots (input draws at once), or 0: the slots continue from it.</param>
    public static long NextSlot(long last, long offSlot, long now, long period)
    {
        long next = offSlot > last ? offSlot + period : last > 0 ? last + period : now + period;
        return next >= now ? next : next + (now - next + period - 1) / period * period;
    }

    public static string Describe(LowLatencyMode mode, double refreshHz)
    {
        double fps = TargetFps(refreshHz, mode);
        return mode switch
        {
            LowLatencyMode.BatterySaver75 => $"Battery saver (75% · {fps:0} FPS)",
            LowLatencyMode.Fps150 => $"Low latency (150% · {fps:0} FPS)",
            LowLatencyMode.Fps200 => $"Ultra-low latency (200% · {fps:0} FPS)",
            _ => $"Standard (100% · {NormalizeHz(refreshHz):0} Hz)",
        };
    }
}

/// <summary>Look of the window chrome (title bar, navigator, toolbar, menus). Pages and ink look the same in every style.</summary>
public enum VisualStyle : byte
{
    /// <summary>Glass under the Immersive profile, Fluent under every other profile.</summary>
    Auto = 0,
    /// <summary>The Windows 11 Fluent look: Mica or Acrylic chrome tinted by the accent and wallpaper.</summary>
    Fluent = 1,
    /// <summary>Spatial glass: floating translucent panels over a deep backdrop, bright edges, depth shadows, pointer light.</summary>
    Glass = 2,
}

/// <summary>Where Nib's accent color comes from, in every visual style.</summary>
public enum AccentSource : byte
{
    /// <summary>The Windows accent color, leaning a little toward the wallpaper (the original behavior).</summary>
    Windows = 0,
    /// <summary>The wallpaper's own main and secondary colors.</summary>
    Wallpaper = 1,
    /// <summary><see cref="AppSettings.AccentColor"/>.</summary>
    Custom = 2,
}

public static class VisualStyleRules
{
    /// <summary>
    /// The style actually shown. Glass needs translucency and GPU blur, so Ultra Fast always gets Fluent (its solid chrome
    /// is what keeps that profile light), even when Glass was picked by hand.
    /// </summary>
    public static VisualStyle Resolve(VisualStyle chosen, PerformanceProfile profile) =>
        profile == PerformanceProfile.UltraFast ? VisualStyle.Fluent
        : chosen == VisualStyle.Auto ? (profile == PerformanceProfile.Immersive ? VisualStyle.Glass : VisualStyle.Fluent)
        : chosen;
}

/// <summary>Pace of UI and canvas transitions.</summary>
public enum AnimationSpeed : byte
{
    Snappy = 0,
    Normal = 1,
    Relaxed = 2,
}

/// <summary>
/// Lightweight GPU-composited animations across panes, overlays, canvas motion and micro-interactions.
/// Automatically bypassed when <see cref="Enabled"/> is false or when <see cref="PerformanceProfile.UltraFast"/> is active.
/// </summary>
public sealed record AnimationSettings
{
    /// <summary>Master switch for all animations in Nib.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>Sidebar, page list, focus mode and settings section transitions.</summary>
    public bool PaneTransitions { get; init; } = true;
    /// <summary>Toast notifications, selection bar and floating dock fade/slide.</summary>
    public bool OverlaysAndPopups { get; init; } = true;
    /// <summary>Smooth easing for zoom buttons/shortcuts, keyboard scroll and fling inertia.</summary>
    public bool CanvasMotion { get; init; } = true;
    /// <summary>Subtle feedback on tool selection and active controls.</summary>
    public bool MicroInteractions { get; init; } = true;
    public AnimationSpeed Speed { get; init; } = AnimationSpeed.Normal;

    /// <summary>Base transition duration in milliseconds for the chosen speed.</summary>
    public int DurationMs => Speed switch
    {
        AnimationSpeed.Snappy => 120,
        AnimationSpeed.Relaxed => 250,
        _ => 175,
    };

    public bool AllowPanes(PerformanceProfile profile) => Enabled && PaneTransitions && profile != PerformanceProfile.UltraFast;
    public bool AllowOverlays(PerformanceProfile profile) => Enabled && OverlaysAndPopups && profile != PerformanceProfile.UltraFast;
    public bool AllowCanvas(PerformanceProfile profile) => Enabled && CanvasMotion && profile != PerformanceProfile.UltraFast;
    public bool AllowMicro(PerformanceProfile profile) => Enabled && MicroInteractions && profile != PerformanceProfile.UltraFast;
}

/// <summary>How the pen's tilt reaches the brushes: on/off, a dead zone for an upright pen, and axis inversion for digitizers that report it flipped.</summary>
public sealed record TiltSettings
{
    public bool Enabled { get; init; } = true;
    /// <summary>Leans smaller than this (degrees) count as upright, so a held-still pen does not jitter the nib.</summary>
    public float DeadZoneDeg { get; init; } = 4f;
    public bool InvertX { get; init; }
    public bool InvertY { get; init; }

    /// <summary>Applies the user's tilt preferences to the raw XTilt/YTilt a pen reports (degrees, -90..90).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public (float X, float Y) Apply(float x, float y)
    {
        if (!Enabled || (x == 0f && y == 0f) || !System.Single.IsFinite(x) || !System.Single.IsFinite(y)) return (0f, 0f);
        // Guard against drivers that pass raw centidegrees (±9000) directly without applying the HID exponent.
        if (System.MathF.Abs(x) > 95f || System.MathF.Abs(y) > 95f) { x *= 0.01f; y *= 0.01f; }
        x = System.Math.Clamp(x, -90f, 90f);
        y = System.Math.Clamp(y, -90f, 90f);
        if (InvertX) x = -x;
        if (InvertY) y = -y;
        float dead = System.Single.IsFinite(DeadZoneDeg) ? System.Math.Clamp(DeadZoneDeg, 0f, 30f) : 4f;
        float mag2 = x * x + y * y;
        if (mag2 <= dead * dead || mag2 < 1e-8f) return (0f, 0f);
        float mag = System.MathF.Sqrt(mag2);
        // Remove the dead zone while keeping the full 90° range reachable, without overflowing past ±90° on diagonal leans.
        float scaled = (mag - dead) * (90f / (90f - dead));
        float k = scaled / mag;
        return (System.Math.Clamp(x * k, -90f, 90f), System.Math.Clamp(y * k, -90f, 90f));
    }
}

/// <summary>The buttons the toolbar can show. Settings keeps an ordered list of these ids.</summary>
public static class ToolbarLayout
{
    public const string Separator = "|";

    /// <summary>Every id the toolbar understands. "|" may appear any number of times, the rest at most once.</summary>
    public static readonly string[] AllIds =
    {
        "pen", "pens", "add-pen", "highlighter", "eraser", "lasso", "text", "note", "shapes", "fill", "tape", "ruler", "insert",
        "undo", "redo",
        "zoom", "insert-space", "layers", "side-by-side", "page-setup", "export", "focus", "sidebar", "settings",
        "nav", "exit-focus",
        "more",
    };

    private static readonly string[] LegacyDefaultV1 =
    {
        "pens", "add-pen", Separator,
        "highlighter", "eraser", "lasso", "text", "snap", Separator,
        "undo", "redo", Separator,
        "zoom", "insert-space", Separator,
        "settings", "more",
    };

    private static readonly string[] LegacyDefaultV2 =
    {
        "pens", "add-pen", Separator,
        "highlighter", "eraser", "lasso", "text", "snap", Separator,
        "undo", "redo", Separator,
        "zoom", "insert-space", "focus", Separator,
        "settings", "more",
    };

    private static readonly string[] LegacyDefaultV3 =
    {
        "undo", "redo", Separator,
        "pens", "add-pen", "highlighter", Separator,
        "eraser", "lasso", "insert-space", Separator,
        "text", "snap", Separator,
        "more",
    };

    private static readonly string[] LegacyDefaultV5 =
    {
        "pen", Separator,
        "highlighter", Separator,
        "eraser", Separator,
        "lasso", Separator,
        "text", Separator,
        "shapes", Separator,
        "undo", "redo", Separator,
        "more",
    };

    private static readonly string[] LegacyDefaultV7 =
    {
        "pen", "highlighter", "eraser", Separator,
        "lasso", "text", "shapes", "fill", Separator,
        "undo", "redo", Separator,
        "more",
    };

    public static readonly string[] Default =
    {
        "pen", "highlighter", "eraser", Separator,
        "lasso", "text", "note", "shapes", "fill", "insert", Separator,
        "undo", "redo", Separator,
        "more",
    };

    /// <summary>
    /// Bump when a default layout revision is added; older settings files migrate cleanly once (see <see cref="Migrate"/>).
    /// Version 2 added focus mode; version 3 separated window controls; version 4 unified pen presets and Shapes;
    /// version 5 remaps legacy "snap" toggles to exclusive "shapes" so two tools never appear active at once;
    /// version 6 groups the default dock into clean ink / structure / history clusters;
    /// version 7 adds the fill bucket right after Shapes;
    /// version 8 adds sticky notes after Type text, and Insert (pictures, PDF, tape, ruler, saved elements).
    /// </summary>
    public const int CurrentVersion = 8;

    /// <summary>
    /// Brings an older toolbar up to date: untouched legacy defaults adopt the current layout, while custom
    /// toolbars preserve user customizations and remap retired "snap" toggles to exclusive "shapes".
    /// </summary>
    public static List<string> Migrate(IEnumerable<string>? items, int version)
    {
        var raw = items as IList<string> ?? items?.ToList();
        if (raw is not null && (
            (version < 8 && raw.SequenceEqual(LegacyDefaultV7)) ||
            (version < 6 && raw.SequenceEqual(LegacyDefaultV5)) ||
            (version < 4 && (raw.SequenceEqual(LegacyDefaultV3) || raw.SequenceEqual(LegacyDefaultV2) || raw.SequenceEqual(LegacyDefaultV1)))))
            return new List<string>(Default);

        var list = Normalize(raw);
        if (version < 2 && !list.Contains("focus"))
        {
            int more = list.IndexOf("more");
            list.Insert(more < 0 ? list.Count : more, "focus");
        }
        if (version < 7 && !list.Contains("fill") && list.IndexOf("shapes") is int shapes and >= 0)
            list.Insert(shapes + 1, "fill");
        if (version < 8 && list.IndexOf("text") is int text and >= 0)
        {
            if (!list.Contains("note")) list.Insert(text + 1, "note");
            if (!list.Contains("insert")) list.Insert(System.Math.Max(list.IndexOf("note"), System.Math.Max(list.IndexOf("shapes"), list.IndexOf("fill"))) + 1, "insert");
        }
        return Normalize(list);
    }

    /// <summary>
    /// The toolbar as the full-screen dock shows it: the notebook/section/page navigator first, the user's own tools, then
    /// zoom, sidebar and exit-focus buttons just before the menu (since the title bar is hidden). Nothing the user chose is dropped.
    /// </summary>
    public static List<string> ForFocus(IEnumerable<string> items)
    {
        var list = Normalize(items);
        list.RemoveAll(i => i is "nav" or "sidebar" or "exit-focus" or "focus"); // the dock has its own exit button
        // Collapse separators left doubled or dangling by the removals.
        list = Normalize(list);
        int more = list.IndexOf("more");
        if (!list.Contains("zoom"))
            list.InsertRange(more, new[] { Separator, "zoom", "sidebar", "exit-focus" });
        else
            list.InsertRange(more, new[] { Separator, "sidebar", "exit-focus" });
        list.InsertRange(0, new[] { "nav", Separator });
        return Normalize(list);
    }

    /// <summary>Drops unknown ids and duplicates, collapses repeated or edge separators, and always keeps the menu.</summary>
    public static List<string> Normalize(IEnumerable<string>? ids)
    {
        var result = new List<string>();
        var seen = new HashSet<string>();
        var known = new HashSet<string>(AllIds);
        if (ids is not null)
        {
            foreach (var rawId in ids)
            {
                string id = rawId == "snap" ? "shapes" : rawId;
                if (id == Separator)
                {
                    if (result.Count > 0 && result[^1] != Separator) result.Add(Separator);
                }
                else if (known.Contains(id) && seen.Add(id)) result.Add(id);
            }
        }
        while (result.Count > 0 && result[^1] == Separator) result.RemoveAt(result.Count - 1);
        // The "more" menu is the only way to reach everything that isn't on the bar, so it can't be removed.
        if (!seen.Contains("more")) result.Add("more");
        return result;
    }
}
