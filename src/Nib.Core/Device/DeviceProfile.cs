using System;
using System.Collections.Generic;
using System.Linq;
using Nib.Core.Model;

namespace Nib.Core.Device;

// Hardware-aware tuning. The app probes the machine once at startup (digitizer HID descriptor, CPU sets,
// SMBIOS model name, display mode, posture); everything that turns those facts into settings lives here
// as pure functions so it is unit-tested on any OS.

/// <summary>One HID usage reported by the digitizer (GetPointerDeviceProperties).</summary>
public readonly record struct HidUsage(ushort Page, ushort Id, int LogicalMin, int LogicalMax, int PhysicalMin, int PhysicalMax, uint Unit, uint UnitExponent);

/// <summary>What the pen digitizer can report, read from its HID descriptor rather than guessed from samples.</summary>
public sealed record PenCapabilities(
    string Product,
    int PressureLevels,
    bool HasTilt,
    bool HasTwist,
    bool HasEraserButton,
    bool HasBarrelButton,
    float MaxTiltDegrees)
{
    public const ushort DigitizerPage = 0x0D;
    public const ushort TipPressure = 0x30;
    public const ushort XTilt = 0x3D;
    public const ushort YTilt = 0x3E;
    public const ushort Azimuth = 0x3F;
    public const ushort Altitude = 0x40;
    public const ushort Twist = 0x41;
    public const ushort Invert = 0x3C;
    public const ushort BarrelSwitch = 0x44;
    public const ushort Eraser = 0x45;
    public const ushort SecondaryBarrelSwitch = 0x5A;

    public static PenCapabilities FromHidUsages(string product, IEnumerable<HidUsage> usages)
    {
        int levels = 0;
        bool xt = false, yt = false, az = false, alt = false, twist = false, eraser = false, barrel = false;
        float maxTilt = 0;
        foreach (var u in usages)
        {
            if (u.Page != DigitizerPage) continue;
            switch (u.Id)
            {
                case TipPressure:
                {
                    long span = (long)u.LogicalMax - u.LogicalMin + 1;
                    levels = Math.Max(levels, (int)Math.Clamp(span, 0, int.MaxValue));
                    break;
                }
                case XTilt: xt = true; maxTilt = Math.Max(maxTilt, TiltDegrees(u)); break;
                case YTilt: yt = true; maxTilt = Math.Max(maxTilt, TiltDegrees(u)); break;
                case Azimuth: az = true; break;
                case Altitude: alt = true; maxTilt = Math.Max(maxTilt, TiltDegrees(u)); break;
                case Twist: twist = true; break;
                case Invert: case Eraser: eraser = true; break;
                case BarrelSwitch: case SecondaryBarrelSwitch: barrel = true; break;
            }
        }
        bool hasTilt = (xt && yt) || (az && alt);
        return new PenCapabilities(product.Trim(), levels, hasTilt, twist, eraser, barrel, hasTilt ? maxTilt : 0f);
    }

    /// <summary>Tilt range in degrees. HID reports degrees (unit 0x14, English rotation) with an exponent,
    /// often as ±9000 × 10⁻²; when the descriptor is incomplete we fall back to the logical range.</summary>
    private static float TiltDegrees(in HidUsage u)
    {
        double phys = Math.Max(Math.Abs((long)u.PhysicalMin), Math.Abs((long)u.PhysicalMax));
        if (phys == 0)
        {
            double logi = Math.Max(Math.Abs((long)u.LogicalMin), Math.Abs((long)u.LogicalMax));
            return (float)Math.Min(90.0, logi);
        }
        int exp = (int)(u.UnitExponent & 0xF);
        if (exp >= 8) exp -= 16; // HID unit exponent is a signed nibble
        double deg = phys * Math.Pow(10, exp);
        if ((u.Unit & 0xFF) == 0x12) deg *= 180.0 / Math.PI; // SI rotation (radians)
        return (float)Math.Min(90.0, deg);
    }

    public string Describe()
    {
        var parts = new List<string>();
        parts.Add(PressureLevels > 0 ? $"{PressureLevels} pressure levels" : "no pressure");
        parts.Add(HasTilt ? (MaxTiltDegrees > 0 ? $"tilt ±{MaxTiltDegrees:0}°" : "tilt") : "no tilt");
        if (HasTwist) parts.Add("twist");
        if (HasEraserButton) parts.Add("eraser button");
        if (HasBarrelButton) parts.Add("barrel button");
        return string.Join(", ", parts);
    }
}

