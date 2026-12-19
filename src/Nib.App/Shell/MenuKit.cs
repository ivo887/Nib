using System;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Nib.App.Ink;
using Nib.Core.Model;

namespace Nib.App.Shell;

/// <summary>
/// One way to build every menu in Nib, so they all read the same:
/// <list type="bullet">
/// <item>Shortcuts sit right-aligned in the accelerator column (<c>KeyboardAcceleratorTextOverride</c>), taken from the live
/// key map so a remapped shortcut shows its new keys. Menus used to append them with a tab character, which rendered as
/// a ragged gap after the label.</item>
/// <item>Icons: a menu either gives every command an icon or none. Menus that hold check/radio items use no icons, so
/// WinUI never reserves both a check column and an icon column (the double gutter that made the View menu look loose).</item>
/// <item>Destructive commands come last, after a separator.</item>
/// </list>
/// </summary>
internal static class MenuKit
{
    /// <summary>Resolves a key-map action ("NewPage") to its current gesture ("Ctrl+N"). Set once by the main window.</summary>
    public static Func<string, string?>? ShortcutLookup { get; set; }

    /// <summary>Plain names for <see cref="SectionColors.Palette"/>, in the same order.</summary>
    public static readonly string[] ColorNames =
    {
        "Blue", "Sage", "Peach", "Pink", "Lavender", "Yellow",
        "Green", "Coral", "Sky", "Silver", "Sand", "Teal",
    };

    public static string? Shortcut(string? action)
    {
        if (action is null) return null;
        string? g = ShortcutLookup?.Invoke(action);
        if (string.IsNullOrWhiteSpace(g)) return null;
        return g == "Delete" ? "Del" : g.Replace("PageDown", "PgDn").Replace("PageUp", "PgUp");
    }

    /// <summary>"Undo (Ctrl+Z)" with the live binding, for tooltips.</summary>
    public static string WithShortcut(string text, string action) => Shortcut(action) is { } keys ? $"{text} ({keys})" : text;

    public static MenuFlyoutItem Item(object parent, string text, string? glyph, Action click,
        string? shortcutAction = null, bool enabled = true, string? shortcutText = null)
    {
        var mi = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
        if (glyph is not null) mi.Icon = new FontIcon { Glyph = glyph };
        string? keys = shortcutText ?? Shortcut(shortcutAction);
        if (keys is not null) mi.KeyboardAcceleratorTextOverride = keys;
        mi.Click += (_, _) => click();
        Add(parent, mi);
        return mi;
    }

    public static MenuFlyoutSubItem Sub(object parent, string text, string? glyph = null)
    {
        var sub = new MenuFlyoutSubItem { Text = text };
        if (glyph is not null) sub.Icon = new FontIcon { Glyph = glyph };
        Add(parent, sub);
        return sub;
    }

    public static ToggleMenuFlyoutItem Toggle(object parent, string text, bool isChecked, Action<bool> changed, string? shortcutAction = null)
    {
        var t = new ToggleMenuFlyoutItem { Text = text, IsChecked = isChecked };
        if (Shortcut(shortcutAction) is { } keys) t.KeyboardAcceleratorTextOverride = keys;
        t.Click += (_, _) => changed(t.IsChecked);
        Add(parent, t);
        return t;
    }

    public static RadioMenuFlyoutItem Radio(object parent, string text, string group, bool isChecked, Action click)
    {
        var r = new RadioMenuFlyoutItem { Text = text, GroupName = group, IsChecked = isChecked };
        r.Click += (_, _) => click();
        Add(parent, r);
        return r;
    }

    public static void Separator(object parent) => Add(parent, new MenuFlyoutSeparator());

    /// <summary>
    /// Named color swatches. The current color carries a check in the accelerator column, so the submenu keeps a single
    /// icon gutter (the swatches) instead of adding a radio column next to it.
    /// </summary>
    public static MenuFlyoutSubItem ColorSub(object parent, string label, uint? currentArgb, Action<int> picked)
    {
        var sub = Sub(parent, label, "\uE790");
        uint current = (currentArgb ?? 0) | 0xFF000000u;
        for (int i = 0; i < SectionColors.Palette.Length; i++)
        {
            int idx = i;
            uint c = SectionColors.Palette[i];
            var mi = new MenuFlyoutItem
            {
                Text = i < ColorNames.Length ? ColorNames[i] : $"Color {i + 1}",
                Icon = new FontIcon { Glyph = "\uE91F", Foreground = new SolidColorBrush(Colors2D.From(c)) },
            };
            if (currentArgb is not null && (c | 0xFF000000u) == current) mi.KeyboardAcceleratorTextOverride = "\u2713";
            mi.Click += (_, _) => picked(idx);
            sub.Items.Add(mi);
        }
        return sub;
    }

    private static void Add(object parent, MenuFlyoutItemBase item)
    {
        if (parent is MenuFlyout f) f.Items.Add(item);
        else if (parent is MenuFlyoutSubItem s) s.Items.Add(item);
    }
}
