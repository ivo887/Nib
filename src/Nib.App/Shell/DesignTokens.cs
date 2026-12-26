using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Nib.App.Ink;
using Nib.Core.Model;

namespace Nib.App.Shell;

/// <summary>
/// Centralized, live-reactive surface, border, corner-radius, ghost-button, input-well, list, popover, and dialog tokens.
/// Every surface and control across TitleBar, Navigator, Toolbar, SelectionBar, Minimap, Toast, CommandPalette,
/// Flyouts, MenuFlyouts, ContentDialogs, and Win2D Canvas pulls from one monotonic 5-tier tonal hierarchy derived from
/// the user's Windows accent + desktop wallpaper, mutating brushes in-place on the UI thread (100% Native AOT safe).
/// </summary>
internal static class DesignTokens
{
    private static DynamicThemeMath.UserColorTheme s_theme = DynamicThemeMath.ComputeUserAccentTheme(0xFF2B6CB0u, null);

    private static bool s_initialized;
    private static SolidColorBrush s_clear = null!;
    private static SolidColorBrush s_whiteFg = null!, s_darkFg = null!;
    private static SolidColorBrush s_disabledFgLight = null!, s_disabledFgDark = null!;
    private static SolidColorBrush s_swatchRingLight = null!, s_swatchRingDark = null!;

    // Hairline borders & dividers
    private static SolidColorBrush s_subtleLight = null!, s_subtleDark = null!;
    private static SolidColorBrush s_cardLight = null!, s_cardDark = null!;
    private static SolidColorBrush s_dividerLight = null!, s_dividerDark = null!;

    // Monotonic 5-tier ambient surfaces
    private static SolidColorBrush s_shellSolidLight = null!, s_shellSolidDark = null!;
    private static SolidColorBrush s_wellLight = null!, s_wellHoverLight = null!, s_wellFocusLight = null!;
    private static SolidColorBrush s_wellDark = null!, s_wellHoverDark = null!, s_wellFocusDark = null!;
    private static SolidColorBrush s_elevatedTransLight = null!, s_elevatedSolidLight = null!;
    private static SolidColorBrush s_elevatedTransDark = null!, s_elevatedSolidDark = null!;
    private static SolidColorBrush s_popoverTransLight = null!, s_popoverSolidLight = null!;
    private static SolidColorBrush s_popoverTransDark = null!, s_popoverSolidDark = null!;

    private static SolidColorBrush s_settingsCardLight = null!, s_settingsCardDark = null!;
    private static SolidColorBrush s_recessedLight = null!, s_recessedDark = null!;
    private static SolidColorBrush s_segActiveLight = null!, s_segActiveDark = null!;

    // Hover/press/selection & dynamic accent brushes
    private static SolidColorBrush s_toggleHoverLight = null!, s_togglePressLight = null!;
    private static SolidColorBrush s_toggleHoverDark = null!, s_togglePressDark = null!;
    private static SolidColorBrush s_toggleCheckedFgLight = null!, s_toggleCheckedFgDark = null!;
    private static SolidColorBrush s_listSelBgLight = null!, s_listSelHoverLight = null!;
    private static SolidColorBrush s_listSelBgDark = null!, s_listSelHoverDark = null!;

    private static SolidColorBrush s_accentLight = null!, s_accentLightHover = null!, s_accentLightPressed = null!;
    private static SolidColorBrush s_accentDark = null!, s_accentDarkHover = null!, s_accentDarkPressed = null!;
    private static SolidColorBrush s_textOnAccentLight = null!, s_textOnAccentDark = null!;

    private static SolidColorBrush s_toggleCheckedBgLight = null!, s_toggleCheckedHoverLight = null!, s_toggleCheckedPressLight = null!, s_toggleCheckedBorderLight = null!;
    private static SolidColorBrush s_toggleCheckedBgDark = null!, s_toggleCheckedHoverDark = null!, s_toggleCheckedPressDark = null!, s_toggleCheckedBorderDark = null!;

    private static SolidColorBrush s_keycapBgLight = null!, s_keycapBgDark = null!;

    // Window material (Settings → Performance → Window material). The four options used to look almost identical: every
    // chrome surface laid a ~55%-opaque gray over the system backdrop, and menus/drawers were forced solid in all modes.
    private static BackdropKind s_material = BackdropKind.Mica;
    private static bool s_solidOverlays;
    private static SolidColorBrush s_shellAcrylicLight = null!, s_shellAcrylicDark = null!;
    private static AcrylicBrush s_popoverAcrylicLight = null!, s_popoverAcrylicDark = null!;
    private static AcrylicBrush s_panelAcrylicLight = null!, s_panelAcrylicDark = null!;
    private static SolidColorBrush s_keycapFgLight = null!, s_keycapFgDark = null!;

    // Glass visual style (Settings > Performance > Visual style; the Immersive profile's default). Its palette replaces the
    // accent/wallpaper theme, and its surfaces are thinner, brighter-edged glass. Fluent values are restored on switch back.
    private static bool s_glass;
    private static GlassColors s_glassColors = GlassPalette.Default;
    private static AcrylicBrush s_glassPanelLight = null!, s_glassPanelDark = null!;
    private static AcrylicBrush s_glassFloatLight = null!, s_glassFloatDark = null!;
    private static AcrylicBrush s_glassMenuLight = null!, s_glassMenuDark = null!;
    private static SolidColorBrush s_glassFillDark = null!, s_glassFillDarkHover = null!, s_glassFillDarkPressed = null!;

