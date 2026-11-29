using System;

namespace Nib.Core.Model;

/// <summary>
/// Computes harmonious, theme-aware multi-stop gradients for the top-bar search pill from the Windows system accent
/// and the active notebook &amp; section colors. Pure HSL color math, allocation-free.
/// </summary>
public static class DynamicThemeMath
{
    public readonly record struct GradientPalette(
        uint Stop0,
        uint Stop1,
        uint Stop2,
        uint Stop3,
        uint IconStart,
        uint IconEnd);

    /// <summary>
    /// Full theme color palette blending the user's Windows preferred accent color with the main color of their
    /// desktop wallpaper, with perceptual luminance clamping so light and dark surfaces remain readable.
    /// </summary>
    public readonly record struct UserColorTheme(
        uint PrimaryLight,
        uint PrimaryLightHover,
        uint PrimaryLightPressed,
        uint PrimaryDark,
        uint PrimaryDarkHover,
        uint PrimaryDarkPressed,
        uint SecondaryLight,
        uint SecondaryDark,
        uint DeskLight,
        uint DeskDark,
        uint SurfaceLight,
        uint SurfaceDark,
        uint PopoverLight,
        uint PopoverDark,
        uint ShellLight = 0xFFF6F7F9u,
        uint ShellDark = 0xFF1E1E22u,
        uint WellLight = 0xFFFCFCFDu,
        uint WellDark = 0xFF26262Bu,
        uint PaperDark = 0xFF19191Du);