/// <summary>One logical processor from GetSystemCpuSetInformation. Higher efficiency class = faster core.</summary>
public readonly record struct CpuCore(uint CpuSetId, byte EfficiencyClass, bool Parked, bool Allocated);

public static class CpuTopology
{
    /// <summary>True on hybrid CPUs (e.g. Lunar Lake: 4 Lion Cove P-cores + 4 Skymont LP E-cores).</summary>
    public static bool IsHybrid(IReadOnlyList<CpuCore> cores) =>
        cores.Count > 1 && cores.Select(c => c.EfficiencyClass).Distinct().Count() > 1;

    /// <summary>
    /// CPU set ids of the fastest core class, for the ink thread while the pen is near the screen.
    /// Empty when the CPU is not hybrid (no preference needed) or when no fast core is usable
    /// (all allocated to other processes), so the scheduler stays free to choose.
    /// </summary>
    public static uint[] PerformanceCores(IReadOnlyList<CpuCore> cores)
    {
        if (!IsHybrid(cores)) return Array.Empty<uint>();
        byte top = cores.Max(c => c.EfficiencyClass);
        var ids = cores.Where(c => c.EfficiencyClass == top && !c.Allocated).Select(c => c.CpuSetId).ToArray();
        return ids;
    }

    public static string Describe(IReadOnlyList<CpuCore> cores)
    {
        if (cores.Count == 0) return "unknown";
        if (!IsHybrid(cores)) return $"{cores.Count} logical processors";
        byte top = cores.Max(c => c.EfficiencyClass);
        int p = cores.Count(c => c.EfficiencyClass == top);
        return $"{p} performance + {cores.Count - p} efficiency logical processors";
    }
}

/// <summary>A machine Nib has specific knowledge about (matched on the SMBIOS model strings).</summary>
public sealed record KnownDevice(string Name, bool OledPanel, string PenNote);

public static class KnownDevices
{
    /// <summary>
    /// Lenovo consumer machines report the model name (e.g. "Yoga 7 2-in-1 14ILL10") in SMBIOS
    /// SystemFamily or SystemVersion and the machine type (e.g. "83JQ") at the start of SystemProductName.
    /// </summary>
    public static KnownDevice? Match(string? family, string? productName, string? version)
    {
        string all = $"{family} | {version} | {productName}";
        bool machineType83JQ = productName?.Trim().StartsWith("83JQ", StringComparison.OrdinalIgnoreCase) == true;
        if (machineType83JQ || all.Contains("14ILL10", StringComparison.OrdinalIgnoreCase))
            return new KnownDevice(
                "Lenovo Yoga 7 2-in-1 14\" Gen 10 (14ILL10)",
                OledPanel: true, // every 14ILL10 panel option is OLED (WUXGA 60 Hz or 2.8K 120 Hz)
                PenNote: "Lenovo Yoga Pen / Digital Pen (MPP 2.0, 4096 levels)");
        return null;
    }
}

/// <summary>Hardware CPU/iGPU tier used to tune worker parallelism, tile budgets and compositing.</summary>
public enum CpuArchitectureTier : byte
{
    Generic = 0,
    /// <summary>Intel Core Ultra 200V (Lunar Lake, e.g. Core Ultra 7 256V): 4 Lion Cove P-cores + 4 Skymont LP E-cores, Arc Xe2.</summary>
    LunarLake = 1,
    /// <summary>Intel 6th–8th Gen 15 W ULV (Kaby Lake-R, e.g. Core i5-8250U): 4C/8T 15 W TDP, UHD 620 iGPU.</summary>
    KabyLakeUlv = 2,
}

