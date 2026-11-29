using System;

namespace Nib.Core.Model;

/// <summary>
/// Every color of the Glass visual style (shown to people as <b>Aurora</b>), derived from one hue so the style follows the
/// person's Windows accent like the rest of Windows 11 does. Built by <see cref="GlassPalette.For"/>; every text pair is
/// tuned to WCAG AA (4.5:1) and every focus edge / indicator to 3:1 whatever the accent (see the tests).
/// </summary>
public readonly record struct GlassColors(
    // The deep backdrop behind the chrome: a 135 degree gradient and two soft orbs (accent and secondary hue).
    uint BackdropDarkStart, uint BackdropDarkMid, uint BackdropDarkEnd,
    uint BackdropLightStart, uint BackdropLightMid, uint BackdropLightEnd,
    uint OrbAccentDark, uint OrbSecondaryDark, uint OrbAccentLight, uint OrbSecondaryLight,
    // Surfaces (opaque equivalents; translucent brushes use them as tint and fallback).
    uint DeskDark, uint DeskLight, uint PaperDark,
    uint PanelDark, uint PanelLight, uint PopoverDark, uint PopoverLight,
    uint ShellDark, uint ShellLight, uint WellDark, uint WellLight,
    // Text.
    uint TextLight,
    // Accent: fills carry white text; strokes are rings, indicators and focus lines; text is accent-colored words.
    uint AccentFillDark, uint AccentFillDarkHover, uint AccentFillDarkPressed,
    uint AccentFillLight, uint AccentFillLightHover, uint AccentFillLightPressed,
    uint AccentStrokeDark, uint AccentStrokeDarkHover, uint AccentStrokeDarkPressed,
    uint AccentTextDark,
    uint SecondaryDark, uint SecondaryLight)
{
    /// <summary>The colors in the shape every surface token already reads.</summary>
    public DynamicThemeMath.UserColorTheme Theme => new(
        PrimaryLight: AccentFillLight,
        PrimaryLightHover: AccentFillLightHover,
        PrimaryLightPressed: AccentFillLightPressed,
        PrimaryDark: AccentStrokeDark,
        PrimaryDarkHover: AccentStrokeDarkHover,
        PrimaryDarkPressed: AccentStrokeDarkPressed,
        SecondaryLight: SecondaryLight,
        SecondaryDark: SecondaryDark,
        DeskLight: DeskLight,
        DeskDark: DeskDark,
        SurfaceLight: PanelLight,
        SurfaceDark: PanelDark,
        PopoverLight: PopoverLight,
        PopoverDark: PopoverDark,
        ShellLight: ShellLight,
        ShellDark: ShellDark,
        WellLight: WellLight,
        WellDark: WellDark,
        PaperDark: PaperDark);

    /// <summary>Light glass: a frosted white rim, the light catching the pane's edge.</summary>
    public uint EdgeLight => 0xD9FFFFFFu;
    /// <summary>Inputs and dividers inside light glass keep a faint ink hairline (a white one would vanish on white wells).</summary>
    public uint HairlineLight => (TextLight & 0x00FFFFFFu) | 0x1F000000u;
    /// <summary>The light-theme edge while keyboard focus is inside (3:1 against the panel).</summary>
    public uint EdgeFocusLight => (TextLight & 0x00FFFFFFu) | 0x99000000u;
}

/// <summary>
/// The Glass style (Aurora): floating translucent panels over a deep, softly lit backdrop. A Windows 11 take on spatial
/// glass rather than a copy: Segoe and Fluent icons, Mica underneath, accent indicators where Windows puts them, and the
/// person's own accent color instead of a fixed blue. Hue-independent parts of the spec are kept as constants: white glass
/// at 20 % for edges and resting fills, 80 % white muted text, a 12 % white pointer sheen.
/// </summary>
public static class GlassPalette
{
    /// <summary>rgba(255,255,255,0.2): the glass edge and resting button fill.</summary>
    public const uint Glass = 0x33FFFFFFu;
    public const uint White = 0xFFFFFFFFu;
    public const uint TextDark = White;
    /// <summary>rgb(255 255 255 / 0.8), the spec's muted text.</summary>
    public const uint TextSecondaryDark = 0xCCFFFFFFu;
    public const uint EdgeDark = Glass, EdgeFocusDark = 0x80FFFFFFu;
    /// <summary>The faint highlight that follows the pointer across a panel.</summary>
    /// <summary>Dark: 10 % white (the spec's 12 %, trimmed so 60 %-dimmed text on a hovered row keeps 4.5:1 under its center).</summary>
    public const uint SheenDark = 0x1AFFFFFFu, SheenLight = 0x80FFFFFFu;
    /// <summary>Hover wash on dark glass (8 % white); with the sheen on top, dimmed text still keeps 4.5:1.</summary>
    public const uint HoverDark = 0x14FFFFFFu;

    /// <summary>The spec's own blue, used when the accent is too gray to carry a hue.</summary>
    public const uint SpecBlue = 0xFF007AFFu;