    public static UserColorTheme ComputeUserAccentTheme(
        uint windowsAccentArgb,
        uint? wallpaperMainArgb,
        uint? wallpaperSecondaryArgb = null)
    {
        uint win = windowsAccentArgb == 0 ? 0xFF2B6CB0u : (windowsAccentArgb | 0xFF000000u);
        var (hWin, sWin, _) = RgbToHsl(win);

        float hWall = hWin, sWall = 0f;
        bool hasWall = wallpaperMainArgb is { } wm && wm != 0;
        if (hasWall)
            (hWall, sWall, _) = RgbToHsl(wallpaperMainArgb!.Value | 0xFF000000u);

        float primaryHue;
        float primarySat;
        if (sWin < 0.08f && (!hasWall || sWall < 0.08f))
        {
            primaryHue = hWin;
            primarySat = 0.08f;
        }
        else if (sWin < 0.08f)
        {
            primaryHue = hWall;
            primarySat = Math.Clamp(sWall * 0.60f, 0.18f, 0.55f);
        }
        else if (!hasWall || sWall < 0.10f)
        {
            primaryHue = hWin;
            primarySat = Math.Clamp(sWin, 0.55f, 0.88f);
        }
        else
        {
            float delta = SignedHueDelta(hWin, hWall);
            primaryHue = WrapHue(hWin + Math.Clamp(delta * 0.38f, -42f, 42f));
            primarySat = Math.Clamp(sWin * 0.65f + sWall * 0.35f, 0.52f, 0.88f);
        }

        float secondaryHue;
        float secondarySat;
        if (hasWall && sWall >= 0.08f)
        {
            float baseH = hWall;
            if (HueDistance(baseH, primaryHue) < 18f && wallpaperSecondaryArgb is { } ws && ws != 0)
            {
                var (hws, sws, _) = RgbToHsl(ws | 0xFF000000u);
                if (sws >= 0.10f && HueDistance(hws, primaryHue) >= 18f) baseH = hws;
            }
            float secDelta = SignedHueDelta(baseH, hWin);
            secondaryHue = WrapHue(baseH + Math.Clamp(secDelta * 0.35f, -35f, 35f));
            if (HueDistance(secondaryHue, primaryHue) < 18f) secondaryHue = WrapHue(primaryHue + 28f);
            secondarySat = Math.Clamp(Math.Max(sWall, primarySat * 0.85f), 0.25f, 0.86f);
        }
        else
        {
            secondaryHue = WrapHue(primaryHue + 28f);
            secondarySat = Math.Clamp(primarySat * 0.90f, 0.08f, 0.84f);
        }

        float lLight = AdjustLightnessForPerceptualLuminance(primaryHue, primarySat, 0.42f, 0.18f, 0.40f);
        uint primaryLight = HslToArgb(primaryHue, primarySat, lLight);
        uint primaryLightHover = HslToArgb(primaryHue, primarySat, Math.Clamp(lLight - 0.05f, 0.14f, 0.65f));
        uint primaryLightPressed = HslToArgb(primaryHue, primarySat, Math.Clamp(lLight - 0.09f, 0.10f, 0.62f));

        float darkSat = Math.Clamp(primarySat * 0.92f, 0.08f, 0.86f);
        float lDark = AdjustLightnessForPerceptualLuminance(primaryHue, darkSat, 0.68f, 0.52f, 0.76f);
        uint primaryDark = HslToArgb(primaryHue, darkSat, lDark);
        uint primaryDarkHover = HslToArgb(primaryHue, darkSat, Math.Clamp(lDark + 0.05f, 0.35f, 0.88f));
        uint primaryDarkPressed = HslToArgb(primaryHue, darkSat, Math.Clamp(lDark + 0.09f, 0.38f, 0.92f));

        float secLLight = AdjustLightnessForPerceptualLuminance(secondaryHue, secondarySat, 0.44f, 0.20f, 0.42f);
        float secLDark = AdjustLightnessForPerceptualLuminance(secondaryHue, Math.Clamp(secondarySat * 0.92f, 0.08f, 0.85f), 0.67f, 0.52f, 0.76f);
        uint secondaryLight = HslToArgb(secondaryHue, secondarySat, secLLight);
        uint secondaryDark = HslToArgb(secondaryHue, Math.Clamp(secondarySat * 0.92f, 0.08f, 0.85f), secLDark);

        // Architectural 5-tier surface hierarchy: whisper-subtle ambient chroma (≤ 5.5% light, ≤ 4.5% dark)
        // so TitleBar, Mica backdrop, Navigator, Floating Toolbar, Inputs, Popovers, Dialogs, and Canvas Paper
        // belong to one cohesive material family instead of clashing saturated plums/slates against neutral grays.
        float ambientLightSat = sWin < 0.08f && (!hasWall || sWall < 0.08f) ? 0.012f : Math.Clamp(primarySat * 0.075f, 0.025f, 0.055f);
        float ambientDarkSat = sWin < 0.08f && (!hasWall || sWall < 0.08f) ? 0.012f : Math.Clamp(primarySat * 0.065f, 0.022f, 0.045f);

        uint deskLight = HslToArgb(primaryHue, ambientLightSat, 0.942f);
        uint shellLight = HslToArgb(primaryHue, ambientLightSat * 0.85f, 0.966f);
        uint wellLight = HslToArgb(primaryHue, ambientLightSat * 0.55f, 0.992f);
        uint surfaceLight = HslToArgb(primaryHue, ambientLightSat * 0.65f, 0.988f);
        uint popoverLight = HslToArgb(primaryHue, ambientLightSat * 0.40f, 0.997f);

        uint deskDark = HslToArgb(primaryHue, ambientDarkSat, 0.088f);
        uint paperDark = HslToArgb(primaryHue, ambientDarkSat * 0.75f, 0.116f);
        uint shellDark = HslToArgb(primaryHue, ambientDarkSat, 0.126f);
        uint wellDark = HslToArgb(primaryHue, ambientDarkSat, 0.160f);
        uint surfaceDark = HslToArgb(primaryHue, ambientDarkSat, 0.168f);
        uint popoverDark = HslToArgb(primaryHue, ambientDarkSat, 0.202f);

        return new UserColorTheme(
            PrimaryLight: primaryLight,
            PrimaryLightHover: primaryLightHover,
            PrimaryLightPressed: primaryLightPressed,
            PrimaryDark: primaryDark,
            PrimaryDarkHover: primaryDarkHover,
            PrimaryDarkPressed: primaryDarkPressed,
            SecondaryLight: secondaryLight,
            SecondaryDark: secondaryDark,
            DeskLight: deskLight,
            DeskDark: deskDark,
            SurfaceLight: surfaceLight,
            SurfaceDark: surfaceDark,
            PopoverLight: popoverLight,
            PopoverDark: popoverDark,
            ShellLight: shellLight,
            ShellDark: shellDark,
            WellLight: wellLight,
            WellDark: wellDark,
            PaperDark: paperDark);
    }

