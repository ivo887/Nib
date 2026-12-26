using System;
using System.Text.Json.Serialization;

namespace Nib.Core.Model;

/// <summary>One choice that sets every performance option. It is not saved: it follows from the options themselves.</summary>
public enum PerformancePreset : byte
{
    /// <summary>What Nib picks for the detected hardware, at the display's own rate.</summary>
    Automatic = 0,
    /// <summary>The same drawing quality, with ink frames prepared at twice the display's rate.</summary>
    FastestInk = 1,
    /// <summary>The least CPU and GPU use: fewer frames, plain surfaces, no animations.</summary>
    SaveBattery = 2,
    /// <summary>Every translucent surface and animation.</summary>
    RichestVisuals = 3,
    /// <summary>The options were changed one by one.</summary>
    Custom = 255,
}

/// <summary>How smooth the edges of ink are drawn on screen. Exports are not affected.</summary>
public enum AntiAliasing : byte
{
    /// <summary>Direct2D's own edge smoothing.</summary>
    Standard = 0,
    /// <summary>Hard pixel edges.</summary>
    Off = 1,
    /// <summary>Supersampling: finished ink is drawn at twice the size in each direction and scaled down.</summary>
    Samples4 = 2,
    /// <summary>The same at four times the size.</summary>
    Samples16 = 3,
}

public static class AntiAliasingRules
{
    /// <summary>The levels in the order Settings shows them.</summary>
    public static readonly AntiAliasing[] All = { AntiAliasing.Off, AntiAliasing.Standard, AntiAliasing.Samples4, AntiAliasing.Samples16 };

    /// <summary>How much larger finished ink is drawn, in each direction.</summary>
    public static int Scale(AntiAliasing level) => level switch { AntiAliasing.Samples4 => 2, AntiAliasing.Samples16 => 4, _ => 1 };

    public static string Name(AntiAliasing level) => level switch
    {
        AntiAliasing.Off => "Off",
        AntiAliasing.Samples4 => "SSAA 4×",
        AntiAliasing.Samples16 => "SSAA 16×",
        _ => "Standard",
    };
}

/// <summary>The options a <see cref="PerformancePreset"/> sets.</summary>
public readonly record struct PerformanceOptions(PerformanceProfile Profile, LowLatencyMode FrameRate, bool BoostWhileWriting, bool AutoPrediction, bool Animations, bool VerticalSync = false, AntiAliasing AntiAliasing = AntiAliasing.Standard)
{
    /// <summary>Boosting raises the refresh rate and keeps ink on the fast cores, which saving battery rules out.</summary>
    [JsonIgnore] public bool BoostApplies => !LowLatencyRules.IsBatterySaver(FrameRate);
    /// <summary>Ultra Fast never animates.</summary>
    [JsonIgnore] public bool AnimationsApply => Profile != PerformanceProfile.UltraFast;
    /// <summary>Only frames above the refresh rate have to wait for it.</summary>
    [JsonIgnore] public bool VerticalSyncApplies => LowLatencyRules.IsOversampled(FrameRate);

    public static PerformanceOptions From(AppSettings s) =>
        new(s.PerformanceProfile, s.LowLatencyMode, s.PerformanceModeWhileWriting, s.AutoPrediction, s.Animations.Enabled, s.VerticalSync, s.AntiAliasing);

    public void ApplyTo(AppSettings s)
    {
        (s.PerformanceProfile, s.LowLatencyMode, s.PerformanceModeWhileWriting, s.AutoPrediction, s.VerticalSync) = (Profile, FrameRate, BoostWhileWriting, AutoPrediction, VerticalSync);
        s.AntiAliasing = AntiAliasing;
        s.Animations = s.Animations with { Enabled = Animations };
    }

    /// <summary>What the options come to, from 1 to 5, for the bars in Settings. Estimates from the options, not measurements.</summary>
    public (int Smoothness, int Visuals, int Power) Estimate()
    {
        bool above = VerticalSyncApplies && !VerticalSync;
        int rate = FrameRate switch { LowLatencyMode.BatterySaver75 => 1, LowLatencyMode.Fps150 when above => 4, LowLatencyMode.Fps200 when above => 5, _ => 3 };
        bool lean = Profile == PerformanceProfile.UltraFast, rich = Profile == PerformanceProfile.Immersive, saver = LowLatencyRules.IsBatterySaver(FrameRate);
        int visuals = (lean ? 2 : saver ? 3 : rich ? 5 : 4) - (lean || !Animations ? 1 : 0);
        visuals = Math.Clamp(visuals - (AntiAliasing == AntiAliasing.Off ? 1 : 0) + (AntiAliasingRules.Scale(AntiAliasing) > 1 ? 1 : 0), 1, 5);
        int power = rate + (rich ? 1 : 0) + (AntiAliasing == AntiAliasing.Samples16 ? 1 : 0) - (lean ? 1 : 0) - (rate == 3 ? 1 : 0);
        return (rate, visuals, Math.Clamp(power, 1, 5));
    }

    /// <summary>Options without effect don't make a difference.</summary>
    public bool SameEffect(PerformanceOptions o) =>
        Profile == o.Profile && AntiAliasing == o.AntiAliasing && FrameRate == o.FrameRate && AutoPrediction == o.AutoPrediction
        && (!BoostApplies || BoostWhileWriting == o.BoostWhileWriting)
        && (!AnimationsApply || Animations == o.Animations)
        && (!VerticalSyncApplies || VerticalSync == o.VerticalSync);
}

