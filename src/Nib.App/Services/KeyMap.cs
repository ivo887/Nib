using System;
using System.Collections.Generic;
using Windows.System;

namespace Nib.App.Services;

/// <summary>
/// Keyboard shortcuts. Defaults follow OneNote; every one can be remapped in settings.json ("KeyMap":
/// {"NewPage": "Ctrl+Shift+N"}). A remapping UI arrives in v1.
/// </summary>
internal static class KeyMap
{
    public static readonly (string Action, string Gesture)[] Defaults =
    {
        ("NewPage", "Ctrl+N"),
        ("NewSubpage", "Ctrl+Alt+N"),
        ("NewSection", "Ctrl+T"),
        ("Undo", "Ctrl+Z"),
        ("Redo", "Ctrl+Y"),
        ("NextPage", "Ctrl+PageDown"),
        ("PreviousPage", "Ctrl+PageUp"),
        ("DemotePage", "Ctrl+Alt+]"),
        ("PromotePage", "Ctrl+Alt+["),
        ("ZoomIn", "Ctrl+Alt+Plus"),
        ("ZoomOut", "Ctrl+Alt+Minus"),
        ("Zoom100", "Ctrl+Alt+0"),
        ("FullPage", "F11"),
        ("Copy", "Ctrl+C"),
        ("Cut", "Ctrl+X"),
        ("Paste", "Ctrl+V"),
        ("Delete", "Delete"),
        ("SelectAll", "Ctrl+A"),
        ("Duplicate", "Ctrl+D"),
        ("BringToFront", "Ctrl+Shift+]"),
        ("SendToBack", "Ctrl+Shift+["),
        ("Layers", "F7"),
        ("NewLayer", "Ctrl+Shift+Alt+N"),
        ("InsertPicture", "Ctrl+Shift+I"),
        ("NewFromTemplate", "Ctrl+Shift+N"),
        ("DeletePage", "Ctrl+Shift+Delete"),
        ("Settings", "Ctrl+,"),
        ("ToolPen", "P"), ("ToolHighlighter", "H"), ("ToolEraser", "E"), ("ToolLasso", "L"), ("ToolText", "T"), ("ToolShapes", "S"),
        ("ToolFill", "F"), ("ToolNote", "N"), ("ToolTape", "K"), ("ToolRuler", "R"), ("ToolInsertSpace", "I"),
        ("Tag1", "Ctrl+1"), ("Tag2", "Ctrl+2"), ("Tag3", "Ctrl+3"), ("Tag4", "Ctrl+4"), ("Tag5", "Ctrl+5"),
        ("Tag6", "Ctrl+6"), ("Tag7", "Ctrl+7"), ("Tag8", "Ctrl+8"), ("Tag9", "Ctrl+9"),
        ("ExportPdf", "Ctrl+Shift+E"),
        ("QuickSwitch", "Ctrl+K"),
        ("ToggleSidebar", "Ctrl+Shift+B"),
        ("DebugOverlay", "Ctrl+Alt+Shift+F12"),
    };

    /// <summary>Actions that belong to the page and must not steal keys from the text editor.</summary>
    public static readonly HashSet<string> PageOnly = new() { "Undo", "Redo", "Copy", "Cut", "Paste", "Delete", "SelectAll", "Duplicate", "BringToFront", "SendToBack", "Tag1", "Tag2", "Tag3", "Tag4", "Tag5", "Tag6", "Tag7", "Tag8", "Tag9" };

    /// <summary>Tool keys work only while the page has the keyboard, so plain letters are fine for them.</summary>
    public static bool IsToolKey(string action) => action.StartsWith("Tool", StringComparison.Ordinal);

    public static IEnumerable<(string Action, VirtualKeyModifiers Modifiers, VirtualKey Key)> Resolve(IReadOnlyDictionary<string, string> overrides)
    {
        foreach (var (action, gesture) in Defaults)
        {
            string g = overrides.TryGetValue(action, out var o) && !string.IsNullOrWhiteSpace(o) ? o : gesture;
            if (TryParse(g, out var mods, out var key)) yield return (action, mods, key);
        }
    }

    /// <summary>The gesture currently bound to <paramref name="action"/> (the user's override, else the default), for menu hints.</summary>
    public static string? GestureFor(string action, IReadOnlyDictionary<string, string> overrides)
    {
        if (overrides.TryGetValue(action, out var o) && !string.IsNullOrWhiteSpace(o)) return o;
        foreach (var (a, gesture) in Defaults)
            if (a == action) return gesture;
        return null;
    }

    public static bool TryParse(string gesture, out VirtualKeyModifiers modifiers, out VirtualKey key)
    {
        modifiers = VirtualKeyModifiers.None;
        key = VirtualKey.None;
        if (string.IsNullOrWhiteSpace(gesture)) return false;
        string trimmed = gesture.Trim();
        // Handle literal "+" key (e.g. "+" or "Ctrl++" or "Ctrl+Alt++") before splitting on '+'.
        bool literalPlus = trimmed == "+" || trimmed.EndsWith("++", StringComparison.Ordinal);
        string toSplit = literalPlus ? trimmed[..^1] : trimmed;
        var parts = toSplit.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        int modCount = literalPlus ? parts.Length : parts.Length - 1;
        if (!literalPlus && parts.Length == 0) return false;
        for (int i = 0; i < modCount; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl": case "control": modifiers |= VirtualKeyModifiers.Control; break;
                case "alt": case "menu": modifiers |= VirtualKeyModifiers.Menu; break;
                case "shift": modifiers |= VirtualKeyModifiers.Shift; break;
                case "win": modifiers |= VirtualKeyModifiers.Windows; break;
                default: return false;
            }
        }
        if (literalPlus) { key = (VirtualKey)187; return true; }
        string k = parts[^1];
        switch (k.ToLowerInvariant())
        {
            case "plus": key = (VirtualKey)187; return true;   // VK_OEM_PLUS
            case "minus": key = (VirtualKey)189; return true;  // VK_OEM_MINUS
            case ",": key = (VirtualKey)188; return true;      // VK_OEM_COMMA
            case "]": key = (VirtualKey)221; return true;      // VK_OEM_6
            case "[": key = (VirtualKey)219; return true;      // VK_OEM_4
        }
        if (k.Length == 1 && char.IsDigit(k[0])) { key = VirtualKey.Number0 + (k[0] - '0'); return true; }
        if (k.Length == 1 && char.IsLetter(k[0])) { key = VirtualKey.A + (char.ToUpperInvariant(k[0]) - 'A'); return true; }
        if (int.TryParse(k, out _)) return false;
        return Enum.TryParse(k, ignoreCase: true, out key) && key != VirtualKey.None;
    }
}