    private static float AdjustLightnessForPerceptualLuminance(float h, float s, float initialL, float minLum, float maxLum)
    {
        float lo = 0.05f, hi = 0.95f;
        float l = Math.Clamp(initialL, lo, hi);
        for (int i = 0; i < 6; i++)
        {
            uint argb = HslToArgb(h, s, l);
            float lum = PerceptualLuminance(argb);
            if (lum < minLum)
            {
                lo = l;
                l = (l + hi) * 0.5f;
            }
            else if (lum > maxLum)
            {
                hi = l;
                l = (lo + l) * 0.5f;
            }
            else
            {
                break;
            }
        }
        return l;
    }

    internal static float PerceptualLuminance(uint argb)
    {
        float r = ((argb >> 16) & 0xFF) / 255f;
        float g = ((argb >> 8) & 0xFF) / 255f;
        float b = (argb & 0xFF) / 255f;
        return 0.299f * r + 0.587f * g + 0.114f * b;
    }

    private static float SignedHueDelta(float fromHue, float toHue)
    {
        float d = WrapHue(toHue) - WrapHue(fromHue);
        if (d > 180f) d -= 360f;
        if (d < -180f) d += 360f;
        return d;
    }

    public static GradientPalette ComputeSearchGradient(
        uint systemAccentArgb,
        uint notebookArgb,
        uint sectionArgb,
        bool darkTheme)
    {
        var (ah, asat, _) = RgbToHsl(systemAccentArgb == 0 ? 0xFF2B6CB0 : systemAccentArgb);
        var (nh, nsat, _) = RgbToHsl(notebookArgb == 0 ? 0xFF7A5AF8 : notebookArgb);
        var (sh, ssat, _) = RgbToHsl(sectionArgb == 0 ? 0xFFF5A97F : sectionArgb);

        float targetL = darkTheme ? 0.64f : 0.48f;
        float endL = darkTheme ? 0.69f : 0.52f;

        float s0 = Math.Clamp(Math.Max(asat, 0.72f), 0.70f, 0.94f);
        float s1 = Math.Clamp(Math.Max(nsat, 0.70f), 0.68f, 0.92f);
        float s2 = Math.Clamp(Math.Max(ssat, 0.74f), 0.70f, 0.94f);

        // Spread stops smoothly if notebook & section share almost identical hues
        float h0 = ah;
        float h1 = HueDistance(nh, h0) < 22f ? WrapHue(h0 + 36f) : nh;
        float h2 = HueDistance(sh, h1) < 22f ? WrapHue(h1 + 42f) : sh;
        float h3 = HueDistance(h2, h0) < 24f ? WrapHue(h2 + 48f) : WrapHue(h2 + 28f);

        uint stop0 = HslToArgb(h0, s0, targetL);
        uint stop1 = HslToArgb(h1, s1, targetL);
        uint stop2 = HslToArgb(h2, s2, targetL);
        uint stop3 = HslToArgb(h3, Math.Clamp(s2 * 0.96f, 0.68f, 0.92f), endL);

        return new GradientPalette(
            Stop0: stop0,
            Stop1: stop1,
            Stop2: stop2,
            Stop3: stop3,
            IconStart: stop0,
            IconEnd: stop2);
    }