public static class CpuClassifier
{
    /// <summary>Identifies target CPU architectures from the processor brand string and core topology.</summary>
    public static CpuArchitectureTier Classify(string? cpuName, IReadOnlyList<CpuCore> cores)
    {
        string name = cpuName ?? "";
        // Lunar Lake: Core Ultra 5/7/9 2xxV (e.g. "Intel(R) Core(TM) Ultra 7 256V", 258V, 266V, 268V, 288V).
        if (name.Contains("256V", StringComparison.OrdinalIgnoreCase)
            || name.Contains("258V", StringComparison.OrdinalIgnoreCase)
            || name.Contains("266V", StringComparison.OrdinalIgnoreCase)
            || name.Contains("268V", StringComparison.OrdinalIgnoreCase)
            || name.Contains("288V", StringComparison.OrdinalIgnoreCase)
            || name.Contains("226V", StringComparison.OrdinalIgnoreCase)
            || name.Contains("228V", StringComparison.OrdinalIgnoreCase)
            || name.Contains("236V", StringComparison.OrdinalIgnoreCase)
            || name.Contains("238V", StringComparison.OrdinalIgnoreCase)
            || (name.Contains("Ultra", StringComparison.OrdinalIgnoreCase) && HasModelSuffix(name, 'V') && CpuTopology.IsHybrid(cores)))
        {
            return CpuArchitectureTier.LunarLake;
        }
        // Kaby Lake-R / Whiskey Lake / Skylake / Kaby Lake 15 W ULV (e.g. "Intel(R) Core(TM) i5-8250U").
        if (name.Contains("8250U", StringComparison.OrdinalIgnoreCase)
            || name.Contains("8350U", StringComparison.OrdinalIgnoreCase)
            || name.Contains("8550U", StringComparison.OrdinalIgnoreCase)
            || name.Contains("8650U", StringComparison.OrdinalIgnoreCase)
            || name.Contains("8265U", StringComparison.OrdinalIgnoreCase)
            || name.Contains("8565U", StringComparison.OrdinalIgnoreCase)
            || name.Contains("8130U", StringComparison.OrdinalIgnoreCase)
            || name.Contains("7200U", StringComparison.OrdinalIgnoreCase)
            || name.Contains("7500U", StringComparison.OrdinalIgnoreCase)
            || name.Contains("6200U", StringComparison.OrdinalIgnoreCase)
            || (name.Contains("Core(TM)", StringComparison.OrdinalIgnoreCase)
                && (name.Contains("-8", StringComparison.OrdinalIgnoreCase) || name.Contains("-7", StringComparison.OrdinalIgnoreCase))
                && HasModelSuffix(name, 'U')))
        {
            return CpuArchitectureTier.KabyLakeUlv;
        }
        return CpuArchitectureTier.Generic;
    }

    /// <summary>Matches a CPU model token ending with <paramref name="suffix"/> after digits (e.g. "256V" or "7600U" inside "i7-7600U CPU @ 2.80GHz").</summary>
    private static bool HasModelSuffix(string name, char suffix)
    {
        char upper = char.ToUpperInvariant(suffix);
        for (int i = 1; i < name.Length; i++)
        {
            if (char.ToUpperInvariant(name[i]) == upper
                && char.IsDigit(name[i - 1])
                && (i + 1 == name.Length || !char.IsLetterOrDigit(name[i + 1])))
                return true;
        }
        return false;
    }

