using System.Linq;
using Nib.Core.Input;
using Nib.Core.Model;
using Nib.Core.Serialization;
using Xunit;

namespace Nib.Core.Tests;

public class CustomizationTests
{
    [Fact]
    public void DefaultToolbarIsAlreadyNormal()
    {
        Assert.Equal(ToolbarLayout.Default, ToolbarLayout.Normalize(ToolbarLayout.Default));
        Assert.All(ToolbarLayout.Default.Where(i => i != ToolbarLayout.Separator), id => Assert.Contains(id, ToolbarLayout.AllIds));
    }

    [Fact]
    public void NormalizeDropsUnknownDuplicatesAndStraySeparators()
    {
        var r = ToolbarLayout.Normalize(new[] { "|", "eraser", "nope", "eraser", "|", "|", "undo", "|" });
        Assert.Equal(new[] { "eraser", "|", "undo", "more" }, r);
    }

    [Fact]
    public void MoreMenuCannotBeRemoved()
    {
        Assert.Equal(new[] { "pens", "more" }, ToolbarLayout.Normalize(new[] { "pens" }));
        Assert.Equal(new[] { "more" }, ToolbarLayout.Normalize(null));
    }

    [Fact]
    public void MoreMenuKeepsItsPosition()
    {
        Assert.Equal(new[] { "more", "|", "eraser" }, ToolbarLayout.Normalize(new[] { "more", "|", "eraser" }));
    }

    [Fact]
    public void PointerSettingsAreClampedToSaneRanges()
    {
        var p = new PointerSettings { FixedSize = 5000, Opacity = 0, LineWidth = -3 }.Sanitized();
        Assert.Equal(80f, p.FixedSize);
        Assert.Equal(0.1f, p.Opacity);
        Assert.Equal(0.5f, p.LineWidth);
    }

    [Fact]
    public void CustomSettingsSurviveAJsonRoundTrip()
    {
        var s = new AppSettings
        {
            Pointer = new PointerSettings { Style = PointerStyle.Crosshair, SizeMode = PointerSizeMode.Fixed, FixedSize = 22, ColorMode = PointerColorMode.Custom, CustomColor = 0xFFE53935, Opacity = 0.6f, CenterDot = true, ShowWhileDrawing = true },
            ToolbarItems = new() { "pens", "|", "eraser", "zoom", "more" },
            ToolbarButtonSize = 48,
            PalmRejectionMs = 800,
            PalmSizeDips = 50,
            TwoFingerTapUndo = false,
            NavigatorOpen = true,
            NavigatorPinned = true,
            ShowSectionTabs = true,
            ShowMinimap = false,
            CollapsedNotebooks = new() { 11, 22 },
            CollapsedSections = new() { 33 },
        };
        s.KeyMap["NewPage"] = "Ctrl+Shift+N";

        var back = NibJson.DeserializeSettings(NibJson.Serialize(s))!;
        Assert.Equal(s.Pointer, back.Pointer);
        Assert.Equal(s.ToolbarItems, back.ToolbarItems);
        Assert.Equal(48, back.ToolbarButtonSize);
        Assert.Equal(800, back.PalmRejectionMs);
        Assert.False(back.TwoFingerTapUndo);
        Assert.Equal("Ctrl+Shift+N", back.KeyMap["NewPage"]);
        Assert.True(back.NavigatorOpen);
        Assert.True(back.NavigatorPinned);
        Assert.True(back.ShowSectionTabs);
        Assert.False(back.ShowMinimap);
        Assert.Equal(new long[] { 11, 22 }, back.CollapsedNotebooks);
        Assert.Equal(new long[] { 33 }, back.CollapsedSections);
    }

    [Fact]
    public void OldSettingsFilesStillLoadWithDefaults()
    {
        var back = NibJson.DeserializeSettings("{\"Theme\":\"Dark\"}")!;
        Assert.Equal(ThemeMode.Dark, back.Theme);
        Assert.Equal(PointerStyle.Nib, back.Pointer.Style);
        Assert.Equal(ToolbarLayout.Default, back.ToolbarItems);
        Assert.Equal(450, back.PalmRejectionMs);
        Assert.Equal(PerformanceProfile.Auto, back.PerformanceProfile);
        Assert.True(back.Animations.Enabled);
        Assert.False(back.NavigatorOpen);
        Assert.False(back.NavigatorPinned);
        Assert.False(back.ShowSectionTabs);
        Assert.True(back.ShowMinimap);
        Assert.Empty(back.CollapsedNotebooks);
        Assert.Empty(back.CollapsedSections);
    }