    /// <summary>
    /// Computes 4 opaque, vivid gradient stops blending Windows system accent colors with sampled desktop wallpaper colors.
    /// </summary>
    public static GradientPalette ComputeSearchGradient(
        uint systemAccentArgb,
        uint systemAccentSecondaryArgb,
        uint wallpaperPrimaryArgb,
        uint wallpaperSecondaryArgb,
        bool darkTheme)
    {
        var (ah0, as0, _) = RgbToHsl(systemAccentArgb == 0 ? 0xFF2B6CB0 : systemAccentArgb);
        var (wh1, ws1, _) = RgbToHsl(wallpaperPrimaryArgb == 0 ? systemAccentArgb : wallpaperPrimaryArgb);
        var (wh2, ws2, _) = RgbToHsl(wallpaperSecondaryArgb == 0 ? wallpaperPrimaryArgb : wallpaperSecondaryArgb);
        var (ah3, as3, _) = RgbToHsl(systemAccentSecondaryArgb == 0 ? systemAccentArgb : systemAccentSecondaryArgb);

        float targetL = darkTheme ? 0.64f : 0.48f;
        float endL = darkTheme ? 0.69f : 0.52f;

        float s0 = Math.Clamp(Math.Max(as0, 0.72f), 0.70f, 0.94f);
        float s1 = Math.Clamp(Math.Max(ws1, 0.70f), 0.68f, 0.94f);
        float s2 = Math.Clamp(Math.Max(ws2, 0.72f), 0.68f, 0.94f);
        float s3 = Math.Clamp(Math.Max(as3, 0.70f), 0.68f, 0.92f);

        float h0 = ah0;
        float h1 = HueDistance(wh1, h0) < 20f ? WrapHue(h0 + 36f) : wh1;
        float h2 = HueDistance(wh2, h1) < 20f ? WrapHue(h1 + 42f) : wh2;
        float h3 = (HueDistance(ah3, h2) < 20f || HueDistance(ah3, h0) < 18f) ? WrapHue(h2 + 32f) : ah3;

        uint stop0 = HslToArgb(h0, s0, targetL);
        uint stop1 = HslToArgb(h1, s1, targetL);
        uint stop2 = HslToArgb(h2, s2, targetL);
        uint stop3 = HslToArgb(h3, s3, endL);

        return new GradientPalette(
            Stop0: stop0,
            Stop1: stop1,
            Stop2: stop2,
            Stop3: stop3,
            IconStart: stop0,
            IconEnd: stop2);
    }

    /// <summary>
    /// Extracts the two most visually prominent chromatic hues (primary + separated secondary) from BGRA8 wallpaper pixels.
    /// Zero heap allocations.
    /// </summary>
    public static (uint Primary, uint Secondary) ExtractWallpaperColors(
        ReadOnlySpan<byte> bgraPixels,
        uint fallbackPrimary,
        uint fallbackSecondary)
    {
        if (bgraPixels.Length < 4) return (fallbackPrimary, fallbackSecondary);

        Span<float> wSum = stackalloc float[12];
        Span<float> rSum = stackalloc float[12];
        Span<float> gSum = stackalloc float[12];
        Span<float> bSum = stackalloc float[12];

        for (int i = 0; i + 3 < bgraPixels.Length; i += 4)
        {
            byte b = bgraPixels[i];
            byte g = bgraPixels[i + 1];
            byte r = bgraPixels[i + 2];
            uint argb = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
            var (h, sat, l) = RgbToHsl(argb);
            if (l < 0.08f || l > 0.92f || sat < 0.14f) continue;

            float w = sat * sat * MathF.Max(0.15f, 1f - MathF.Abs(l - 0.5f) * 1.4f);
            int bin = Math.Clamp((int)(h / 30f), 0, 11);
            wSum[bin] += w;
            rSum[bin] += r * w;
            gSum[bin] += g * w;
            bSum[bin] += b * w;
        }

        int bestBin = -1;
        float bestWeight = 0f;
        for (int b = 0; b < 12; b++)
        {
            if (wSum[b] > bestWeight)
            {
                bestWeight = wSum[b];
                bestBin = b;
            }
        }
        if (bestBin < 0 || bestWeight <= 0f) return (fallbackPrimary, fallbackSecondary);

        uint primary = AverageBinArgb(bestBin, rSum, gSum, bSum, wSum);

        int secondBin = -1;
        float secondWeight = 0f;
        for (int b = 0; b < 12; b++)
        {
            if (BinDistance(b, bestBin) < 2) continue;
            if (wSum[b] > secondWeight)
            {
                secondWeight = wSum[b];
                secondBin = b;
            }
        }
        if (secondBin < 0)
        {
            for (int b = 0; b < 12; b++)
            {
                if (b == bestBin) continue;
                if (wSum[b] > secondWeight)
                {
                    secondWeight = wSum[b];
                    secondBin = b;
                }
            }
        }

        uint secondary;
        if (secondBin >= 0 && secondWeight > 0f)
        {
            secondary = AverageBinArgb(secondBin, rSum, gSum, bSum, wSum);
        }
        else
        {
            var (ph, ps, pl) = RgbToHsl(primary);
            var (fh, _, _) = RgbToHsl(fallbackSecondary);
            secondary = fallbackSecondary != 0 && HueDistance(ph, fh) >= 25f
                ? fallbackSecondary
                : HslToArgb(WrapHue(ph + 42f), Math.Max(ps, 0.72f), Math.Clamp(pl, 0.35f, 0.65f));
        }

        return (primary, secondary);
    }