    public static string ShortName(string? cpuName)
    {
        if (string.IsNullOrWhiteSpace(cpuName)) return "";
        return cpuName
            .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("CPU ", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
    }
}

/// <summary>
/// Concrete runtime resource &amp; latency parameters derived from the detected hardware and the user's
/// <see cref="PerformanceProfile"/>. Applied live to the ink engine, renderer, tile cache and shell chrome.
/// </summary>
public sealed record HardwareTuning(
    CpuArchitectureTier Tier,
    PerformanceProfile Profile,
    int WorkerParallelism,
    float TileFineBudgetMs,
    float TileBudgetScale,
    int TilePoolCap,
    int TileTrimAgeFrames,
    int PageCacheSize,
    int PreloadRadius,
    int MaxPreloadStrokes,
    float FlatteningTolerance,
    int MaxCachedStrokeRuns,
    bool AllowCompositorBoost,
    bool PinToPerformanceCores,
    bool SkipPaperShadow,
    bool SimplePointerHalo,
    bool ForceSolidBackdrop,
    bool TrimOnMinimize,
    string Summary,
    bool SkipWallpaperSampling = false,
    bool DisableSearchGlow = false,
    bool SolidOverlays = false,
    int MinimapThrottleMs = 0);

/// <summary>Everything the app learned about the machine at startup.</summary>
public sealed record DeviceSnapshot(
    string ModelName,
    KnownDevice? Known,
    PenCapabilities? Pen,
    IReadOnlyList<CpuCore> Cores,
    double RefreshHz,
    int DisplayWidthPx,
    int DisplayHeightPx,
    bool SlateMode,
    bool OnBattery,
    bool BatterySaver,
    string CpuName = "")
{
    public static DeviceSnapshot Unknown { get; } = new("Unknown PC", null, null, Array.Empty<CpuCore>(), 60, 1920, 1080, false, false, false, "");

    public CpuArchitectureTier CpuTier => CpuClassifier.Classify(CpuName, Cores);
}

public static class DeviceTuner
{
    /// <summary>Software latency budget assumed for input processing + rendering (see PerfTargets).</summary>
    public const float ProcessingBudgetMs = 4f;
    /// <summary>Lag we accept after prediction. Predicting further hides more lag but overshoots at corners.</summary>
    public const float ResidualTargetMs = 8f;
    public const float MaxPredictionMs = 15f;

    /// <summary>
    /// Prediction horizon for a refresh rate and low-latency mode: the display pipeline costs about
    /// budget + (1 + 0.5 / multiplier) refresh periods; predict away everything above the residual target,
    /// but never more than 15 ms. At 100%: 60 Hz → 15 ms, 90 Hz → 13 ms, 120 Hz → 9 ms, 144 Hz → 6 ms.
    /// </summary>
    public static float AutoPredictionMs(double refreshHz, LowLatencyMode mode)
    {
        if (!(refreshHz > 1) || !double.IsFinite(refreshHz)) refreshHz = 60;
        double mult = LowLatencyRules.Multiplier(mode);
        double pipeline = ProcessingBudgetMs + (1.0 + 0.5 / mult) * 1000.0 / refreshHz;
        return (float)Math.Round(Math.Clamp(pipeline - ResidualTargetMs, 0, MaxPredictionMs), MidpointRounding.AwayFromZero);
    }

    public static float AutoPredictionMs(double refreshHz) => AutoPredictionMs(refreshHz, LowLatencyMode.Off);

    /// <summary>Prediction actually used: automatic from the refresh rate, or the user's fixed value.</summary>
    public static float EffectivePredictionMs(AppSettings s, double refreshHz) =>
        s.AutoPrediction || !float.IsFinite(s.PredictionMs) ? AutoPredictionMs(refreshHz, s.LowLatencyMode) : Math.Clamp(s.PredictionMs, 0, 30);

    /// <summary>Toolbar button size: touch-sized when the convertible is folded into a tablet.</summary>
    public static double ToolbarButtonSize(bool slateMode) => slateMode ? 48 : 40;

