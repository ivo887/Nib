using System;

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

/// <summary>The options a <see cref="PerformancePreset"/> sets.</summary>
public readonly record struct PerformanceOptions(PerformanceProfile Profile, LowLatencyMode FrameRate, bool BoostWhileWriting, bool AutoPrediction, bool Animations)
{
    /// <summary>Boosting raises the refresh rate and keeps ink on the fast cores, which saving battery rules out.</summary>
    public bool BoostApplies => !LowLatencyRules.IsBatterySaver(FrameRate);
    /// <summary>Ultra Fast never animates.</summary>
    public bool AnimationsApply => Profile != PerformanceProfile.UltraFast;

    public static PerformanceOptions From(AppSettings s) =>
        new(s.PerformanceProfile, s.LowLatencyMode, s.PerformanceModeWhileWriting, s.AutoPrediction, s.Animations.Enabled);

    /// <summary>Options without effect don't make a difference.</summary>
    public bool SameEffect(PerformanceOptions o) =>
        Profile == o.Profile && FrameRate == o.FrameRate && AutoPrediction == o.AutoPrediction
        && (!BoostApplies || BoostWhileWriting == o.BoostWhileWriting)
        && (!AnimationsApply || Animations == o.Animations);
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
        PerformancePreset.RichestVisuals => new(PerformanceProfile.Immersive, LowLatencyMode.Off, BoostWhileWriting: true, AutoPrediction: true, Animations: true),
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
        PerformancePreset.Automatic => "Automatic (recommended)",
        PerformancePreset.FastestInk => "Fastest ink",
        PerformancePreset.SaveBattery => "Save battery",
        PerformancePreset.RichestVisuals => "Richest visuals",
        _ => "Custom",
    };

    public static string Describe(PerformancePreset mode) => mode switch
    {
        PerformancePreset.Automatic => "Tuned to this PC, at the display's own rate, with full visuals.",
        PerformancePreset.FastestInk => "Like Automatic, with ink, scrolling and zoom prepared at up to twice the display's rate. Uses more power while you write.",
        PerformancePreset.SaveBattery => "The least CPU and GPU use: fewer frames, solid surfaces, smaller caches and no animations.",
        PerformancePreset.RichestVisuals => "Every translucent surface stays on, even with Windows battery saver. Shows Aurora when Visual style is Automatic.",
        _ => "You changed options one by one. Choose a mode to set them all again.",
    };
}
