using System.Collections.Generic;
using Nib.Core.Device;
using Nib.Core.Model;
using Nib.Core.Serialization;
using Xunit;

namespace Nib.Core.Tests;

/// <summary>The Glass visual style (shown as "Aurora") and the Immersive profile.</summary>
public class GlassThemeTests
{
    [Theory]
    [InlineData(VisualStyle.Auto, PerformanceProfile.Immersive, VisualStyle.Glass)]
    [InlineData(VisualStyle.Auto, PerformanceProfile.Auto, VisualStyle.Fluent)]
    [InlineData(VisualStyle.Auto, PerformanceProfile.Balanced, VisualStyle.Fluent)]
    [InlineData(VisualStyle.Fluent, PerformanceProfile.Immersive, VisualStyle.Fluent)]
    [InlineData(VisualStyle.Glass, PerformanceProfile.Balanced, VisualStyle.Glass)]
    [InlineData(VisualStyle.Glass, PerformanceProfile.UltraFast, VisualStyle.Fluent)]
    public void Glass_is_the_default_of_the_immersive_profile_only(VisualStyle chosen, PerformanceProfile profile, VisualStyle shown) =>
        Assert.Equal(shown, VisualStyleRules.Resolve(chosen, profile));

    [Fact]
    public void Existing_settings_keep_their_look()
    {
        var s = new AppSettings();
        Assert.Equal(VisualStyle.Auto, s.Style);
        Assert.Equal(VisualStyle.Fluent, VisualStyleRules.Resolve(s.Style, s.PerformanceProfile));
    }

    [Fact]
    public void Immersive_keeps_translucency_and_balanced_ink_budgets()
    {
        var snap = DeviceSnapshot.Unknown with { BatterySaver = true, OnBattery = true };
        var immersive = DeviceTuner.ComputeTuning(snap, new AppSettings { PerformanceProfile = PerformanceProfile.Immersive });
        var balanced = DeviceTuner.ComputeTuning(snap, new AppSettings { PerformanceProfile = PerformanceProfile.Balanced });
        Assert.False(immersive.ForceSolidBackdrop);
        Assert.False(immersive.SolidOverlays);
        Assert.False(immersive.SkipWallpaperSampling);
        Assert.Contains("Immersive", immersive.Summary);
        Assert.Equal(balanced.AllowCompositorBoost, immersive.AllowCompositorBoost);
        Assert.Equal(balanced.PinToPerformanceCores, immersive.PinToPerformanceCores);
        Assert.Equal(balanced.TileFineBudgetMs, immersive.TileFineBudgetMs);
        Assert.True(new AnimationSettings().AllowMicro(PerformanceProfile.Immersive));
    }

    [Fact]
    public void Style_and_profile_round_trip_through_settings_json()
    {
        var s = new AppSettings { PerformanceProfile = PerformanceProfile.Immersive, Style = VisualStyle.Glass };
        var back = NibJson.DeserializeSettings(NibJson.Serialize(s));
        Assert.Equal(PerformanceProfile.Immersive, back!.PerformanceProfile);
        Assert.Equal(VisualStyle.Glass, back.Style);
    }

    // ---- The palette follows the accent ----------------------------------------------------------------------------

    /// <summary>Windows' own accent swatches across the wheel, plus a gray one and extremes.</summary>
    public static IEnumerable<object[]> Accents() => new[]
    {
        new object[] { 0xFF0078D4u, 0xFF30D158u }, // Windows blue
        new object[] { 0xFF8764B8u, 0xFF0099BCu }, // purple (Ivaylo's)
        new object[] { 0xFFB146C2u, 0xFFE3008Cu }, // orchid
        new object[] { 0xFFE81123u, 0xFFFF8C00u }, // red
        new object[] { 0xFFFFB900u, 0xFF10893Eu }, // gold: pale accents must still give readable fills
        new object[] { 0xFF00B294u, 0xFF0063B1u }, // seafoam
        new object[] { 0xFF107C10u, 0xFF767676u }, // green with a gray secondary
        new object[] { 0xFF767676u, 0xFF767676u }, // gray
        new object[] { 0xFF0B0B2Au, 0xFFFFFFF0u }, // near-black and near-white
    };

