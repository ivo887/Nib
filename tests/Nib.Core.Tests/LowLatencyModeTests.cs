using System;
using Nib.Core.Device;
using Nib.Core.Model;
using Nib.Core.Serialization;
using Xunit;

namespace Nib.Core.Tests;

public sealed class LowLatencyModeTests
{
    [Theory]
    [InlineData(LowLatencyMode.BatterySaver75, 0.75, false)]
    [InlineData(LowLatencyMode.Off, 1.0, false)]
    [InlineData(LowLatencyMode.Fps150, 1.5, true)]
    [InlineData(LowLatencyMode.Fps200, 2.0, true)]
    [InlineData((LowLatencyMode)99, 1.0, false)]
    public void Rules_MultiplierAndOversampled(LowLatencyMode mode, double expectedMult, bool expectedOversampled)
    {
        Assert.Equal(expectedMult, LowLatencyRules.Multiplier(mode));
        Assert.Equal(expectedOversampled, LowLatencyRules.IsOversampled(mode));
        Assert.Equal(mode == LowLatencyMode.BatterySaver75, LowLatencyRules.IsBatterySaver(mode));
        Assert.Equal(mode is LowLatencyMode.BatterySaver75 or LowLatencyMode.Fps150 or LowLatencyMode.Fps200, LowLatencyRules.UsesTimerPacing(mode));
    }

    [Theory]
    [InlineData(60, LowLatencyMode.BatterySaver75, 45, 1000.0 / 45)]
    [InlineData(120, LowLatencyMode.BatterySaver75, 90, 1000.0 / 90)]
    [InlineData(144, LowLatencyMode.BatterySaver75, 108, 1000.0 / 108)]
    [InlineData(60, LowLatencyMode.Off, 60, 1000.0 / 60)]
    [InlineData(60, LowLatencyMode.Fps150, 90, 1000.0 / 90)]
    [InlineData(60, LowLatencyMode.Fps200, 120, 1000.0 / 120)]
    [InlineData(120, LowLatencyMode.Off, 120, 1000.0 / 120)]
    [InlineData(120, LowLatencyMode.Fps150, 180, 1000.0 / 180)]
    [InlineData(120, LowLatencyMode.Fps200, 240, 1000.0 / 240)]
    [InlineData(144, LowLatencyMode.Fps150, 216, 1000.0 / 216)]
    [InlineData(144, LowLatencyMode.Fps200, 288, 1000.0 / 288)]
    [InlineData(0, LowLatencyMode.Fps200, 120, 1000.0 / 120)]
    [InlineData(-60, LowLatencyMode.Fps150, 90, 1000.0 / 90)]
    [InlineData(double.NaN, LowLatencyMode.Fps200, 120, 1000.0 / 120)]
    [InlineData(double.PositiveInfinity, LowLatencyMode.Fps150, 90, 1000.0 / 90)]
    public void Rules_TargetFpsAndPeriod(double hz, LowLatencyMode mode, double expectedFps, double expectedPeriodMs)
    {
        Assert.Equal(expectedFps, LowLatencyRules.TargetFps(hz, mode), precision: 4);
        Assert.Equal(expectedPeriodMs, LowLatencyRules.FramePeriodMs(hz, mode), precision: 4);
    }

    [Fact]
    public void Rules_ClampsVeryHighRefreshRate()
    {
        Assert.Equal(1000.0, LowLatencyRules.TargetFps(600, LowLatencyMode.Fps200));
        Assert.Equal(1.0, LowLatencyRules.FramePeriodMs(600, LowLatencyMode.Fps200));
    }

    [Fact]
    public void Rules_DescribeShowsModeAndFps()
    {
        Assert.Contains("75%", LowLatencyRules.Describe(LowLatencyMode.BatterySaver75, 60));
        Assert.Contains("45 FPS", LowLatencyRules.Describe(LowLatencyMode.BatterySaver75, 60));
        Assert.Contains("100%", LowLatencyRules.Describe(LowLatencyMode.Off, 60));
        Assert.Contains("60 Hz", LowLatencyRules.Describe(LowLatencyMode.Off, 60));
        Assert.Contains("150%", LowLatencyRules.Describe(LowLatencyMode.Fps150, 60));
        Assert.Contains("90 FPS", LowLatencyRules.Describe(LowLatencyMode.Fps150, 60));
        Assert.Contains("200%", LowLatencyRules.Describe(LowLatencyMode.Fps200, 120));
        Assert.Contains("240 FPS", LowLatencyRules.Describe(LowLatencyMode.Fps200, 120));
    }

    [Theory]
    [InlineData(LowLatencyMode.BatterySaver75)]
    [InlineData(LowLatencyMode.Off)]
    [InlineData(LowLatencyMode.Fps150)]
    [InlineData(LowLatencyMode.Fps200)]
    public void SettingsJson_RoundTripsLowLatencyMode(LowLatencyMode mode)
    {
        var original = new AppSettings { LowLatencyMode = mode };
        string json = NibJson.Serialize(original);
        var loaded = NibJson.DeserializeSettings(json);
        Assert.NotNull(loaded);
        Assert.Equal(mode, loaded!.LowLatencyMode);
    }