    [Fact]
    public void Performance_modes_are_recognized_from_their_options()
    {
        foreach (var mode in PerformancePresets.All) Assert.Equal(mode, PerformancePresets.Of(PerformancePresets.Options(mode)));
        Assert.Equal(PerformancePreset.Automatic, PerformancePresets.Of(PerformanceOptions.From(new AppSettings())));

        var auto = PerformancePresets.Options(PerformancePreset.Automatic);
        Assert.Equal(PerformancePreset.Custom, PerformancePresets.Of(auto with { Profile = PerformanceProfile.Balanced }));
        Assert.Equal(PerformancePreset.Custom, PerformancePresets.Of(auto with { FrameRate = LowLatencyMode.Fps150 }));
        Assert.Equal(PerformancePreset.Custom, PerformancePresets.Of(auto with { BoostWhileWriting = false }));
        Assert.Equal(PerformancePreset.Custom, PerformancePresets.Of(auto with { AutoPrediction = false }));
        Assert.Equal(PerformancePreset.Custom, PerformancePresets.Of(auto with { Animations = false }));
        Assert.Equal(PerformancePreset.Custom, PerformancePresets.Of(auto with { AntiAliasing = AntiAliasing.Off }));
        Assert.Equal(PerformancePreset.Custom, PerformancePresets.Of(PerformancePresets.Options(PerformancePreset.FastestInk) with { VerticalSync = true }));
        // Options that can't have an effect don't count.
        Assert.Equal(PerformancePreset.Automatic, PerformancePresets.Of(auto with { VerticalSync = true }));
        var saver = PerformancePresets.Options(PerformancePreset.SaveBattery);
        Assert.Equal(PerformancePreset.SaveBattery, PerformancePresets.Of(saver with { BoostWhileWriting = true, Animations = true }));
    }

    [Fact]
    public void A_custom_performance_mix_survives_saving()
    {
        var mine = PerformancePresets.Options(PerformancePreset.FastestInk) with { VerticalSync = true, Animations = false, AntiAliasing = AntiAliasing.Samples16 };
        var s = new AppSettings { CustomPerformance = mine };
        mine.ApplyTo(s);
        var back = NibJson.DeserializeSettings(NibJson.Serialize(s))!;
        Assert.Equal(mine, back.CustomPerformance);
        Assert.Equal(mine, PerformanceOptions.From(back));
        Assert.Null(NibJson.DeserializeSettings("{}")!.CustomPerformance);
    }

    [Fact]
    public void Performance_estimates_order_the_presets()
    {
        var by = PerformancePresets.All.ToDictionary(p => p, p => PerformancePresets.Options(p).Estimate());
        Assert.All(by.Values, e => Assert.All(new[] { e.Smoothness, e.Visuals, e.Power }, v => Assert.InRange(v, 1, 5)));
        Assert.Equal(PerformancePreset.FastestInk, by.MaxBy(e => e.Value.Smoothness).Key);
        Assert.Equal(PerformancePreset.RichestVisuals, by.MaxBy(e => e.Value.Visuals).Key);
        Assert.Equal(PerformancePreset.SaveBattery, by.MinBy(e => e.Value.Power).Key);
        Assert.True(by[PerformancePreset.FastestInk].Power > by[PerformancePreset.Automatic].Power);
    }

    [Fact]
    public void PerformanceAndAnimationSettingsSurviveJsonRoundTrip()
    {
        var s = new AppSettings
        {
            PerformanceProfile = PerformanceProfile.UltraFast,
            Animations = new AnimationSettings
            {
                Enabled = true,
                PaneTransitions = false,
                OverlaysAndPopups = true,
                CanvasMotion = false,
                MicroInteractions = false,
                Speed = AnimationSpeed.Snappy,
            },
        };
        var back = NibJson.DeserializeSettings(NibJson.Serialize(s))!;
        Assert.Equal(PerformanceProfile.UltraFast, back.PerformanceProfile);
        Assert.Equal(s.Animations, back.Animations);
    }

    [Fact]
    public void PalmRejectionHonoursTheConfiguredDelayAndSize()
    {
        var p = new PalmRejection { Grace = 100, Size = 60 };
        p.PenLeft(1000);
        Assert.True(p.ShouldRejectTouch(1050, 10, 10));
        Assert.False(p.ShouldRejectTouch(1101, 10, 10));
        Assert.False(p.ShouldRejectTouch(2000, 50, 50)); // wider than the default 34, under the custom 60
        Assert.True(p.ShouldRejectTouch(2000, 70, 10));
    }
}