    [Theory]
    [MemberData(nameof(Accents))]
    public void Every_text_pair_meets_AA_for_any_accent(uint accent, uint secondary)
    {
        var g = GlassPalette.For(accent, secondary);
        var pairs = new (string Name, uint Fg, uint Bg)[]
        {
            ("white on panel", GlassPalette.TextDark, g.PanelDark),
            ("muted on panel", GlassPalette.TextSecondaryDark, g.PanelDark),
            ("muted on popover", GlassPalette.TextSecondaryDark, g.PopoverDark),
            ("muted on well", GlassPalette.TextSecondaryDark, g.WellDark),
            ("muted on shell", GlassPalette.TextSecondaryDark, g.ShellDark),
            ("muted on desk", GlassPalette.TextSecondaryDark, g.DeskDark),
            ("accent text on panel", g.AccentTextDark, g.PanelDark),
            ("secondary on panel", g.SecondaryDark, g.PanelDark),
            ("white on fill", GlassPalette.White, g.AccentFillDark),
            ("white on fill hover", GlassPalette.White, g.AccentFillDarkHover),
            ("white on fill pressed", GlassPalette.White, g.AccentFillDarkPressed),
            ("ink on light panel", g.TextLight, g.PanelLight),
            ("ink 72% on light panel", (g.TextLight & 0xFFFFFFu) | 0xB8000000u, g.PanelLight),
            ("ink 72% on light desk", (g.TextLight & 0xFFFFFFu) | 0xB8000000u, g.DeskLight),
            ("ink 72% on light shell", (g.TextLight & 0xFFFFFFu) | 0xB8000000u, g.ShellLight),
            ("accent on light panel", g.AccentFillLight, g.PanelLight),
            ("accent on light popover", g.AccentFillLight, g.PopoverLight),
            ("secondary on light panel", g.SecondaryLight, g.PanelLight),
            ("white on light fill", GlassPalette.White, g.AccentFillLight),
            ("white on light fill hover", GlassPalette.White, g.AccentFillLightHover),
            ("white on light fill pressed", GlassPalette.White, g.AccentFillLightPressed),
        };
        foreach (var (name, fg, bg) in pairs)
            Assert.True(GlassPalette.ContrastRatio(fg, bg) >= 4.5, $"{accent:X8} {name}: {GlassPalette.ContrastRatio(fg, bg):0.00}");
    }

    [Theory]
    [MemberData(nameof(Accents))]
    public void Focus_edges_and_indicators_meet_3_to_1_for_any_accent(uint accent, uint secondary)
    {
        var g = GlassPalette.For(accent, secondary);
        Assert.True(GlassPalette.ContrastRatio(GlassPalette.EdgeFocusDark, g.PanelDark) >= 3.0);
        Assert.True(GlassPalette.ContrastRatio(g.EdgeFocusLight, g.PanelLight) >= 3.0);
        Assert.True(GlassPalette.ContrastRatio(g.AccentStrokeDark, g.PanelDark) >= 3.0);
        Assert.True(GlassPalette.ContrastRatio(g.AccentStrokeDark, g.DeskDark) >= 3.0);
        Assert.True(GlassPalette.ContrastRatio(g.AccentFillLight, g.DeskLight) >= 3.0);
    }