    private static int BinDistance(int a, int b)
    {
        int d = Math.Abs(a - b);
        return Math.Min(d, 12 - d);
    }

    private static uint AverageBinArgb(
        int bin,
        ReadOnlySpan<float> rSum,
        ReadOnlySpan<float> gSum,
        ReadOnlySpan<float> bSum,
        ReadOnlySpan<float> wSum)
    {
        float w = wSum[bin];
        byte r = (byte)Math.Clamp(Math.Round(rSum[bin] / w), 0, 255);
        byte g = (byte)Math.Clamp(Math.Round(gSum[bin] / w), 0, 255);
        byte b = (byte)Math.Clamp(Math.Round(bSum[bin] / w), 0, 255);
        return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
    }

    internal static (float H, float S, float L) RgbToHsl(uint argb)
    {
        float r = ((argb >> 16) & 0xFF) / 255f;
        float g = ((argb >> 8) & 0xFF) / 255f;
        float b = (argb & 0xFF) / 255f;
        float max = Math.Max(r, Math.Max(g, b));
        float min = Math.Min(r, Math.Min(g, b));
        float l = (max + min) * 0.5f;
        float d = max - min;
        if (d < 1e-5f) return (215f, 0f, l);

        float s = l > 0.5f ? d / (2f - max - min) : d / (max + min);
        float h;
        if (max == r) h = ((g - b) / d) + (g < b ? 6f : 0f);
        else if (max == g) h = ((b - r) / d) + 2f;
        else h = ((r - g) / d) + 4f;
        return (WrapHue(h * 60f), Math.Clamp(s, 0f, 1f), Math.Clamp(l, 0f, 1f));
    }

    internal static uint HslToArgb(float h, float s, float l)
    {
        h = WrapHue(h);
        s = Math.Clamp(s, 0f, 1f);
        l = Math.Clamp(l, 0f, 1f);
        if (s < 1e-5f)
        {
            byte v = (byte)Math.Clamp(Math.Round(l * 255f), 0, 255);
            return 0xFF000000u | ((uint)v << 16) | ((uint)v << 8) | v;
        }
        float q = l < 0.5f ? l * (1f + s) : l + s - l * s;
        float p = 2f * l - q;
        float hk = h / 360f;
        float r = HueToChannel(p, q, hk + 1f / 3f);
        float g = HueToChannel(p, q, hk);
        float b = HueToChannel(p, q, hk - 1f / 3f);
        byte rb = (byte)Math.Clamp(Math.Round(r * 255f), 0, 255);
        byte gb = (byte)Math.Clamp(Math.Round(g * 255f), 0, 255);
        byte bb = (byte)Math.Clamp(Math.Round(b * 255f), 0, 255);
        return 0xFF000000u | ((uint)rb << 16) | ((uint)gb << 8) | bb;
    }

    private static float HueToChannel(float p, float q, float t)
    {
        if (t < 0f) t += 1f;
        if (t > 1f) t -= 1f;
        if (t < 1f / 6f) return p + (q - p) * 6f * t;
        if (t < 0.5f) return q;
        if (t < 2f / 3f) return p + (q - p) * (2f / 3f - t) * 6f;
        return p;
    }

    private static float WrapHue(float h)
    {
        float r = h % 360f;
        return r < 0f ? r + 360f : r;
    }

    private static float HueDistance(float a, float b)
    {
        float d = Math.Abs(WrapHue(a) - WrapHue(b));
        return Math.Min(d, 360f - d);
    }
}