    private static void EnsureBrushes()
    {
        if (s_initialized) return;
        s_initialized = true;

        s_clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        s_whiteFg = new SolidColorBrush(Colors2D.From(0xFFF5F5F7u));
        s_darkFg = new SolidColorBrush(Colors2D.From(0xFF141518u));
        s_disabledFgLight = new SolidColorBrush(Windows.UI.Color.FromArgb(0x5C, 0x14, 0x15, 0x18));
        s_disabledFgDark = new SolidColorBrush(Windows.UI.Color.FromArgb(0x5C, 0xFF, 0xFF, 0xFF));
        s_swatchRingLight = new SolidColorBrush(Windows.UI.Color.FromArgb(0x34, 0x00, 0x00, 0x00));
        s_swatchRingDark = new SolidColorBrush(Windows.UI.Color.FromArgb(0x54, 0xFF, 0xFF, 0xFF));

        s_subtleLight = new SolidColorBrush(Windows.UI.Color.FromArgb(0x12, 0x00, 0x00, 0x00));
        s_subtleDark = new SolidColorBrush(Windows.UI.Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
        s_cardLight = new SolidColorBrush(Windows.UI.Color.FromArgb(0x18, 0x00, 0x00, 0x00));
        s_cardDark = new SolidColorBrush(Windows.UI.Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
        s_dividerLight = new SolidColorBrush(Windows.UI.Color.FromArgb(0x0F, 0x00, 0x00, 0x00));
        s_dividerDark = new SolidColorBrush(Windows.UI.Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));

        s_shellSolidLight = new SolidColorBrush();
        s_shellSolidDark = new SolidColorBrush();

        s_wellLight = new SolidColorBrush();
        s_wellHoverLight = new SolidColorBrush();
        s_wellFocusLight = new SolidColorBrush();
        s_wellDark = new SolidColorBrush();
        s_wellHoverDark = new SolidColorBrush();
        s_wellFocusDark = new SolidColorBrush();

        s_elevatedTransLight = new SolidColorBrush();
        s_elevatedSolidLight = new SolidColorBrush();
        s_elevatedTransDark = new SolidColorBrush();
        s_elevatedSolidDark = new SolidColorBrush();
        s_popoverTransLight = new SolidColorBrush();
        s_popoverSolidLight = new SolidColorBrush();
        s_popoverTransDark = new SolidColorBrush();
        s_popoverSolidDark = new SolidColorBrush();

        s_settingsCardLight = new SolidColorBrush();
        s_settingsCardDark = new SolidColorBrush();
        s_recessedLight = new SolidColorBrush();
        s_recessedDark = new SolidColorBrush();
        s_segActiveLight = new SolidColorBrush();
        s_segActiveDark = new SolidColorBrush();

        s_toggleHoverLight = new SolidColorBrush(Windows.UI.Color.FromArgb(0x0B, 0x00, 0x00, 0x00));
        s_togglePressLight = new SolidColorBrush(Windows.UI.Color.FromArgb(0x13, 0x00, 0x00, 0x00));
        s_toggleHoverDark = new SolidColorBrush(Windows.UI.Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));
        s_togglePressDark = new SolidColorBrush(Windows.UI.Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
        s_toggleCheckedFgLight = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x14, 0x15, 0x18));
        s_toggleCheckedFgDark = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));

        s_listSelBgLight = new SolidColorBrush();
        s_listSelHoverLight = new SolidColorBrush();
        s_listSelBgDark = new SolidColorBrush();
        s_listSelHoverDark = new SolidColorBrush();

        s_accentLight = new SolidColorBrush();
        s_accentLightHover = new SolidColorBrush();
        s_accentLightPressed = new SolidColorBrush();
        s_accentDark = new SolidColorBrush();
        s_accentDarkHover = new SolidColorBrush();
        s_accentDarkPressed = new SolidColorBrush();
        s_textOnAccentLight = new SolidColorBrush();
        s_textOnAccentDark = new SolidColorBrush();

        s_toggleCheckedBgLight = new SolidColorBrush();
        s_toggleCheckedHoverLight = new SolidColorBrush();
        s_toggleCheckedPressLight = new SolidColorBrush();
        s_toggleCheckedBorderLight = new SolidColorBrush();
        s_toggleCheckedBgDark = new SolidColorBrush();
        s_toggleCheckedHoverDark = new SolidColorBrush();
        s_toggleCheckedPressDark = new SolidColorBrush();
        s_toggleCheckedBorderDark = new SolidColorBrush();

        s_keycapBgLight = new SolidColorBrush();
        s_keycapBgDark = new SolidColorBrush();
        s_keycapFgLight = new SolidColorBrush(Windows.UI.Color.FromArgb(0xB8, 0x1A, 0x1A, 0x1E));
        s_keycapFgDark = new SolidColorBrush(Windows.UI.Color.FromArgb(0xD4, 0xFF, 0xFF, 0xFF));

        s_shellAcrylicLight = new SolidColorBrush();
        s_shellAcrylicDark = new SolidColorBrush();
        // In-app acrylic (blurs what is behind it inside the window, e.g. the page). Luminosity values follow WinUI's own
        // AcrylicInAppFillColorDefault; the large drawer is a touch thicker than menus (bigger surfaces read heavier).
        s_popoverAcrylicLight = new AcrylicBrush { TintOpacity = 0.15, TintLuminosityOpacity = 0.85 };
        s_popoverAcrylicDark = new AcrylicBrush { TintOpacity = 0.15, TintLuminosityOpacity = 0.96 };
        s_panelAcrylicLight = new AcrylicBrush { TintOpacity = 0.25, TintLuminosityOpacity = 0.90 };
        s_panelAcrylicDark = new AcrylicBrush { TintOpacity = 0.25, TintLuminosityOpacity = 0.97 };

        // Glass is thinner than Fluent's acrylic (more of what is behind shows), but the luminosity stays mostly the panel's
        // own, so white text keeps its contrast even over a white page. Big text panels are a touch thicker than the toolbar.
        s_glassPanelLight = new AcrylicBrush { TintOpacity = 0.18, TintLuminosityOpacity = 0.72 };
        s_glassPanelDark = new AcrylicBrush { TintOpacity = 0.50, TintLuminosityOpacity = 0.88 };
        s_glassFloatLight = new AcrylicBrush { TintOpacity = 0.12, TintLuminosityOpacity = 0.52 };
        s_glassFloatDark = new AcrylicBrush { TintOpacity = 0.42, TintLuminosityOpacity = 0.84 };
        s_glassMenuLight = new AcrylicBrush { TintOpacity = 0.25, TintLuminosityOpacity = 0.72 };
        s_glassMenuDark = new AcrylicBrush { TintOpacity = 0.55, TintLuminosityOpacity = 0.90 };
        s_glassFillDark = new SolidColorBrush();
        s_glassFillDarkHover = new SolidColorBrush();
        s_glassFillDarkPressed = new SolidColorBrush();
        s_glassInk = new SolidColorBrush();
        s_shellTintLight = new SolidColorBrush();
        s_shellTintDark = new SolidColorBrush();
        s_shellTintAcrylicLight = new SolidColorBrush();
        s_shellTintAcrylicDark = new SolidColorBrush();

        SyncBrushColors();
    }

    private static Windows.UI.Color WithAlpha(uint argb, byte alpha) =>
        Windows.UI.Color.FromArgb(alpha, (byte)((argb >> 16) & 0xFF), (byte)((argb >> 8) & 0xFF), (byte)(argb & 0xFF));

    private static Windows.UI.Color Nudge(uint argb, int delta)
    {
        int r = Math.Clamp(((int)(argb >> 16) & 0xFF) + delta, 0, 255);
        int g = Math.Clamp(((int)(argb >> 8) & 0xFF) + delta, 0, 255);
        int b = Math.Clamp(((int)argb & 0xFF) + delta, 0, 255);
        return Windows.UI.Color.FromArgb(0xFF, (byte)r, (byte)g, (byte)b);
    }

    private static void SyncBrushColors()
    {
        s_accentLight.Color = Colors2D.From(s_theme.PrimaryLight);
        s_accentLightHover.Color = Colors2D.From(s_theme.PrimaryLightHover);
        s_accentLightPressed.Color = Colors2D.From(s_theme.PrimaryLightPressed);
        s_accentDark.Color = Colors2D.From(s_theme.PrimaryDark);
        s_accentDarkHover.Color = Colors2D.From(s_theme.PrimaryDarkHover);
        s_accentDarkPressed.Color = Colors2D.From(s_theme.PrimaryDarkPressed);

        s_textOnAccentLight.Color = IsLightColor(s_theme.PrimaryLight) ? s_darkFg.Color : s_whiteFg.Color;
        s_textOnAccentDark.Color = IsLightColor(s_theme.PrimaryDark) ? s_darkFg.Color : s_whiteFg.Color;

        s_toggleCheckedBgLight.Color = WithAlpha(s_theme.PrimaryLight, 0x16);
        s_toggleCheckedHoverLight.Color = WithAlpha(s_theme.PrimaryLight, 0x22);
        s_toggleCheckedPressLight.Color = WithAlpha(s_theme.PrimaryLight, 0x2C);
        s_toggleCheckedBorderLight.Color = WithAlpha(s_theme.PrimaryLight, 0x3A);

        s_toggleCheckedBgDark.Color = WithAlpha(s_theme.PrimaryDark, 0x24);
        s_toggleCheckedHoverDark.Color = WithAlpha(s_theme.PrimaryDark, 0x32);
        s_toggleCheckedPressDark.Color = WithAlpha(s_theme.PrimaryDark, 0x3E);
        s_toggleCheckedBorderDark.Color = WithAlpha(s_theme.PrimaryDark, 0x48);

        s_listSelBgLight.Color = WithAlpha(s_theme.PrimaryLight, 0x13);
        s_listSelHoverLight.Color = WithAlpha(s_theme.PrimaryLight, 0x1D);
        s_listSelBgDark.Color = WithAlpha(s_theme.PrimaryDark, 0x1E);
        s_listSelHoverDark.Color = WithAlpha(s_theme.PrimaryDark, 0x2A);

        // Tier 1: Shell frame (TitleBar, Navigator, SectionTabs, Dialog base)
        s_shellSolidLight.Color = Colors2D.From(s_theme.ShellLight);
        s_shellSolidDark.Color = Colors2D.From(s_theme.ShellDark);

        // Tier 2: Input & control wells (SearchPill, FilterBox, TextBox, ComboBox)
        s_wellLight.Color = Colors2D.From(s_theme.WellLight);
        s_wellHoverLight.Color = Nudge(s_theme.WellLight, -6);
        s_wellFocusLight.Color = Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
        s_wellDark.Color = Colors2D.From(s_theme.WellDark);
        s_wellHoverDark.Color = Nudge(s_theme.WellDark, +8);
        s_wellFocusDark.Color = Nudge(s_theme.WellDark, +12);

        // Tier 3: Elevated floating chrome (Toolbar, SelectionBar, PageMinimap)
        s_elevatedTransLight.Color = WithAlpha(s_theme.SurfaceLight, 0xF4);
        s_elevatedSolidLight.Color = Colors2D.From(s_theme.SurfaceLight);
        s_elevatedTransDark.Color = WithAlpha(s_theme.SurfaceDark, 0xF4);
        s_elevatedSolidDark.Color = Colors2D.From(s_theme.SurfaceDark);

        // Tier 4: Popovers, menus, modals & toasts
        s_popoverTransLight.Color = WithAlpha(s_theme.PopoverLight, 0xFC);
        s_popoverSolidLight.Color = Colors2D.From(s_theme.PopoverLight);
        s_popoverTransDark.Color = WithAlpha(s_theme.PopoverDark, 0xFA);
        s_popoverSolidDark.Color = Colors2D.From(s_theme.PopoverDark);

        // Settings cards, recessed segmented tracks & active pills derived from the same palette
        s_settingsCardLight.Color = Colors2D.From(s_theme.WellLight);
        s_settingsCardDark.Color = Colors2D.From(s_theme.WellDark);
        s_recessedLight.Color = Nudge(s_theme.ShellLight, -10);
        s_recessedDark.Color = Nudge(s_theme.ShellDark, -6);
        s_segActiveLight.Color = Colors2D.From(s_theme.PopoverLight);
        s_segActiveDark.Color = Colors2D.From(s_theme.PopoverDark);

        s_keycapBgLight.Color = Nudge(s_theme.ShellLight, -4);
        s_keycapBgDark.Color = Nudge(s_theme.PopoverDark, +6);

        // Acrylic chrome: a light wash only, so the blurred desktop reads through but the shell keeps its accent hue.
        s_shellAcrylicLight.Color = WithAlpha(s_theme.ShellLight, 0x30);
        s_shellAcrylicDark.Color = WithAlpha(s_theme.ShellDark, 0x3C);
        SyncAcrylic(s_popoverAcrylicLight, s_theme.PopoverLight);
        SyncAcrylic(s_popoverAcrylicDark, s_theme.PopoverDark);
        SyncAcrylic(s_panelAcrylicLight, s_theme.ShellLight);
        SyncAcrylic(s_panelAcrylicDark, s_theme.ShellDark);

        s_shellTintLight.Color = WithAlpha(s_theme.ShellLight, 0xD0);
        s_shellTintDark.Color = WithAlpha(s_theme.ShellDark, 0xD0);
        // Acrylic keeps more see-through (the desktop shows), but enough of the chosen hue to read as one surface.
        s_shellTintAcrylicLight.Color = WithAlpha(s_theme.ShellLight, 0x99);
        s_shellTintAcrylicDark.Color = WithAlpha(s_theme.ShellDark, 0xA6);
        SyncGlassOrFluentNeutrals();
    }

    /// <summary>
    /// Hairlines, hover washes, wells and tracks: Fluent's values, or Glass's when that style is on. These brushes are shared
    /// objects every control already holds, so changing their colors here restyles the whole window in place.
    /// </summary>
    private static void SyncGlassOrFluentNeutrals()
    {
        static Windows.UI.Color C(uint argb) => Colors2D.From(argb);
        var g = s_glassColors;
        if (!s_glass)
        {
            s_subtleLight.Color = C(0x12000000); s_subtleDark.Color = C(0x14FFFFFF);
            s_cardLight.Color = C(0x18000000); s_cardDark.Color = C(0x1FFFFFFF);
            s_dividerLight.Color = C(0x0F000000); s_dividerDark.Color = C(0x14FFFFFF);
            s_toggleHoverLight.Color = C(0x0B000000); s_togglePressLight.Color = C(0x13000000);
            s_toggleHoverDark.Color = C(0x10FFFFFF); s_togglePressDark.Color = C(0x18FFFFFF);
            s_whiteFg.Color = C(0xFFF5F5F7); s_darkFg.Color = C(0xFF141518);
            return;
        }
        // Edges: the spec's 20 % white glass rim on dark, a frosted white rim on light; inputs keep a faint ink hairline.
        s_subtleLight.Color = C(g.HairlineLight); s_subtleDark.Color = C(0x1FFFFFFF);
        s_cardLight.Color = C(g.EdgeLight); s_cardDark.Color = C(GlassPalette.EdgeDark);
        s_dividerLight.Color = C(0x120B1020); s_dividerDark.Color = C(0x1AFFFFFF);
        // Hover is the spec's button:hover step (glass 20 % to 30 % white), scaled down for chromeless buttons.
        s_toggleHoverLight.Color = C(0x0F0B1020); s_togglePressLight.Color = C(0x180B1020);
        s_toggleHoverDark.Color = C(GlassPalette.HoverDark); s_togglePressDark.Color = C(0x0DFFFFFF);
        s_whiteFg.Color = C(GlassPalette.TextDark); s_darkFg.Color = C(g.TextLight);
        s_glassInk!.Color = C(g.TextLight);
        s_glassFillDark.Color = C(g.AccentFillDark); s_glassFillDarkHover.Color = C(g.AccentFillDarkHover); s_glassFillDarkPressed.Color = C(g.AccentFillDarkPressed);
        // Wells are glass too: a frosted white layer on dark glass, a milky one on light glass; focused wells settle opaque.
        s_wellLight.Color = C(0x8CFFFFFF); s_wellHoverLight.Color = C(0xC7FFFFFF); s_wellFocusLight.Color = C(0xFFFFFFFF);
        s_wellDark.Color = C(0x1CFFFFFF); s_wellHoverDark.Color = C(0x29FFFFFF); s_wellFocusDark.Color = C(g.ShellDark);
        s_settingsCardLight.Color = C(0x8CFFFFFF); s_settingsCardDark.Color = C(0x12FFFFFF);
        s_recessedLight.Color = C(0x4DFFFFFF); // a frosted inner layer, lighter than the pane (never a gray well) s_recessedDark.Color = C(0x33000000);
        s_segActiveLight.Color = C(0xFFFFFFFF); s_segActiveDark.Color = C(GlassPalette.Glass);
        s_keycapBgLight.Color = C(0x99FFFFFF); s_keycapBgDark.Color = C(0x1FFFFFFF);
        s_elevatedTransLight.Color = WithAlpha(g.PanelLight, 0xE6); s_elevatedTransDark.Color = WithAlpha(g.PanelDark, 0xE6);
        s_popoverTransLight.Color = WithAlpha(g.PopoverLight, 0xF2); s_popoverTransDark.Color = WithAlpha(g.PopoverDark, 0xF2);
        // Light: a selected row is a brighter frosted chip (white) marked by the accent bar, not a gray-ish tint, so dimmed
        // row text only gains contrast.
        s_listSelBgLight.Color = C(0x99FFFFFF); s_listSelHoverLight.Color = C(0xBFFFFFFF);
        // Dark selections and checked tools tint with the deeper fill hue: a pale accent's bright stroke color would lift the
        // row enough to pull dimmed text under 4.5:1.
        s_listSelBgDark.Color = WithAlpha(g.AccentFillDark, 0x2C); s_listSelHoverDark.Color = WithAlpha(g.AccentFillDark, 0x36);
        s_toggleCheckedBgDark.Color = WithAlpha(g.AccentFillDark, 0x38); s_toggleCheckedHoverDark.Color = WithAlpha(g.AccentFillDark, 0x46);
        s_toggleCheckedPressDark.Color = WithAlpha(g.AccentFillDark, 0x52); s_toggleCheckedBorderDark.Color = WithAlpha(g.AccentStrokeDark, 0x60);
        SyncAcrylic(s_glassPanelLight, g.PanelLight);
        SyncAcrylic(s_glassPanelDark, g.PanelDark);
        SyncAcrylic(s_glassFloatLight, g.PanelLight);
        SyncAcrylic(s_glassFloatDark, g.PanelDark);
        SyncAcrylic(s_glassMenuLight, g.PopoverLight);
        SyncAcrylic(s_glassMenuDark, g.PopoverDark);
    }

    private static SolidColorBrush? s_glassInk;
    /// <summary>
    /// Glass light theme: the ink panels hand down to their plain text. Nib dims secondary text with Opacity 0.6, and
    /// WinUI's default near-black (#E4000000) at 60 % falls just under 4.5:1 on light glass; the deep navy ink keeps it at AA.
    /// </summary>
    public static SolidColorBrush GlassInk() { EnsureBrushes(); return s_glassInk!; }

    /// <summary>True while the Glass visual style is showing (see <see cref="VisualStyleRules"/>).</summary>
    public static bool Glass => s_glass;

    /// <summary>
    /// Switches the visual style. Call before <see cref="ApplyUserTheme"/>: under Glass (Aurora) the window passes
    /// <paramref name="colors"/>.Theme, built from the person's accent, instead of the Fluent accent/wallpaper theme.
    /// </summary>
    private static bool s_customAccent;
    private static SolidColorBrush s_shellTintLight = null!, s_shellTintDark = null!, s_shellTintAcrylicLight = null!, s_shellTintAcrylicDark = null!;

    /// <summary>
    /// The accent does not follow Windows (Settings > Look & layout > Accent color is Wallpaper or Custom): primary buttons, which
    /// WinUI otherwise colors from the Windows accent in its own dictionary, get Nib's accent, and the see-through top bar
    /// gets a wash of the chosen hue (<see cref="ShellChrome"/>), since Mica itself can only follow Windows and the wallpaper.
    /// </summary>
    public static void SetCustomAccent(bool custom) => s_customAccent = custom;

    public static void SetStyle(bool glass, GlassColors colors)
    {
        s_glass = glass;
        s_glassColors = colors;
    }

    /// <summary>The Aurora palette in use (follows the Windows accent).</summary>
    public static GlassColors GlassColors => s_glassColors;

    /// <summary>Corner radius of a floating surface: Glass rounds them further.</summary>
    public static double PanelRadius(double fluent, double glass) => s_glass ? glass : fluent;

    /// <summary>The deep backdrop behind the window chrome under Glass (135 degree gradient). <paramref name="alpha"/> lets Mica show faintly.</summary>
    public static LinearGradientBrush GlassBackdrop(bool dark, byte alpha)
    {
        var b = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1) };
        uint a = (uint)alpha << 24;
        b.GradientStops.Add(new GradientStop { Color = Colors2D.From(a | ((dark ? s_glassColors.BackdropDarkStart : s_glassColors.BackdropLightStart) & 0xFFFFFFu)), Offset = 0 });
        b.GradientStops.Add(new GradientStop { Color = Colors2D.From(a | ((dark ? s_glassColors.BackdropDarkMid : s_glassColors.BackdropLightMid) & 0xFFFFFFu)), Offset = 0.5 });
        b.GradientStops.Add(new GradientStop { Color = Colors2D.From(a | ((dark ? s_glassColors.BackdropDarkEnd : s_glassColors.BackdropLightEnd) & 0xFFFFFFu)), Offset = 1 });
        return b;
    }

    /// <summary>One blurred color orb of the Glass backdrop: <paramref name="argb"/> at the center, gone at the radius.</summary>
    public static RadialGradientBrush GlassOrb(uint argb)
    {
        var b = new RadialGradientBrush { MappingMode = BrushMappingMode.Absolute };
        b.GradientStops.Add(new GradientStop { Color = Colors2D.From(argb), Offset = 0 });
        b.GradientStops.Add(new GradientStop { Color = Colors2D.From(argb & 0x00FFFFFFu), Offset = 1 });
        return b;
    }

    /// <summary>The edge a glass panel shows while keyboard focus is inside it (3:1 against the panel).</summary>
    public static uint GlassFocusEdgeArgb(bool dark) => dark ? GlassPalette.EdgeFocusDark : s_glassColors.EdgeFocusLight;

    private static void SyncAcrylic(AcrylicBrush b, uint argb)
    {
        var c = Colors2D.From(argb);
        b.TintColor = c;
        b.FallbackColor = c; // used automatically when Windows transparency effects are off or the window is inactive
    }

    /// <summary>
    /// Sets the window material every chrome surface follows. <paramref name="solidOverlays"/> (low-end hardware, battery
    /// saver) keeps transient surfaces solid even under Acrylic, since in-app blur costs GPU fill-rate.
    /// </summary>
    public static void SetMaterial(BackdropKind material, bool solidOverlays)
    {
        s_material = material;
        s_solidOverlays = solidOverlays;
    }

    /// <summary>True when large panels (the navigator) render as in-app acrylic: only under the Acrylic material.</summary>
    public static bool AcrylicSurfaces => s_material == BackdropKind.Acrylic && !s_solidOverlays;

    /// <summary>
    /// True when transient, light-dismiss surfaces (menus, flyouts, the command palette) render as in-app acrylic. That is
    /// Windows 11's own rule for menus, so it holds under Mica and Mica Alt too; only the Solid material and the low-end
    /// solid-overlay mode keep them opaque. Menus used to be opaque under Mica, which made them feel heavy and unlike the
    /// system's own context menus.
    /// </summary>
    public static bool AcrylicTransients => s_material != BackdropKind.None && !s_solidOverlays;

    /// <summary>
    /// Window chrome that sits directly on the system backdrop (title bar, section tabs):
    /// <list type="bullet">
    /// <item>Mica / Mica Alt: fully clear: the wallpaper-tinted material IS the surface (as in Windows Settings).</item>
    /// <item>Acrylic: a light wash over the blurred desktop, so the translucency is actually visible.</item>
    /// <item>Solid: the opaque shell color.</item>
    /// </list>
    /// </summary>
    public static Brush ShellChrome(bool dark)
    {
        EnsureBrushes();
        if (s_glass) return s_clear; // the deep backdrop and its orbs are the chrome
        return s_material switch
        {
            BackdropKind.None => dark ? s_shellSolidDark : s_shellSolidLight,
            BackdropKind.Acrylic when s_customAccent => dark ? s_shellTintAcrylicDark : s_shellTintAcrylicLight,
            BackdropKind.Acrylic => dark ? s_shellAcrylicDark : s_shellAcrylicLight,
            // Mica tints from the Windows accent and wallpaper only. With another accent a wash of the shell color (which
            // carries the chosen hue, like the navigator beside it) sits over it, thin enough that Mica's grain still shows.
            _ when s_customAccent => dark ? s_shellTintDark : s_shellTintLight,
            _ => s_clear,
        };
    }

    /// <summary>
    /// The navigator's surface, identical whether it is pinned beside the page or floating over it: frosted acrylic under
    /// Acrylic, the opaque shell color otherwise. It used to be clear when pinned (so Mica's wallpaper tint showed through)
    /// and the neutral shell color when floating (Mica can't show through the page), so pinning visibly changed the pane's
    /// hue and brightness. One brush for both modes keeps the pane a stable object.
    /// </summary>
    public static Brush NavigatorPane(bool dark)
    {
        EnsureBrushes();
        if (s_glass && !s_solidOverlays) return dark ? s_glassPanelDark : s_glassPanelLight;
        if (AcrylicSurfaces) return dark ? s_panelAcrylicDark : s_panelAcrylicLight;
        return dark ? s_shellSolidDark : s_shellSolidLight;
    }

    private static readonly LinearGradientBrush?[] s_paneShadows = new LinearGradientBrush?[4];

    /// <summary>
    /// Soft shadow that falls from a floating side pane onto the page (darkest at the pane edge, gone 18 px out). Dark theme
    /// needs a deeper shade to read against dark paper. <paramref name="paneOnRight"/> flips it to fall leftwards.
    /// </summary>
    public static LinearGradientBrush PaneEdgeShadow(bool dark, bool paneOnRight)
    {
        int i = (dark ? 2 : 0) + (paneOnRight ? 1 : 0);
        if (s_paneShadows[i] is { } cached) return cached;
        byte a = dark ? (byte)0x4C : (byte)0x16;
        var b = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(paneOnRight ? 1 : 0, 0.5),
            EndPoint = new Windows.Foundation.Point(paneOnRight ? 0 : 1, 0.5),
        };
        b.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(a, 0, 0, 0), Offset = 0 });
        b.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb((byte)(a / 3), 0, 0, 0), Offset = 0.35 });
        b.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0, 0, 0, 0), Offset = 1 });
        return s_paneShadows[i] = b;
    }

    /// <summary>Transient popover over the page (command palette): acrylic under Acrylic, else the regular popover surface.</summary>
    public static Brush FloatingPopover(bool dark, bool solid)
    {
        EnsureBrushes();
        if (s_glass && !solid && !s_solidOverlays) return dark ? s_glassMenuDark : s_glassMenuLight;
        if (AcrylicTransients && !solid) return dark ? s_popoverAcrylicDark : s_popoverAcrylicLight;
        return PopoverSurface(dark, solid);
    }

    /// <summary>Updates all dynamic token brushes in-place on the UI thread when Windows accent or wallpaper colors change.</summary>
    public static void ApplyUserTheme(DynamicThemeMath.UserColorTheme theme)
    {
        s_theme = theme;
        EnsureBrushes();
        SyncBrushColors();
    }

    public static SolidColorBrush SubtleBorder(bool dark) { EnsureBrushes(); return dark ? s_subtleDark : s_subtleLight; }
    public static SolidColorBrush CardBorder(bool dark) { EnsureBrushes(); return dark ? s_cardDark : s_cardLight; }
    public static SolidColorBrush RowDivider(bool dark) { EnsureBrushes(); return dark ? s_dividerDark : s_dividerLight; }
    public static SolidColorBrush SwatchRing(bool dark) { EnsureBrushes(); return dark ? s_swatchRingDark : s_swatchRingLight; }
    public static SolidColorBrush PrimaryText(bool dark) { EnsureBrushes(); return dark ? s_whiteFg : s_darkFg; }

    public static uint AccentArgb(bool dark) => dark ? s_theme.PrimaryDark : s_theme.PrimaryLight;
    public static uint SecondaryAccentArgb(bool dark) => dark ? s_theme.SecondaryDark : s_theme.SecondaryLight;
    public static uint DeskArgb(bool dark) => dark ? s_theme.DeskDark : s_theme.DeskLight;
    public static uint PaperDarkArgb() => s_theme.PaperDark;
    public static Windows.UI.Color AccentColor(bool dark) => Colors2D.From(AccentArgb(dark));
    public static Windows.UI.Color SecondaryAccentColor(bool dark) => Colors2D.From(SecondaryAccentArgb(dark));

    public static SolidColorBrush AccentBrush(bool dark) { EnsureBrushes(); return dark ? s_accentDark : s_accentLight; }
    /// <summary>Accent-colored words: on dark surfaces lighter than the accent itself, so they read as well as the text next to them.</summary>
    public static SolidColorBrush AccentText(bool dark)
    {
        var a = AccentColor(dark);
        if (!dark) return new SolidColorBrush(a);
        static byte Up(byte v) => (byte)(v + (255 - v) * 0.45);
        return new SolidColorBrush(Windows.UI.Color.FromArgb(255, Up(a.R), Up(a.G), Up(a.B)));
    }
    public static SolidColorBrush AccentSubtleFill(bool dark) { EnsureBrushes(); return dark ? s_toggleCheckedBgDark : s_toggleCheckedBgLight; }

    /// <summary>Unified input/search well surface shared by SearchPill, Navigator FilterBox, Settings SearchBox, TextBox, and ComboBox.</summary>
    public static SolidColorBrush InputWell(bool dark, bool hovered = false)
    {
        EnsureBrushes();
        return dark ? (hovered ? s_wellHoverDark : s_wellDark) : (hovered ? s_wellHoverLight : s_wellLight);
    }

    /// <summary>The focused input well (TextBox focus state), for hand-built editable frames such as the inline page title.</summary>
    public static SolidColorBrush InputWellFocused(bool dark) { EnsureBrushes(); return dark ? s_wellFocusDark : s_wellFocusLight; }

    /// <summary>The one hover wash every ghost button, list row and hand-built hover frame uses.</summary>
    public static SolidColorBrush HoverFill(bool dark) { EnsureBrushes(); return dark ? s_toggleHoverDark : s_toggleHoverLight; }

    private static SolidColorBrush? s_neutralDivider;
    /// <summary>
    /// Theme-neutral hairline (12% mid-gray) for dividers inside surfaces that are built once and not re-themed
    /// (flyout previews, selection bar, swatch rings). Reads correctly on light and dark surfaces alike.
    /// </summary>
    public static SolidColorBrush NeutralDivider() =>
        s_neutralDivider ??= new SolidColorBrush(Windows.UI.Color.FromArgb(0x20, 0x80, 0x80, 0x80));

    public static Brush ElevatedSurface(bool dark, bool solid)
    {
        EnsureBrushes();
        if (s_glass && !solid && !s_solidOverlays) return dark ? s_glassFloatDark : s_glassFloatLight;
        return dark ? (solid ? s_elevatedSolidDark : s_elevatedTransDark) : (solid ? s_elevatedSolidLight : s_elevatedTransLight);
    }

    public static SolidColorBrush PopoverSurface(bool dark, bool solid)
    {
        EnsureBrushes();
        return dark ? (solid ? s_popoverSolidDark : s_popoverTransDark) : (solid ? s_popoverSolidLight : s_popoverTransLight);
    }

    public static SolidColorBrush SettingsCardBackground(bool dark) { EnsureBrushes(); return dark ? s_settingsCardDark : s_settingsCardLight; }
    public static SolidColorBrush RecessedTrack(bool dark) { EnsureBrushes(); return dark ? s_recessedDark : s_recessedLight; }
    public static SolidColorBrush SegmentedActivePill(bool dark) { EnsureBrushes(); return dark ? s_segActiveDark : s_segActiveLight; }

    public static bool IsLightColor(uint argb)
    {
        byte r = (byte)((argb >> 16) & 0xFF);
        byte g = (byte)((argb >> 8) & 0xFF);
        byte b = (byte)(argb & 0xFF);
        return (0.299 * r + 0.587 * g + 0.114 * b) > 150.0;
    }

    // =====================================================================================================
    // Theme-correct resource writing
    // -----------------------------------------------------------------------------------------------------
    // The helpers below used to write ONE theme's brush into a control's flat Resources, picked by a `dark` flag.
    // Two failure modes followed, both visible on screen:
    //  * Switching Light/Dark while a control exists: its template had already resolved the old brush and a later
    //    flat-dictionary write is never re-resolved (light theme kept dark's 36%-white disabled undo/redo glyphs, and a
    //    black navigator filter box).
    //  * Reading ActualTheme before a flyout is attached returns the SYSTEM theme, not Nib's (the pen flyout's selected
    //    nib got dark theme's white label on a light pill).
    // Now every theme-dependent key is written to BOTH ThemeDictionaries ("Light", "Dark"/"Default"); the framework
    // re-resolves them itself whenever a control's actual theme changes, so the `dark` arguments no longer matter for
    // correctness (kept for API compatibility). Brushes stay the shared, in-place-mutated token objects, so accent and
    // wallpaper changes still propagate live, and repeat calls are reference-equal no-ops.
    // =====================================================================================================

    private static ResourceDictionary ThemeDictionary(ResourceDictionary r, string theme)
    {
        if (r.ThemeDictionaries.TryGetValue(theme, out var existing) && existing is ResourceDictionary d) return d;
        d = new ResourceDictionary();
        r.ThemeDictionaries[theme] = d;
        return d;
    }

    private static void SetIfChanged(ResourceDictionary d, string key, object value)
    {
        if (d.TryGetValue(key, out var cur) && ReferenceEquals(cur, value)) return;
        d[key] = value;
    }

    /// <summary>
    /// Writes a theme-dependent brush pair into the element's ThemeDictionaries. Never touches the element's flat entries:
    /// an earlier version called ContainsKey + Remove on the live dictionary when a key moved between flat and themed
    /// (navigator / palette segmented tabs switching active ↔ inactive). On a WinRT ResourceDictionary ContainsKey also
    /// sees theme-dictionary keys, so Remove hit a key that was not in the flat map and threw, crashing the app on the
    /// first click of Recent / Starred / Tags. Every key managed here now lives ONLY in theme dictionaries.
    /// Styling must never take the app down: a failure leaves the previous brush and is reported to the debugger.
    /// </summary>
    private static void SetThemed(ResourceDictionary r, string key, Brush light, Brush dark)
    {
        try
        {
            SetIfChanged(ThemeDictionary(r, "Light"), key, light);
            SetIfChanged(ThemeDictionary(r, "Dark"), key, dark);
            SetIfChanged(ThemeDictionary(r, "Default"), key, dark); // WinUI's name for the dark dictionary
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine($"DesignTokens: could not set {key}: {e.Message}");
        }
    }

    /// <summary>Drops a key this class added to an element's theme dictionaries (only ever from the theme dictionaries).</summary>
    private static void RemoveThemed(ResourceDictionary r, string key)
    {
        foreach (var theme in s_themeNames)
        {
            try
            {
                if (r.ThemeDictionaries.TryGetValue(theme, out var o) && o is ResourceDictionary d && d.TryGetValue(key, out _))
                    d.Remove(key);
            }
            catch (Exception e) { System.Diagnostics.Debug.WriteLine($"DesignTokens: could not remove {key}: {e.Message}"); }
        }
    }

    private static readonly string[] s_themeNames = { "Light", "Dark", "Default" };

    /// <summary>Theme-independent value (transparent, etc.): the same brush in both theme dictionaries, so a key never
    /// exists as a flat entry and themed at once (that mix is what forced the old Remove).</summary>
    private static void SetFlat(ResourceDictionary r, string key, Brush value) => SetThemed(r, key, value, value);

    /// <summary>
    /// Styles chromeless icon/utility buttons uniformly across Toolbar, TitleBar, Navigator, and SelectionBar:
    /// subtle hover/press feedback and transparent disabled background (eliminating WinUI's opaque gray disabled box).
    /// </summary>
    public static void ApplyGhostButtonResources(ButtonBase b, bool dark)
    {
        EnsureBrushes();
        var r = b.Resources;
        SetFlat(r, "ButtonBackground", s_clear);
        SetThemed(r, "ButtonBackgroundPointerOver", s_toggleHoverLight, s_toggleHoverDark);
        SetThemed(r, "ButtonBackgroundPressed", s_togglePressLight, s_togglePressDark);
        SetFlat(r, "ButtonBackgroundDisabled", s_clear);
        SetFlat(r, "ButtonBorderBrush", s_clear);
        SetFlat(r, "ButtonBorderBrushPointerOver", s_clear);
        SetFlat(r, "ButtonBorderBrushPressed", s_clear);
        SetFlat(r, "ButtonBorderBrushDisabled", s_clear);
        SetThemed(r, "ButtonForegroundDisabled", s_disabledFgLight, s_disabledFgDark);
    }

    /// <summary>Keeps wrapper buttons (like QuickSwitchButton) completely chromeless in all visual states.</summary>
    public static void ApplyChromelessButtonResources(ButtonBase b)
    {
        EnsureBrushes();
        var r = b.Resources;
        r["ButtonBackground"] = s_clear;
        r["ButtonBackgroundPointerOver"] = s_clear;
        r["ButtonBackgroundPressed"] = s_clear;
        r["ButtonBackgroundDisabled"] = s_clear;
        r["ButtonBorderBrush"] = s_clear;
        r["ButtonBorderBrushPointerOver"] = s_clear;
        r["ButtonBorderBrushPressed"] = s_clear;
        r["ButtonBorderBrushDisabled"] = s_clear;
    }

    /// <summary>Styles segmented-control tab buttons consistently across Normal, Hover, and Pressed states.</summary>
    public static void ApplySegmentedTabResources(ButtonBase b, bool dark, bool active)
    {
        EnsureBrushes();
        if (!active)
        {
            ApplyGhostButtonResources(b, dark);
            b.Background = s_clear;
            b.BorderBrush = s_clear;
            return;
        }
        var pill = SegmentedActivePill(dark);
        var border = SubtleBorder(dark);
        var r = b.Resources;
        SetThemed(r, "ButtonBackground", s_segActiveLight, s_segActiveDark);
        SetThemed(r, "ButtonBackgroundPointerOver", s_segActiveLight, s_segActiveDark);
        SetThemed(r, "ButtonBackgroundPressed", s_segActiveLight, s_segActiveDark);
        SetThemed(r, "ButtonBackgroundDisabled", s_segActiveLight, s_segActiveDark);
        SetThemed(r, "ButtonBorderBrush", s_subtleLight, s_subtleDark);
        SetThemed(r, "ButtonBorderBrushPointerOver", s_cardLight, s_cardDark);
        SetThemed(r, "ButtonBorderBrushPressed", s_subtleLight, s_subtleDark);
        SetThemed(r, "ButtonBorderBrushDisabled", s_subtleLight, s_subtleDark);
        // Local values for the resting state; callers re-run this on ActualThemeChanged.
        b.Background = pill;
        b.BorderBrush = border;
    }

    /// <summary>Applies a quiet tinted pill checked visual (tied dynamically to the active user accent) to a ToggleButton.</summary>
    public static void ApplySubtleToggleResources(ToggleButton b, bool dark, bool borderlessWhenChecked = false)
    {
        EnsureBrushes();
        var r = b.Resources;
        SetFlat(r, "ToggleButtonBackground", s_clear);
        SetThemed(r, "ToggleButtonBackgroundPointerOver", s_toggleHoverLight, s_toggleHoverDark);
        SetThemed(r, "ToggleButtonBackgroundPressed", s_togglePressLight, s_togglePressDark);
        SetFlat(r, "ToggleButtonBackgroundDisabled", s_clear);
        SetFlat(r, "ToggleButtonBorderBrush", s_clear);
        SetFlat(r, "ToggleButtonBorderBrushPointerOver", s_clear);
        SetFlat(r, "ToggleButtonBorderBrushPressed", s_clear);
        SetFlat(r, "ToggleButtonBorderBrushDisabled", s_clear);
        SetThemed(r, "ToggleButtonForegroundDisabled", s_disabledFgLight, s_disabledFgDark);

        SetThemed(r, "ToggleButtonBackgroundChecked", s_toggleCheckedBgLight, s_toggleCheckedBgDark);
        SetThemed(r, "ToggleButtonBackgroundCheckedPointerOver", s_toggleCheckedHoverLight, s_toggleCheckedHoverDark);
        SetThemed(r, "ToggleButtonBackgroundCheckedPressed", s_toggleCheckedPressLight, s_toggleCheckedPressDark);
        foreach (var key in s_checkedBorderKeys)
        {
            if (borderlessWhenChecked) SetThemed(r, key, s_clear, s_clear);
            else SetThemed(r, key, s_toggleCheckedBorderLight, s_toggleCheckedBorderDark);
        }

        // Checked label/icon: near-black on the light pill, white on the dark pill — chosen per theme by the framework.
        SetThemed(r, "ToggleButtonForegroundChecked", s_toggleCheckedFgLight, s_toggleCheckedFgDark);
        SetThemed(r, "ToggleButtonForegroundCheckedPointerOver", s_toggleCheckedFgLight, s_toggleCheckedFgDark);
        SetThemed(r, "ToggleButtonForegroundCheckedPressed", s_toggleCheckedFgLight, s_toggleCheckedFgDark);
        b.BorderThickness = borderlessWhenChecked ? new Thickness(0) : new Thickness(1);
    }

    private static readonly string[] s_listForegroundKeys =
    {
        "ListViewItemForeground", "ListViewItemForegroundPointerOver", "ListViewItemForegroundPressed",
        "ListViewItemForegroundSelected", "ListViewItemForegroundSelectedPointerOver", "ListViewItemForegroundSelectedPressed",
    };

    private static readonly string[] s_checkedBorderKeys =
    {
        "ToggleButtonBorderBrushChecked", "ToggleButtonBorderBrushCheckedPointerOver", "ToggleButtonBorderBrushCheckedPressed",
    };

    /// <summary>Updates Application.Current.Resources so PopupRoot presenters (Flyout, MenuFlyout, ContentDialog) share the active theme palette.</summary>
    public static void ApplyApplicationResources(bool dark)
    {
        if (Application.Current?.Resources is { } appRes)
            ApplyThemeDictionary(appRes, dark);
    }

    /// <summary>
    /// Overrides WinUI 3 semantic accent, input, list, flyout, menu, and dialog resource keys on a root panel or dialog
    /// so every built-in control shares Nib's unified tonal hierarchy and blended Windows + wallpaper accent.
    /// </summary>
    public static void ApplyDynamicAccentResources(FrameworkElement target, bool dark)
        => ApplyThemeDictionary(target.Resources, dark);

    /// <summary>For content that is not in the window yet (a flyout being built): sets both themes' colors.</summary>
    public static void ApplyDynamicAccentResources(FrameworkElement target) => ApplyThemeDictionary(target.Resources, dark: false);

    private static void ApplyThemeDictionary(ResourceDictionary r, bool dark)
    {
        EnsureBrushes();
        // (light, dark) pairs; every one goes through SetThemed so a live theme switch re-resolves correctly.
        void T(string key, Brush light, Brush darkBrush) => SetThemed(r, key, light, darkBrush);
        Brush primL = s_accentLight, primD = s_accentDark;
        Brush hovL = s_accentLightHover, hovD = s_accentDarkHover;
        Brush prsL = s_accentLightPressed, prsD = s_accentDarkPressed;
        Brush onL = s_textOnAccentLight, onD = s_textOnAccentDark;
        // Fills that carry white text or glyphs. Fluent: the accent itself. Glass dark: #007AFF deepened (the bright stroke
        // blue would leave white text at 3.6:1).
        Brush fillD = s_glass ? s_glassFillDark : primD, fillHovD = s_glass ? s_glassFillDarkHover : hovD, fillPrsD = s_glass ? s_glassFillDarkPressed : prsD;
        if (s_glass) onD = s_whiteFg;

        // Core accent & primary buttons
        T("AccentFillColorDefaultBrush", primL, fillD);
        T("AccentFillColorSecondaryBrush", hovL, fillHovD);
        T("AccentFillColorTertiaryBrush", prsL, fillPrsD);
        T("TextOnAccentFillColorPrimary", onL, onD);
        T("TextOnAccentFillColorSecondary", onL, onD);

        // TextBox / FilterBox / Search inputs
        T("TextControlBackground", s_wellLight, s_wellDark);
        T("TextControlBackgroundPointerOver", s_wellHoverLight, s_wellHoverDark);
        T("TextControlBackgroundFocused", s_wellFocusLight, s_wellFocusDark);
        T("TextControlBorderBrush", s_subtleLight, s_subtleDark);
        T("TextControlBorderBrushPointerOver", s_cardLight, s_cardDark);
        T("TextControlBorderBrushFocused", primL, primD);

        // ComboBox
        T("ComboBoxBackground", s_wellLight, s_wellDark);
        T("ComboBoxBackgroundPointerOver", s_wellHoverLight, s_wellHoverDark);
        T("ComboBoxBackgroundPressed", s_wellHoverLight, s_wellHoverDark);
        T("ComboBoxBorderBrush", s_subtleLight, s_subtleDark);
        T("ComboBoxBorderBrushPointerOver", s_cardLight, s_cardDark);

        // ListView items (Navigator, CommandPalette, SectionTabs, Settings nav)
        T("ListViewItemBackgroundPointerOver", s_toggleHoverLight, s_toggleHoverDark);
        T("ListViewItemBackgroundPressed", s_togglePressLight, s_togglePressDark);
        T("ListViewItemBackgroundSelected", s_listSelBgLight, s_listSelBgDark);
        T("ListViewItemBackgroundSelectedPointerOver", s_listSelHoverLight, s_listSelHoverDark);
        T("ListViewItemBackgroundSelectedPressed", s_listSelHoverLight, s_listSelHoverDark);
        T("ListViewItemSelectionIndicatorBrush", primL, primD);
        T("ListViewItemSelectionIndicatorPointerOverBrush", hovL, hovD);
        T("ListViewItemSelectionIndicatorPressedBrush", prsL, prsD);
        // List rows stop Foreground inheritance, so Glass's deeper light-theme ink is handed to them here (see GlassInk).
        foreach (var (key, lightB, darkB) in new (string, Brush, Brush)[]
        {
            ("AccentButtonBackground", primL, fillD), ("AccentButtonBackgroundPointerOver", hovL, fillHovD), ("AccentButtonBackgroundPressed", prsL, fillPrsD),
            ("AccentButtonForeground", onL, onD), ("AccentButtonForegroundPointerOver", onL, onD), ("AccentButtonForegroundPressed", onL, onD),
        })
        {
            T(key, lightB, darkB); // always: WinUI's own accent button is a lighter shade than Nib's switches and sliders in dark mode
        }
        foreach (var key in s_listForegroundKeys)
        {
            if (s_glass) T(key, GlassInk(), s_whiteFg);
            else RemoveThemed(r, key); // back to WinUI's own row foreground under Fluent
        }

        // Flyouts & MenuFlyouts (ToolFlyouts, ViewMenu, ZoomMenu, Overflow, Context menus)
        // Menus and flyouts are acrylic like Windows 11's own, except under the Solid material / solid-overlay mode.
        Brush menuL = s_glass && !s_solidOverlays ? s_glassMenuLight : AcrylicTransients ? s_popoverAcrylicLight : s_popoverSolidLight;
        Brush menuD = s_glass && !s_solidOverlays ? s_glassMenuDark : AcrylicTransients ? s_popoverAcrylicDark : s_popoverSolidDark;
        T("FlyoutPresenterBackground", menuL, menuD);
        T("FlyoutBorderThemeBrush", s_cardLight, s_cardDark);
        T("MenuFlyoutPresenterBackground", menuL, menuD);
        T("MenuFlyoutPresenterBorderBrush", s_cardLight, s_cardDark);
        T("MenuFlyoutItemBackgroundPointerOver", s_toggleHoverLight, s_toggleHoverDark);
        T("MenuFlyoutItemBackgroundPressed", s_togglePressLight, s_togglePressDark);
        T("SubMenuBorderBrush", s_cardLight, s_cardDark);

        // ContentDialogs (Settings, Page setup, Rename, Move, Confirm)
        T("ContentDialogBackground", s_shellSolidLight, s_shellSolidDark);
        T("ContentDialogTopOverlay", s_wellLight, s_wellDark);
        T("ContentDialogBorderBrush", s_cardLight, s_cardDark);
        T("ContentDialogSeparatorBorderBrush", s_subtleLight, s_subtleDark);

        // Sliders
        T("SliderTrackValueFill", primL, primD);
        T("SliderTrackValueFillPointerOver", hovL, hovD);
        T("SliderTrackValueFillPressed", prsL, prsD);
        T("SliderThumbBackground", primL, primD);
        T("SliderThumbBackgroundPointerOver", hovL, hovD);
        T("SliderThumbBackgroundPressed", prsL, prsD);

        // ToggleSwitch
        T("ToggleSwitchFillOn", primL, fillD);
        T("ToggleSwitchFillOnPointerOver", hovL, fillHovD);
        T("ToggleSwitchFillOnPressed", prsL, fillPrsD);
        T("ToggleSwitchKnobFillOn", onL, onD);
        T("ToggleSwitchKnobFillOnPointerOver", onL, onD);
        T("ToggleSwitchKnobFillOnPressed", onL, onD);

        // CheckBox & RadioButton
        T("CheckBoxCheckBackgroundFillChecked", primL, fillD);
        T("CheckBoxCheckBackgroundFillCheckedPointerOver", hovL, fillHovD);
        T("CheckBoxCheckBackgroundFillCheckedPressed", prsL, fillPrsD);
        T("CheckBoxCheckStrokeChecked", primL, primD);
        T("CheckBoxCheckStrokeCheckedPointerOver", hovL, hovD);
        T("CheckBoxCheckStrokeCheckedPressed", prsL, prsD);
        T("CheckBoxCheckGlyphForegroundChecked", onL, onD);

        T("RadioButtonOuterEllipseCheckedStroke", primL, primD);
        T("RadioButtonOuterEllipseCheckedStrokePointerOver", hovL, hovD);
        T("RadioButtonOuterEllipseCheckedStrokePressed", prsL, prsD);
        T("RadioButtonOuterEllipseCheckedFill", primL, fillD);
        T("RadioButtonOuterEllipseCheckedFillPointerOver", hovL, fillHovD);
        T("RadioButtonOuterEllipseCheckedFillPressed", prsL, fillPrsD);
        T("RadioButtonCheckGlyphFill", onL, onD);
    }

    /// <summary>Keeps inline/embedded TextBoxes (TitleBox, CommandPalette query) chromeless across Normal, Hover, and Focused states.</summary>
    public static void ApplyChromelessTextBoxResources(Control tb)
    {
        EnsureBrushes();
        var r = tb.Resources;
        r["TextControlBackground"] = s_clear;
        r["TextControlBackgroundPointerOver"] = s_clear;
        r["TextControlBackgroundFocused"] = s_clear;
        r["TextControlBackgroundDisabled"] = s_clear;
        r["TextControlBorderBrush"] = s_clear;
        r["TextControlBorderBrushPointerOver"] = s_clear;
        r["TextControlBorderBrushFocused"] = s_clear;
        r["TextControlBorderBrushDisabled"] = s_clear;
    }

    public static void SetTabularNumbers(TextBlock tb) =>
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);

    /// <summary>Creates a subtle physical keycap badge for keyboard shortcut hints.</summary>
    public static Border CreateKeycap(string text, bool dark)
    {
        EnsureBrushes();
        return new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1.5),
            BorderThickness = new Thickness(1, 1, 1, 2),
            Background = dark ? s_keycapBgDark : s_keycapBgLight,
            BorderBrush = CardBorder(dark),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                Foreground = dark ? s_keycapFgDark : s_keycapFgLight,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }
}