    /// <summary>
    /// Computes the live runtime budgets for the detected CPU/GPU and the user's chosen <see cref="PerformanceProfile"/>.
    /// Keeps pen-to-pixel latency ultra-low on every machine while tailoring background threads, VRAM tiles,
    /// tessellation detail and backdrop compositing to the actual silicon (Lunar Lake 256V, Kaby Lake-R i5-8250U, etc.).
    /// </summary>
    public static HardwareTuning ComputeTuning(DeviceSnapshot d, AppSettings s)
    {
        var tuning = ComputeProfileTuning(d, s);
        if (!LowLatencyRules.IsBatterySaver(s.LowLatencyMode)) return tuning;
        return tuning with
        {
            WorkerParallelism = Math.Min(tuning.WorkerParallelism, 2),
            TileFineBudgetMs = MathF.Min(tuning.TileFineBudgetMs, 2.5f),
            TileBudgetScale = MathF.Min(tuning.TileBudgetScale, 0.55f),
            TilePoolCap = Math.Min(tuning.TilePoolCap, 20),
            TileTrimAgeFrames = Math.Min(tuning.TileTrimAgeFrames, 12),
            PageCacheSize = Math.Min(tuning.PageCacheSize, 3),
            PreloadRadius = Math.Min(tuning.PreloadRadius, 1),
            MaxPreloadStrokes = Math.Min(tuning.MaxPreloadStrokes, 8_000),
            FlatteningTolerance = MathF.Max(tuning.FlatteningTolerance, 0.09f),
            MaxCachedStrokeRuns = Math.Min(tuning.MaxCachedStrokeRuns, 3_000),
            AllowCompositorBoost = false,
            PinToPerformanceCores = false,
            SkipPaperShadow = true,
            SimplePointerHalo = true,
            ForceSolidBackdrop = true,
            TrimOnMinimize = true,
            SkipWallpaperSampling = true,
            DisableSearchGlow = true,
            SolidOverlays = true,
            MinimapThrottleMs = Math.Max(tuning.MinimapThrottleMs, 66),
            Summary = tuning.Summary + " + Battery saver (75% FPS, EcoQoS, no DRR boost, lean GPU/cache)",
        };
    }

