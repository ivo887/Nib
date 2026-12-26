using System.Collections.Generic;
using Nib.Core.Ink;
using Nib.Core.Layout;

namespace Nib.Core.Model;

public enum BarrelButtonAction : byte { Eraser = 0, Lasso = 1, RightClick = 2, None = 3 }
public enum EraserMode : byte { Stroke = 0, Pixel = 1 }
public enum ThemeMode : byte { System = 0, Light = 1, Dark = 2 }

/// <summary>
/// User settings. Defaults are chosen so most people never open the settings page.
/// Stored as JSON (source-generated serializer, AOT safe) in the app's local data folder.
/// </summary>
public sealed class AppSettings
{
    public List<PenPreset> Pens { get; set; } = new(PenPreset.DefaultFavorites());
    public PenPreset Highlighter { get; set; } = PenPreset.DefaultHighlighter();
    public int ActivePen { get; set; }

    // Pen & touch
    public bool TouchDraws { get; set; }
    public BarrelButtonAction BarrelButton { get; set; } = BarrelButtonAction.Eraser;
    public EraserMode EraserMode { get; set; } = EraserMode.Stroke;
    /// <summary>Eraser diameter on screen, DIPs (constant regardless of zoom).</summary>
    public float EraserSize { get; set; } = 14f;
    /// <summary>How far ahead the stroke is predicted, ms. 0 disables prediction. Used when <see cref="AutoPrediction"/> is off.</summary>
    public float PredictionMs { get; set; } = 15f;
    /// <summary>Choose the prediction horizon from the display's current refresh rate (60 Hz → 15 ms, 120 Hz → 9 ms).</summary>
    public bool AutoPrediction { get; set; } = true;
    /// <summary>
    /// While the pen is near the screen: ask Windows for the panel's high refresh rate (displays with
    /// Dynamic refresh rate) and keep the ink thread on performance cores (hybrid CPUs such as Lunar Lake).
    /// </summary>
    public bool PerformanceModeWhileWriting { get; set; } = true;
    /// <summary>Overall speed and resource budget: Auto (hardware-tuned), Balanced, or UltraFast (lowest CPU/GPU/RAM).</summary>
    public PerformanceProfile PerformanceProfile { get; set; } = PerformanceProfile.Auto;
    /// <summary>Lower-latency frame pacing mode: Off (100% display Hz), Fps150 (150%), or Fps200 (200%).</summary>
    public LowLatencyMode LowLatencyMode { get; set; } = LowLatencyMode.Off;
    /// <summary>
    /// Show whole pictures only. Off lets the modes above the refresh rate reach their frame rate: new pictures appear mid-refresh, so
    /// fast motion can show a tear line. No effect at or below the refresh rate.
    /// </summary>
    public bool VerticalSync { get; set; }
    public AntiAliasing AntiAliasing { get; set; }
    /// <summary>The last mix of performance options that was no preset: what Settings > Performance > Custom brings back.</summary>
    public PerformanceOptions? CustomPerformance { get; set; }

    /// <summary>Palm rejection: touch is ignored while the pen is near and for this long after it leaves (ms).</summary>
    public int PalmRejectionMs { get; set; } = 450;
    /// <summary>Touch contacts wider or taller than this (DIPs) are treated as a palm.</summary>
    public float PalmSizeDips { get; set; } = 34f;
    public bool TwoFingerTapUndo { get; set; } = true;
    public bool ThreeFingerTapRedo { get; set; } = true;

    /// <summary>Hold the pen still at the end of a stroke and it snaps to a line, circle, ellipse, triangle or rectangle.</summary>
    public bool ShapeSnap { get; set; } = true;
    /// <summary>How long the pen must rest before it snaps (ms).</summary>
    public int ShapeSnapHoldMs { get; set; } = 600;
    /// <summary>Snapped lines and rectangles lock to horizontal, vertical and 45 degrees when close.</summary>
    public bool SnapLineAngles { get; set; } = true;

    /// <summary>Fill bucket color (opaque ARGB). Fills paint underneath the ink.</summary>
    public uint FillColor { get; set; } = 0xFFFFE08A;
    /// <summary>Gaps up to about this wide (screen DIPs) still count as closed for the fill bucket.</summary>
    public float FillGapDips { get; set; } = 4f;
    /// <summary>Closed shapes snapped by the Shapes tool are also filled with <see cref="FillColor"/>.</summary>
    public bool FillShapes { get; set; }
    /// <summary>Arrow heads on straight lines of the Shapes tool.</summary>
    public Nib.Core.Ink.LineEnds LineEnds { get; set; }
    /// <summary>Paper of the next sticky note.</summary>
    public uint NoteColor { get; set; } = 0xFFFFF1A6;
    /// <summary>Color and width (page units) of the next strip of tape.</summary>
    public uint TapeColor { get; set; } = 0xFFFFE08A;
    public float TapeWidth { get; set; } = 28f;
    /// <summary>Custom colors picked recently (color picker or eyedropper), newest first; shared by every tool.</summary>
    public List<uint> RecentColors { get; set; } = new();

    // Saving and exporting
    /// <summary>Format used by the Export commands.</summary>
    public ExportFormat ExportFormat { get; set; } = ExportFormat.Pdf;
    /// <summary>Resolution for PNG export (dots per inch).</summary>
    public int PngDpi { get; set; } = 150;
    /// <summary>Paper patterns (lines, grids) are included in exports.</summary>
    public bool ExportBackground { get; set; } = true;
    /// <summary>When true every export asks where to save; when false it goes to <see cref="ExportFolder"/>.</summary>
    public bool AskExportLocation { get; set; } = true;
    /// <summary>Default export folder; null uses the Documents folder.</summary>
    public string? ExportFolder { get; set; }