    [Theory]
    [MemberData(nameof(Accents))]
    public void Dimmed_row_text_stays_AA(uint accent, uint secondary)
    {
        // Nib dims secondary text with Opacity 0.6. Light glass hands its panels a deep ink so that still passes.
        var g = GlassPalette.For(accent, secondary);
        uint inkDimmed = (g.TextLight & 0xFFFFFFu) | 0x99000000u;
        // Light text panels are thin acrylic (luminosity 0.72): model the worst spot as the panel at 72 % over an orb on the darkest backdrop stop.
        uint behind = GlassPalette.Over(g.OrbAccentLight, g.BackdropLightEnd);
        uint frosted = GlassPalette.Over((g.PanelLight & 0xFFFFFFu) | 0xB8000000u, behind);
        foreach (var (layer, under) in new[] { (0x4DFFFFFFu, frosted), (0x99FFFFFFu, frosted), (0u, frosted), (0u, g.PanelLight) })
        {
            uint surface = GlassPalette.Over(layer, under);
            Assert.True(GlassPalette.ContrastRatio(inkDimmed, surface) >= 4.5, $"{accent:X8} light {layer:X8}: {GlassPalette.ContrastRatio(inkDimmed, surface):0.00}");
        }
        foreach (uint layer in new[] { GlassPalette.HoverDark, 0x36000000u | (g.AccentFillDark & 0xFFFFFFu), 0u })
        {
            uint surface = GlassPalette.Over(GlassPalette.SheenDark, GlassPalette.Over(layer, g.PanelDark)); // under the pointer light
            Assert.True(GlassPalette.ContrastRatio(0x99FFFFFFu, surface) >= 4.5, $"{accent:X8} dark {layer:X8}: {GlassPalette.ContrastRatio(0x99FFFFFFu, surface):0.00}");
        }
    }

    [Fact]
    public void Palette_takes_the_accent_hue_instead_of_a_fixed_blue()
    {
        var purple = GlassPalette.For(0xFF8764B8u, 0xFF0099BCu);
        var blue = GlassPalette.For(0xFF0078D4u, 0xFF30D158u);
        Assert.NotEqual(blue.AccentFillDark, purple.AccentFillDark);
        Assert.NotEqual(blue.PanelDark, purple.PanelDark);
        Assert.NotEqual(blue.BackdropDarkMid, purple.BackdropDarkMid);
        var (hue, _, _) = DynamicThemeMath.RgbToHsl(purple.AccentFillDark);
        Assert.InRange(hue, 255f, 285f);
        (hue, _, _) = DynamicThemeMath.RgbToHsl(purple.PanelDark);
        Assert.InRange(hue, 255f, 285f);
        Assert.Equal(purple.AccentStrokeDark, purple.Theme.PrimaryDark);
    }

    [Theory]
    [InlineData(0xFF00A86Bu)] // a custom jade
    [InlineData(0xFFFF5F1Fu)] // a custom orange
    public void A_custom_aurora_color_sets_the_hue(uint color)
    {
        var g = GlassPalette.ForColor(color);
        var (want, _, _) = DynamicThemeMath.RgbToHsl(color);
        var (got, _, _) = DynamicThemeMath.RgbToHsl(g.AccentFillDark);
        Assert.InRange(System.Math.Abs(want - got), 0f, 6f);
        Assert.True(GlassPalette.ContrastRatio(GlassPalette.White, g.AccentFillDark) >= 4.5);
        var back = NibJson.DeserializeSettings(NibJson.Serialize(new AppSettings { AccentSource = AccentSource.Custom, AccentColor = color }));
        Assert.Equal(color, back!.AccentColor);
        Assert.Equal(AccentSource.Custom, back.AccentSource);
        Assert.Equal(AccentSource.Windows, new AppSettings().AccentSource); // default follows Windows
        Assert.Null(new AppSettings().AccentColor);
    }

    [Fact]
    public void Contrast_helpers_match_known_values()
    {
        Assert.Equal(21.0, GlassPalette.ContrastRatio(0xFFFFFFFF, 0xFF000000), 2);
        Assert.Equal(1.0, GlassPalette.ContrastRatio(0xFF777777, 0xFF777777), 3);
        Assert.Equal(0xFF808080u, GlassPalette.Over(0x80FFFFFF, 0xFF000000));
        // The spec's own blue with white text is only 4.0:1, which is why fills are solved for contrast.
        Assert.True(GlassPalette.ContrastRatio(GlassPalette.White, GlassPalette.SpecBlue) < 4.5);
    }
}