    private static HardwareTuning ComputeProfileTuning(DeviceSnapshot d, AppSettings s)
    {
        var tier = d.CpuTier;
        var profile = s.PerformanceProfile;
        bool hybrid = CpuTopology.IsHybrid(d.Cores);
        int logical = d.Cores.Count > 0 ? d.Cores.Count : 4;

        if (profile == PerformanceProfile.UltraFast)
        {
            int workers = tier == CpuArchitectureTier.KabyLakeUlv ? 2 : Math.Clamp(logical / 2, 2, 4);
            return new HardwareTuning(
                Tier: tier,
                Profile: profile,
                WorkerParallelism: workers,
                TileFineBudgetMs: 2.5f,
                TileBudgetScale: 0.45f,
                TilePoolCap: 16,
                TileTrimAgeFrames: 6,
                PageCacheSize: 2,
                PreloadRadius: 1,
                MaxPreloadStrokes: 5_000,
                FlatteningTolerance: 0.14f,
                MaxCachedStrokeRuns: 2_000,
                AllowCompositorBoost: tier != CpuArchitectureTier.KabyLakeUlv && d.RefreshHz >= 60,
                PinToPerformanceCores: hybrid,
                SkipPaperShadow: true,
                SimplePointerHalo: true,
                ForceSolidBackdrop: true,
                TrimOnMinimize: true,
                Summary: "Ultra Fast (solid chrome & overlays, animations off, no wallpaper decode, throttled minimap, lean cache)",
                SkipWallpaperSampling: true,
                DisableSearchGlow: true,
                SolidOverlays: true,
                MinimapThrottleMs: 66);
        }

        if (profile == PerformanceProfile.Auto && tier == CpuArchitectureTier.LunarLake)
        {
            // Core Ultra 7 256V (Lunar Lake): 4 Lion Cove P-cores + 4 Skymont LP E-cores, Arc 140V Xe2 iGPU.
            // Pin ink to the 4 P-cores while writing; cap background geometry prep to 4 threads to avoid waking LP E-cores.
            bool saver = d.BatterySaver;
            return new HardwareTuning(
                Tier: tier,
                Profile: profile,
                WorkerParallelism: saver ? 2 : 4,
                TileFineBudgetMs: 4.0f,
                TileBudgetScale: saver ? 0.75f : 1.0f,
                TilePoolCap: saver ? 32 : 48,
                TileTrimAgeFrames: 30,
                PageCacheSize: saver ? 4 : 6,
                PreloadRadius: saver ? 1 : 2,
                MaxPreloadStrokes: 30_000,
                FlatteningTolerance: 0.05f,
                MaxCachedStrokeRuns: 6_000,
                AllowCompositorBoost: true,
                PinToPerformanceCores: hybrid,
                SkipPaperShadow: false,
                SimplePointerHalo: false,
                ForceSolidBackdrop: false,
                TrimOnMinimize: true,
                Summary: "Auto — Intel Lunar Lake (4 P-core ink pin, 4 workers, DRR boost, Xe2 tile budget)",
                SkipWallpaperSampling: saver,
                DisableSearchGlow: saver,
                SolidOverlays: saver,
                MinimapThrottleMs: saver ? 33 : 0);
        }

        if (profile == PerformanceProfile.Auto && tier == CpuArchitectureTier.KabyLakeUlv)
        {
            // Core i5-8250U (Kaby Lake-R, 4C/8T 15 W TDP, Intel UHD 620 iGPU):
            // Keep background parallelism at 2 so 15 W PL1 never throttles the ink thread; tighten UHD 620 tile & tessellation budgets.
            bool saveGpu = d.OnBattery || d.BatterySaver;
            return new HardwareTuning(
                Tier: tier,
                Profile: profile,
                WorkerParallelism: 2,
                TileFineBudgetMs: 3.0f,
                TileBudgetScale: saveGpu ? 0.55f : 0.65f,
                TilePoolCap: 24,
                TileTrimAgeFrames: 15,
                PageCacheSize: saveGpu ? 3 : 4,
                PreloadRadius: 1,
                MaxPreloadStrokes: 12_000,
                FlatteningTolerance: 0.08f,
                MaxCachedStrokeRuns: 3_500,
                AllowCompositorBoost: false,
                PinToPerformanceCores: false,
                SkipPaperShadow: saveGpu,
                SimplePointerHalo: false,
                ForceSolidBackdrop: d.BatterySaver,
                TrimOnMinimize: true,
                Summary: "Auto — Intel 15 W ULV / UHD 620 (2 workers, thermal-safe 60 Hz pacing, lean tile cache)",
                SkipWallpaperSampling: d.BatterySaver,
                DisableSearchGlow: saveGpu,
                SolidOverlays: d.BatterySaver,
                MinimapThrottleMs: saveGpu ? 50 : 33);
        }

        if (profile == PerformanceProfile.Immersive)
        {
            // Balanced's ink and cache budgets, but the shell keeps every translucent surface, the wallpaper tint and
            // the minimap at full rate even on battery saver: the person chose visuals over the last few percent of GPU.
            // Ink latency is untouched (same prediction, P-core pin and compositor boost as Balanced).
            int immersiveWorkers = tier == CpuArchitectureTier.KabyLakeUlv ? 2 : Math.Clamp(logical / 2, 2, 4);
            bool ulv = tier == CpuArchitectureTier.KabyLakeUlv;
            return new HardwareTuning(
                Tier: tier,
                Profile: profile,
                WorkerParallelism: immersiveWorkers,
                TileFineBudgetMs: ulv ? 3.2f : 4.0f,
                TileBudgetScale: ulv ? 0.75f : 1.0f,
                TilePoolCap: ulv ? 32 : 48,
                TileTrimAgeFrames: 30,
                PageCacheSize: ulv ? 4 : 6,
                PreloadRadius: ulv ? 1 : 2,
                MaxPreloadStrokes: 30_000,
                FlatteningTolerance: ulv ? 0.07f : 0.05f,
                MaxCachedStrokeRuns: ulv ? 4_000 : 6_000,
                AllowCompositorBoost: !ulv,
                PinToPerformanceCores: hybrid,
                SkipPaperShadow: false,
                SimplePointerHalo: false,
                ForceSolidBackdrop: false,
                TrimOnMinimize: true,
                Summary: $"Immersive ({immersiveWorkers} workers, glass chrome, pointer light & spring motion, ink latency as Balanced)",
                SkipWallpaperSampling: false,
                DisableSearchGlow: false,
                SolidOverlays: false,
                MinimapThrottleMs: 0);
        }

        // Balanced (or Auto on a generic PC).
        int balancedWorkers = tier == CpuArchitectureTier.KabyLakeUlv ? 2 : Math.Clamp(logical / 2, 2, 4);
        return new HardwareTuning(
            Tier: tier,
            Profile: profile,
            WorkerParallelism: balancedWorkers,
            TileFineBudgetMs: tier == CpuArchitectureTier.KabyLakeUlv ? 3.2f : 4.0f,
            TileBudgetScale: tier == CpuArchitectureTier.KabyLakeUlv ? 0.75f : 1.0f,
            TilePoolCap: tier == CpuArchitectureTier.KabyLakeUlv ? 32 : 48,
            TileTrimAgeFrames: 30,
            PageCacheSize: tier == CpuArchitectureTier.KabyLakeUlv ? 4 : 6,
            PreloadRadius: tier == CpuArchitectureTier.KabyLakeUlv ? 1 : 2,
            MaxPreloadStrokes: 30_000,
            FlatteningTolerance: tier == CpuArchitectureTier.KabyLakeUlv ? 0.07f : 0.05f,
            MaxCachedStrokeRuns: tier == CpuArchitectureTier.KabyLakeUlv ? 4_000 : 6_000,
            AllowCompositorBoost: tier != CpuArchitectureTier.KabyLakeUlv,
            PinToPerformanceCores: hybrid,
            SkipPaperShadow: false,
            SimplePointerHalo: false,
            ForceSolidBackdrop: false,
            TrimOnMinimize: true,
            Summary: profile == PerformanceProfile.Balanced
                ? $"Balanced ({balancedWorkers} workers, full visual quality)"
                : $"Auto ({balancedWorkers} workers)",
            SkipWallpaperSampling: false,
            DisableSearchGlow: false,
            SolidOverlays: false,
            MinimapThrottleMs: 0);
    }