    /// <summary>Aurora in the spec's blue (the accent Windows ships with is close to it).</summary>
    public static GlassColors Default { get; } = For(SpecBlue, 0xFF30D158u);

    /// <summary>
    /// Builds the palette around <paramref name="accent"/> (the person's Windows accent, as Nib blends it with the
    /// wallpaper) with <paramref name="secondary"/> for the second orb and secondary marks. Hue and saturation come from the
    /// colors; every lightness is solved for contrast, so a pale or very dark accent still gives readable text.
    /// </summary>
    public static GlassColors For(uint accent, uint secondary)
    {
        var (h, s, _) = DynamicThemeMath.RgbToHsl(accent | 0xFF000000u);
        if (s < 0.08f) { (h, _, _) = DynamicThemeMath.RgbToHsl(SpecBlue); s = 0.12f; } // gray accent: calm, nearly neutral glass
        var (h2, s2, _) = DynamicThemeMath.RgbToHsl(secondary | 0xFF000000u);
        if (s2 < 0.08f) { h2 = Wrap(h + 40f); s2 = s; }
        float tint = Math.Clamp(s, 0.12f, 1f); // surfaces carry less hue when the accent itself is muted
        float vivid = Math.Clamp(s, 0.12f, 0.95f);

        uint Hsl(float hue, float sat, float l) => DynamicThemeMath.HslToArgb(Wrap(hue), Math.Clamp(sat, 0f, 1f), Math.Clamp(l, 0f, 1f));
        // Surfaces keep the brightness of the spec's navy family whatever the hue (a cyan at 22 % lightness is much
        // brighter than a blue at 22 %), so text contrast never depends on which accent someone picked.
        uint Like(float hue, float sat, uint reference) => AtLuminance(Wrap(hue), Math.Clamp(sat, 0f, 1f), RelativeLuminance(reference));

        // Surfaces: the spec's navy family (#1A1A2E, #16213E, #0F3460, panel #222B4D) re-centered on the accent hue.
        uint panelDark = Like(h, 0.38f * tint, 0xFF181E38u); // a shade deeper than the spec's #222B4D: headroom for the pointer light
        uint popoverDark = Like(h, 0.37f * tint, 0xFF283257u);
        uint panelLight = Like(h, 0.45f * tint, 0xFFF4F6FBu);
        uint popoverLight = Like(h, 0.50f * tint, 0xFFFAFBFEu);
        uint textLight = Like(h, 0.49f * tint, 0xFF0B1020u);

        // Accent fills (white text on them): the brightest version of the hue that still gives white 4.6:1.
        uint fillDark = Solve(h, vivid, 0.62f, -0.005f, c => ContrastRatio(White, c) >= 4.6);
        uint fillLight = Solve(h, vivid, 0.62f, -0.005f, c => ContrastRatio(White, c) >= 4.6 && ContrastRatio(c, panelLight) >= 4.6);
        // Strokes on dark glass: dark enough to stay colorful, light enough for 3:1 on the panel and the desk.
        uint deskDark = Like(h, 0.40f * tint, 0xFF151C36u);
        uint strokeDark = Solve(h, vivid, 0.50f, +0.005f, c => ContrastRatio(c, popoverDark) >= 3.2 && ContrastRatio(c, deskDark) >= 3.2);
        uint textAccentDark = Solve(h, vivid, 0.55f, +0.005f, c => ContrastRatio(c, popoverDark) >= 4.6);
        uint secondaryDark = Solve(h2, Math.Clamp(s2, 0.3f, 0.9f), 0.55f, +0.005f, c => ContrastRatio(c, popoverDark) >= 4.6);
        uint secondaryLight = Solve(h2, Math.Clamp(s2, 0.3f, 0.9f), 0.45f, -0.005f, c => ContrastRatio(c, panelLight) >= 4.6);

        return new GlassColors(
            BackdropDarkStart: Like(h + 16f, 0.28f * tint + 0.02f, 0xFF1A1A2Eu),
            BackdropDarkMid: Like(h, 0.48f * tint, 0xFF16213Eu),
            BackdropDarkEnd: Like(h - 12f, 0.72f * tint, 0xFF0F3460u),
            BackdropLightStart: Like(h + 16f, 0.70f * tint, 0xFFECEAFAu),
            BackdropLightMid: Like(h, 0.80f * tint, 0xFFE0E6FAu),
            BackdropLightEnd: Like(h - 12f, 0.90f * tint, 0xFFCADAF7u),
            OrbAccentDark: 0x40000000u | (Hsl(h, Math.Max(vivid, 0.5f), 0.60f) & 0xFFFFFFu),
            OrbSecondaryDark: 0x40000000u | (Hsl(h2, Math.Max(s2, 0.5f), 0.62f) & 0xFFFFFFu),
            OrbAccentLight: 0x59000000u | (Hsl(h, Math.Max(vivid, 0.6f), 0.66f) & 0xFFFFFFu),
            OrbSecondaryLight: 0x59000000u | (Hsl(h2, Math.Max(s2, 0.6f), 0.68f) & 0xFFFFFFu),
            DeskDark: deskDark,
            DeskLight: Like(h, 0.60f * tint, 0xFFE2E8F7u),
            PaperDark: Like(h, 0.38f * tint, 0xFF11152Au),
            PanelDark: panelDark,
            PanelLight: panelLight,
            PopoverDark: popoverDark,
            PopoverLight: popoverLight,
            ShellDark: Like(h, 0.42f * tint, 0xFF1B2242u),
            ShellLight: Like(h, 0.40f * tint, 0xFFF0F2F9u),
            WellDark: Like(h, 0.37f * tint, 0xFF2C3660u),
            WellLight: White,
            TextLight: textLight,
            AccentFillDark: fillDark,
            AccentFillDarkHover: Darken(fillDark, 0.03f),
            AccentFillDarkPressed: Darken(fillDark, 0.07f),
            AccentFillLight: fillLight,
            AccentFillLightHover: Darken(fillLight, 0.04f),
            AccentFillLightPressed: Darken(fillLight, 0.08f),
            AccentStrokeDark: strokeDark,
            AccentStrokeDarkHover: Lighten(strokeDark, 0.05f),
            AccentStrokeDarkPressed: Lighten(strokeDark, 0.09f),
            AccentTextDark: textAccentDark,
            SecondaryDark: secondaryDark,
            SecondaryLight: secondaryLight);
    }

