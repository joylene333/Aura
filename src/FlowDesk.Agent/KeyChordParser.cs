namespace FlowDesk.Agent;

/// <summary>Parses chords written by the model, such as "ctrl+s", "alt+f4", "Enter" or "shift+tab".</summary>
public static class KeyChordParser
{
    private static readonly Dictionary<string, VirtualKey> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = VirtualKey.Control, ["control"] = VirtualKey.Control,
        ["alt"] = VirtualKey.Alt, ["option"] = VirtualKey.Alt,
        ["shift"] = VirtualKey.Shift,
        ["win"] = VirtualKey.LeftWindows, ["windows"] = VirtualKey.LeftWindows, ["super"] = VirtualKey.LeftWindows,
        ["meta"] = VirtualKey.LeftWindows, ["cmd"] = VirtualKey.LeftWindows, ["command"] = VirtualKey.LeftWindows,
        ["enter"] = VirtualKey.Enter, ["return"] = VirtualKey.Enter,
        ["tab"] = VirtualKey.Tab, ["esc"] = VirtualKey.Escape, ["escape"] = VirtualKey.Escape,
        ["space"] = VirtualKey.Space, ["spacebar"] = VirtualKey.Space,
        ["backspace"] = VirtualKey.Backspace, ["back"] = VirtualKey.Backspace,
        ["delete"] = VirtualKey.Delete, ["del"] = VirtualKey.Delete,
        ["insert"] = VirtualKey.Insert, ["ins"] = VirtualKey.Insert,
        ["home"] = VirtualKey.Home, ["end"] = VirtualKey.End,
        ["pageup"] = VirtualKey.PageUp, ["pgup"] = VirtualKey.PageUp, ["page_up"] = VirtualKey.PageUp,
        ["pagedown"] = VirtualKey.PageDown, ["pgdn"] = VirtualKey.PageDown, ["page_down"] = VirtualKey.PageDown,
        ["up"] = VirtualKey.Up, ["down"] = VirtualKey.Down, ["left"] = VirtualKey.Left, ["right"] = VirtualKey.Right,
        ["arrowup"] = VirtualKey.Up, ["arrowdown"] = VirtualKey.Down, ["arrowleft"] = VirtualKey.Left, ["arrowright"] = VirtualKey.Right,
        ["capslock"] = VirtualKey.CapsLock, ["numlock"] = VirtualKey.NumLock, ["scrolllock"] = VirtualKey.ScrollLock,
        ["printscreen"] = VirtualKey.PrintScreen, ["pause"] = VirtualKey.Pause, ["menu"] = VirtualKey.Apps,
        [";"] = VirtualKey.OemSemicolon, ["="] = VirtualKey.OemPlus, [","] = VirtualKey.OemComma,
        ["-"] = VirtualKey.OemMinus, ["."] = VirtualKey.OemPeriod, ["/"] = VirtualKey.OemSlash,
        ["`"] = VirtualKey.OemTilde, ["["] = VirtualKey.OemOpenBracket, ["\\"] = VirtualKey.OemBackslash,
        ["]"] = VirtualKey.OemCloseBracket, ["'"] = VirtualKey.OemQuote,
        ["plus"] = VirtualKey.OemPlus, ["minus"] = VirtualKey.OemMinus,
    };

    public static bool TryParse(string chord, out IReadOnlyList<VirtualKey> keys, out string? error)
    {
        keys = [];
        error = null;
        if (string.IsNullOrWhiteSpace(chord))
        {
            error = "Empty key chord.";
            return false;
        }

        // A lone "+" is the plus key; otherwise "+" separates keys.
        var parts = chord.Trim() == "+" ? ["="] : chord.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var result = new List<VirtualKey>(parts.Length);

        foreach (var part in parts)
        {
            if (!TryParseKey(part, out var key))
            {
                error = $"Unknown key '{part}'.";
                return false;
            }
            result.Add(key);
        }

        // Modifiers first, the main key last, so the chord is pressed in a sane order.
        keys = result.Where(k => k.IsModifier()).Concat(result.Where(k => !k.IsModifier())).ToList();
        return true;
    }

    private static bool TryParseKey(string name, out VirtualKey key)
    {
        if (Names.TryGetValue(name, out key))
            return true;

        if (name.Length == 1 && char.IsAsciiLetterOrDigit(name[0]))
        {
            key = (VirtualKey)char.ToUpperInvariant(name[0]);
            return true;
        }

        if (name.Length is 2 or 3 && (name[0] is 'f' or 'F') && int.TryParse(name.AsSpan(1), out var f) && f is >= 1 and <= 12)
        {
            key = (VirtualKey)((int)VirtualKey.F1 + f - 1);
            return true;
        }

        return Enum.TryParse(name, ignoreCase: true, out key) && Enum.IsDefined(key);
    }
}