    /// <summary>
    /// Defaults chosen once, when Nib runs for the first time on this machine (no settings file yet).
    /// Later the user's own choices always win.
    /// </summary>
    public static void ApplyFirstRunDefaults(AppSettings s, DeviceSnapshot d)
    {
        // A pen whose second side button (or tail) already erases gets lasso on the barrel button,
        // so both tools are one click away without touching the toolbar.
        if (d.Pen is { HasEraserButton: true }) s.BarrelButton = BarrelButtonAction.Lasso;
        // OLED: dark pages with truly black paper switch pixels off (less power, no grey glow).
        if (d.Known is { OledPanel: true }) s.OledBlackPages = true;
        // Older 15 W ULV iGPUs (e.g. i5-8250U / UHD 620) stay noticeably snappier with solid chrome and snappy animations.
        if (d.CpuTier == CpuArchitectureTier.KabyLakeUlv)
        {
            s.Backdrop = BackdropKind.None;
            s.Animations = s.Animations with { Speed = AnimationSpeed.Snappy };
        }
        s.AutoPrediction = true;
        s.PerformanceModeWhileWriting = true;
    }

    /// <summary>One line per fact, for the Settings "This device" section and the debug overlay.</summary>
    public static IReadOnlyList<string> Describe(DeviceSnapshot d, AppSettings s)
    {
        var tuning = ComputeTuning(d, s);
        string cpuBrand = CpuClassifier.ShortName(d.CpuName);
        string cpuLine = string.IsNullOrEmpty(cpuBrand)
            ? "CPU: " + CpuTopology.Describe(d.Cores)
            : $"CPU: {cpuBrand} ({CpuTopology.Describe(d.Cores)})";
        var lines = new List<string>
        {
            d.Known?.Name ?? d.ModelName,
            $"Display: {d.DisplayWidthPx}×{d.DisplayHeightPx}, {d.RefreshHz:0} Hz{(d.Known?.OledPanel == true ? ", OLED" : "")}",
            "Pen: " + (d.Pen is null ? "none detected" : $"{(d.Pen.Product.Length > 0 ? d.Pen.Product + ", " : "")}{d.Pen.Describe()}"),
            cpuLine,
            "Tuning: " + tuning.Summary,
            "Frame pacing: " + LowLatencyRules.Describe(s.LowLatencyMode, d.RefreshHz),
            $"Stroke prediction: {EffectivePredictionMs(s, d.RefreshHz):0} ms{(s.AutoPrediction ? " (automatic)" : "")}",
        };
        if (d.OnBattery) lines.Add(d.BatterySaver ? "On battery, battery saver on" : "On battery");
        return lines;
    }
}