    /// <summary>Read handwriting in the background, on this computer, so that the search finds it.</summary>
    public bool ReadHandwriting { get; set; } = true;
    /// <summary>Name of the installed Windows recognizer to read with; null follows the language of Windows.</summary>
    public string? HandwritingLanguage { get; set; }

    // Backups and the recycle bin
    /// <summary>Save a backup of every notebook once a day while Nib is used.</summary>
    public bool AutoBackup { get; set; } = true;
    /// <summary>How many automatic backups to keep; older ones are deleted.</summary>
    public int AutoBackupKeep { get; set; } = 7;
    /// <summary>Where automatic backups go; null uses the "backups" folder next to the notebooks.</summary>
    public string? AutoBackupFolder { get; set; }
    /// <summary>Things in the recycle bin for longer than this many days are deleted for good; 0 keeps them forever.</summary>
    public int RecycleBinDays { get; set; } = 60;

    /// <summary>Pen tilt: on/off, dead zone and axis inversion.</summary>
    public TiltSettings Tilt { get; set; } = new();

    /// <summary>Hover pointer: style, size, color.</summary>
    public PointerSettings Pointer { get; set; } = new();

    /// <summary>Toolbar buttons, in order ("|" is a divider). See <see cref="ToolbarLayout"/>.</summary>
    public List<string> ToolbarItems { get; set; } = new(ToolbarLayout.Default);
    /// <summary>Which defaults the toolbar list has been migrated to (see <see cref="ToolbarLayout.Migrate"/>).</summary>
    public int ToolbarVersion { get; set; }
    /// <summary>Toolbar button size in DIPs; 0 picks it automatically (larger in tablet posture).</summary>
    public int ToolbarButtonSize { get; set; }

    // Layout & panels
    public DockSide ToolbarDock { get; set; } = DockSide.Top;
    public bool SidebarOnRight { get; set; }
    public bool SidebarCollapsed { get; set; }
    /// <summary>The layers panel beside the page is open.</summary>
    public bool LayersOpen { get; set; }
    /// <summary>Single collapsible tree navigator state (overlay by default so opening never reflows the canvas).</summary>
    public bool NavigatorOpen { get; set; }
    /// <summary>When true (and window >= 900 DIPs), pins the navigator beside the canvas instead of overlaying it.</summary>
    public bool NavigatorPinned { get; set; }
    /// <summary>The page list shows a small picture of every page.</summary>
    public bool PageThumbnails { get; set; }
    /// <summary>Share of the width the left page gets when two pages are side by side.</summary>
    public double SplitRatio { get; set; } = 0.5;
    /// <summary>Optional horizontal section tab bar above the canvas (off by default).</summary>
    public bool ShowSectionTabs { get; set; }
    /// <summary>Compact page boundary & viewport minimap overlay when the page is zoomed or larger than the viewport.</summary>
    public bool ShowMinimap { get; set; } = true;
    public List<long> CollapsedNotebooks { get; set; } = new();
    public List<long> CollapsedSections { get; set; } = new();
    /// <summary>Legacy: kept for older settings files.</summary>
    public bool RailCompact { get; set; }
    /// <summary>Legacy: kept for older settings files.</summary>
    public bool PagesHidden { get; set; }

    // Appearance
    public ThemeMode Theme { get; set; } = ThemeMode.System;
    /// <summary>Chrome style. Auto shows Glass under the Immersive profile and Fluent otherwise (see <see cref="VisualStyleRules"/>).</summary>
    public VisualStyle Style { get; set; } = VisualStyle.Auto;
    /// <summary>Where the accent color comes from in every visual style: Windows' accent, the wallpaper, or <see cref="AccentColor"/>.</summary>
    public AccentSource AccentSource { get; set; } = AccentSource.Windows;
    /// <summary>The custom accent (opaque ARGB) used when <see cref="AccentSource"/> is Custom.</summary>
    public uint? AccentColor { get; set; }
    /// <summary>Window material: Mica (default), Mica Alt, Acrylic, or a plain solid color.</summary>
    public BackdropKind Backdrop { get; set; } = BackdropKind.Mica;
    /// <summary>In dark theme, show pages inverted (dark paper, light ink). Exports keep real colors.</summary>
    public bool InvertPagesInDarkTheme { get; set; } = true;
    /// <summary>Dark pages use pure black paper, so OLED pixels switch off (less power, no grey glow).</summary>
    public bool OledBlackPages { get; set; }
    /// <summary>Lightweight GPU-composited UI and canvas animations, with per-category toggles.</summary>
    public AnimationSettings Animations { get; set; } = new();

    // Pages
    public PageDefaults Defaults { get; set; } = PageDefaults.AppDefaults;

    /// <summary>Keyboard shortcut overrides: action id → gesture ("Ctrl+Shift+N").</summary>
    public Dictionary<string, string> KeyMap { get; set; } = new();

    public PlacementStore Placement { get; set; } = new();
    public long? LastPageId { get; set; }

    /// <summary>Developer overlay (frame time, ink latency, UI stalls). Toggle: Ctrl+Alt+Shift+F12.</summary>
    public bool DebugOverlay { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public PenPreset ActivePenPreset => Pens.Count == 0 ? PenPreset.DefaultFavorites()[0] : Pens[System.Math.Clamp(ActivePen, 0, Pens.Count - 1)];
}