    /// <summary>
    /// Aurora in a color the person picked: the second orb and secondary marks take a companion hue 40 degrees along the
    /// wheel (what the wallpaper provides when Aurora follows Windows).
    /// </summary>
    public static GlassColors ForColor(uint color)
    {
        var (h, s, l) = DynamicThemeMath.RgbToHsl(color | 0xFF000000u);
        return For(color, DynamicThemeMath.HslToArgb(Wrap(h + 40f), s, l));
    }

    /// <summary>Walks lightness from <paramref name="l"/> in <paramref name="step"/>s until <paramref name="ok"/> holds.</summary>
    private static uint Solve(float h, float s, float l, float step, Func<uint, bool> ok)
    {
        for (int i = 0; i < 400; i++)
        {
            uint c = DynamicThemeMath.HslToArgb(h, s, Math.Clamp(l, 0f, 1f));
            if (ok(c) || l <= 0f || l >= 1f) return c;
            l += step;
        }
        return DynamicThemeMath.HslToArgb(h, s, Math.Clamp(l, 0f, 1f));
    }

    /// <summary>The color of hue <paramref name="h"/> and saturation <paramref name="s"/> whose WCAG luminance is <paramref name="y"/>.</summary>
    private static uint AtLuminance(float h, float s, double y)
    {
        float lo = 0f, hi = 1f;
        for (int i = 0; i < 24; i++)
        {
            float mid = (lo + hi) * 0.5f;
            if (RelativeLuminance(DynamicThemeMath.HslToArgb(h, s, mid)) < y) lo = mid; else hi = mid;
        }
        return DynamicThemeMath.HslToArgb(h, s, (lo + hi) * 0.5f);
    }

    private static uint Darken(uint c, float by) { var (h, s, l) = DynamicThemeMath.RgbToHsl(c); return DynamicThemeMath.HslToArgb(h, s, Math.Max(0f, l - by)); }
    private static uint Lighten(uint c, float by) { var (h, s, l) = DynamicThemeMath.RgbToHsl(c); return DynamicThemeMath.HslToArgb(h, s, Math.Min(1f, l + by)); }
    private static float Wrap(float h) => ((h % 360f) + 360f) % 360f;

    /// <summary>Composites a (possibly translucent) ARGB color over an opaque one.</summary>
    public static uint Over(uint fg, uint bg)
    {
        float a = ((fg >> 24) & 0xFF) / 255f;
        byte Ch(int shift) => (byte)MathF.Round(((fg >> shift) & 0xFF) * a + ((bg >> shift) & 0xFF) * (1f - a));
        return 0xFF000000u | ((uint)Ch(16) << 16) | ((uint)Ch(8) << 8) | Ch(0);
    }

    /// <summary>WCAG 2 relative luminance of an opaque color.</summary>
    public static double RelativeLuminance(uint argb)
    {
        static double Lin(uint c)
        {
            double s = c / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Lin((argb >> 16) & 0xFF) + 0.7152 * Lin((argb >> 8) & 0xFF) + 0.0722 * Lin(argb & 0xFF);
    }

    /// <summary>WCAG 2 contrast ratio of <paramref name="fg"/> (translucent allowed) drawn on opaque <paramref name="bg"/>.</summary>
    public static double ContrastRatio(uint fg, uint bg)
    {
        double a = RelativeLuminance(Over(fg, bg)), b = RelativeLuminance(bg | 0xFF000000u);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }
}