    [Fact]
    public void SettingsJson_MissingLowLatencyModeDefaultsToOff()
    {
        var loaded = NibJson.DeserializeSettings("""{"Theme":"Dark"}""");
        Assert.NotNull(loaded);
        Assert.Equal(LowLatencyMode.Off, loaded!.LowLatencyMode);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(144)]
    public void AutoPrediction_NeverIncreasesWithHigherLowLatencyMode(double hz)
    {
        float off = DeviceTuner.AutoPredictionMs(hz, LowLatencyMode.Off);
        float p150 = DeviceTuner.AutoPredictionMs(hz, LowLatencyMode.Fps150);
        float p200 = DeviceTuner.AutoPredictionMs(hz, LowLatencyMode.Fps200);
        Assert.Equal(DeviceTuner.AutoPredictionMs(hz), off);
        Assert.True(p150 <= off, $"150% ({p150}) should be <= off ({off}) at {hz} Hz");
        Assert.True(p200 <= p150, $"200% ({p200}) should be <= 150% ({p150}) at {hz} Hz");
        Assert.InRange(p200, 0f, DeviceTuner.MaxPredictionMs);
    }

    [Fact]
    public void EffectivePredictionAndDescribe_UseLowLatencyMode()
    {
        var sOff = new AppSettings { AutoPrediction = true, LowLatencyMode = LowLatencyMode.Off };
        var s200 = new AppSettings { AutoPrediction = true, LowLatencyMode = LowLatencyMode.Fps200 };
        Assert.Equal(DeviceTuner.AutoPredictionMs(60, LowLatencyMode.Off), DeviceTuner.EffectivePredictionMs(sOff, 60));
        Assert.Equal(DeviceTuner.AutoPredictionMs(60, LowLatencyMode.Fps200), DeviceTuner.EffectivePredictionMs(s200, 60));

        var lines = DeviceTuner.Describe(DeviceSnapshot.Unknown with { RefreshHz = 60 }, s200);
        Assert.Contains(lines, l => l.Contains("Frame pacing:") && l.Contains("120 FPS"));
    }

    [Fact]
    public void ComputeTuning_BatterySaverCapsPowerAndResources()
    {
        var baseSettings = new AppSettings { PerformanceProfile = PerformanceProfile.Balanced, LowLatencyMode = LowLatencyMode.Off };
        var saverSettings = new AppSettings { PerformanceProfile = PerformanceProfile.Balanced, LowLatencyMode = LowLatencyMode.BatterySaver75 };
        var device = DeviceSnapshot.Unknown with { RefreshHz = 120 };

        var normal = DeviceTuner.ComputeTuning(device, baseSettings);
        var saver = DeviceTuner.ComputeTuning(device, saverSettings);

        Assert.False(saver.AllowCompositorBoost);
        Assert.False(saver.PinToPerformanceCores);
        Assert.True(saver.SkipPaperShadow);
        Assert.True(saver.SimplePointerHalo);
        Assert.True(saver.ForceSolidBackdrop);
        Assert.True(saver.SolidOverlays);
        Assert.True(saver.SkipWallpaperSampling);
        Assert.True(saver.DisableSearchGlow);
        Assert.True(saver.TrimOnMinimize);
        Assert.True(saver.WorkerParallelism <= 2);
        Assert.True(saver.TileFineBudgetMs <= 2.5f);
        Assert.True(saver.TileBudgetScale <= 0.55f);
        Assert.True(saver.TilePoolCap <= 20);
        Assert.True(saver.PageCacheSize <= 3);
        Assert.True(saver.PreloadRadius <= 1);
        Assert.True(saver.MinimapThrottleMs >= 66);
        Assert.True(saver.FlatteningTolerance >= normal.FlatteningTolerance);
        Assert.Contains("Battery saver", saver.Summary);
        Assert.InRange(DeviceTuner.AutoPredictionMs(60, LowLatencyMode.BatterySaver75), 0f, DeviceTuner.MaxPredictionMs);
        Assert.InRange(DeviceTuner.AutoPredictionMs(120, LowLatencyMode.BatterySaver75), 0f, DeviceTuner.MaxPredictionMs);
    }

    [Fact]
    public void Drawing_time_does_not_slow_the_frame_rate()
    {
        const long period = 8333;
        long now = 1_000_000, slot = 0;
        for (int i = 0; i < 1000; i++)
        {
            slot = LowLatencyRules.NextSlot(slot, i == 0 ? now : 0, now, period); // the first follows a frame drawn at once
            Assert.True(slot >= now);
            now = slot + 300 + i % 5 * 900; // woke a little late, then drew
        }
        Assert.Equal(1_000_000 + 1000 * period, slot);
    }

    [Fact]
    public void Missed_slots_are_skipped_and_input_frames_restart_them()
    {
        Assert.Equal(1300, LowLatencyRules.NextSlot(last: 1000, offSlot: 0, now: 1250, period: 100)); // one slow frame: no burst
        Assert.Equal(1200, LowLatencyRules.NextSlot(last: 1000, offSlot: 0, now: 1200, period: 100));
        Assert.Equal(1180, LowLatencyRules.NextSlot(last: 1000, offSlot: 1080, now: 1090, period: 100)); // a full period after it
        Assert.Equal(1100, LowLatencyRules.NextSlot(last: 1000, offSlot: 900, now: 1010, period: 100)); // older than the last slot
        Assert.Equal(1100, LowLatencyRules.NextSlot(last: 0, offSlot: 0, now: 1000, period: 100));
    }
}