public static class PerformancePresets
{
    /// <summary>The modes to choose from, in the order they are shown.</summary>
    public static readonly PerformancePreset[] All = { PerformancePreset.Automatic, PerformancePreset.FastestInk, PerformancePreset.SaveBattery, PerformancePreset.RichestVisuals };

    public static PerformanceOptions Options(PerformancePreset mode) => mode switch
    {
        PerformancePreset.Automatic => new(PerformanceProfile.Auto, LowLatencyMode.Off, BoostWhileWriting: true, AutoPrediction: true, Animations: true),
        PerformancePreset.FastestInk => new(PerformanceProfile.Auto, LowLatencyMode.Fps200, BoostWhileWriting: true, AutoPrediction: true, Animations: true),
        PerformancePreset.SaveBattery => new(PerformanceProfile.UltraFast, LowLatencyMode.BatterySaver75, BoostWhileWriting: false, AutoPrediction: true, Animations: false),
        PerformancePreset.RichestVisuals => new(PerformanceProfile.Immersive, LowLatencyMode.Off, BoostWhileWriting: true, AutoPrediction: true, Animations: true, AntiAliasing: AntiAliasing.Samples4),
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    /// <summary>The mode these options amount to, or <see cref="PerformancePreset.Custom"/>.</summary>
    public static PerformancePreset Of(PerformanceOptions options)
    {
        foreach (var mode in All) if (Options(mode).SameEffect(options)) return mode;
        return PerformancePreset.Custom;
    }

    public static string Name(PerformancePreset mode) => mode switch
    {
        PerformancePreset.Automatic => "Auto",
        PerformancePreset.FastestInk => "Performance",
        PerformancePreset.SaveBattery => "Battery",
        PerformancePreset.RichestVisuals => "Quality",
        _ => "Custom",
    };

    public static string Describe(PerformancePreset mode) => mode switch
    {
        PerformancePreset.Automatic => "Recommended. Tuned to this PC, at the display's own rate, with full visuals.",
        PerformancePreset.FastestInk => "Twice the display's rate for writing, scrolling and zoom, without waiting for the display. Uses more power, and fast scrolling can show a tear line.",
        PerformancePreset.SaveBattery => "The least CPU and GPU use: fewer frames, solid surfaces, smaller caches and no animations.",
        PerformancePreset.RichestVisuals => "The smoothest ink edges, and every translucent surface stays on, even with Windows battery saver. Shows Aurora when Visual style is Automatic.",
        _ => "Your own mix. Nib remembers it, so you can try a preset and come back.",
    };
}
