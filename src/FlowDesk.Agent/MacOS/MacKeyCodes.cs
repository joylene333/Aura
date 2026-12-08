namespace FlowDesk.Agent.MacOS;

/// <summary>
/// Maps the agent's keys (Windows virtual-key codes) to macOS virtual key codes (the kVK_* values of
/// Carbon's Events.h, which are positions on the ANSI keyboard). The Windows key is the Command key.
/// </summary>
public static class MacKeyCodes
{
    public const ushort Command = 0x37, Shift = 0x38, Option = 0x3A, Control = 0x3B, Return = 0x24, Tab = 0x30;

    /// <summary>Event flags (kCGEventFlagMask*) a held modifier adds to the key events that follow it.</summary>
    public const ulong ShiftFlag = 0x20000, ControlFlag = 0x40000, OptionFlag = 0x80000, CommandFlag = 0x100000;

    private static readonly Dictionary<VirtualKey, ushort> Codes = new()
    {
        [VirtualKey.A] = 0x00, [VirtualKey.S] = 0x01, [VirtualKey.D] = 0x02, [VirtualKey.F] = 0x03, [VirtualKey.H] = 0x04,
        [VirtualKey.G] = 0x05, [VirtualKey.Z] = 0x06, [VirtualKey.X] = 0x07, [VirtualKey.C] = 0x08, [VirtualKey.V] = 0x09,
        [VirtualKey.B] = 0x0B, [VirtualKey.Q] = 0x0C, [VirtualKey.W] = 0x0D, [VirtualKey.E] = 0x0E, [VirtualKey.R] = 0x0F,
        [VirtualKey.Y] = 0x10, [VirtualKey.T] = 0x11, [VirtualKey.O] = 0x1F, [VirtualKey.U] = 0x20, [VirtualKey.I] = 0x22,
        [VirtualKey.P] = 0x23, [VirtualKey.L] = 0x25, [VirtualKey.J] = 0x26, [VirtualKey.K] = 0x28, [VirtualKey.N] = 0x2D,
        [VirtualKey.M] = 0x2E,
        [VirtualKey.D1] = 0x12, [VirtualKey.D2] = 0x13, [VirtualKey.D3] = 0x14, [VirtualKey.D4] = 0x15, [VirtualKey.D5] = 0x17,
        [VirtualKey.D6] = 0x16, [VirtualKey.D7] = 0x1A, [VirtualKey.D8] = 0x1C, [VirtualKey.D9] = 0x19, [VirtualKey.D0] = 0x1D,
        [VirtualKey.OemPlus] = 0x18, [VirtualKey.OemMinus] = 0x1B, [VirtualKey.OemCloseBracket] = 0x1E,
        [VirtualKey.OemOpenBracket] = 0x21, [VirtualKey.OemQuote] = 0x27, [VirtualKey.OemSemicolon] = 0x29,
        [VirtualKey.OemBackslash] = 0x2A, [VirtualKey.OemComma] = 0x2B, [VirtualKey.OemSlash] = 0x2C,
        [VirtualKey.OemPeriod] = 0x2F, [VirtualKey.OemTilde] = 0x32,
        [VirtualKey.Enter] = Return, [VirtualKey.Tab] = Tab, [VirtualKey.Space] = 0x31, [VirtualKey.Backspace] = 0x33,
        [VirtualKey.Escape] = 0x35, [VirtualKey.Delete] = 0x75, [VirtualKey.Insert] = 0x72, // Insert is the Help key
        [VirtualKey.Home] = 0x73, [VirtualKey.End] = 0x77, [VirtualKey.PageUp] = 0x74, [VirtualKey.PageDown] = 0x79,
        [VirtualKey.Left] = 0x7B, [VirtualKey.Right] = 0x7C, [VirtualKey.Down] = 0x7D, [VirtualKey.Up] = 0x7E,
        [VirtualKey.LeftWindows] = Command, [VirtualKey.Shift] = Shift, [VirtualKey.Alt] = Option, [VirtualKey.Control] = Control,
        [VirtualKey.CapsLock] = 0x39,
        [VirtualKey.F1] = 0x7A, [VirtualKey.F2] = 0x78, [VirtualKey.F3] = 0x63, [VirtualKey.F4] = 0x76, [VirtualKey.F5] = 0x60,
        [VirtualKey.F6] = 0x61, [VirtualKey.F7] = 0x62, [VirtualKey.F8] = 0x64, [VirtualKey.F9] = 0x65, [VirtualKey.F10] = 0x6D,
        [VirtualKey.F11] = 0x67, [VirtualKey.F12] = 0x6F,
        [VirtualKey.NumPad0] = 0x52, [VirtualKey.NumPad1] = 0x53, [VirtualKey.NumPad2] = 0x54, [VirtualKey.NumPad3] = 0x55,
        [VirtualKey.NumPad4] = 0x56, [VirtualKey.NumPad5] = 0x57, [VirtualKey.NumPad6] = 0x58, [VirtualKey.NumPad7] = 0x59,
        [VirtualKey.NumPad8] = 0x5B, [VirtualKey.NumPad9] = 0x5C, [VirtualKey.Multiply] = 0x43, [VirtualKey.Add] = 0x45,
        [VirtualKey.Subtract] = 0x4E, [VirtualKey.Decimal] = 0x41, [VirtualKey.Divide] = 0x4B,
        [VirtualKey.NumLock] = 0x47, // the keypad's Clear key sits where Num Lock is
    };

    /// <summary>The macOS key code, or false for keys a Mac keyboard does not have (Print Screen, Pause, ...).</summary>
    public static bool TryGet(VirtualKey key, out ushort code) => Codes.TryGetValue(key, out code);

    /// <summary>The event flag a modifier key sets, or 0 for other keys.</summary>
    public static ulong FlagOf(VirtualKey key) => key switch
    {
        VirtualKey.Shift => ShiftFlag,
        VirtualKey.Control => ControlFlag,
        VirtualKey.Alt => OptionFlag,
        VirtualKey.LeftWindows => CommandFlag,
        _ => 0,
    };

    /// <summary>Key codes for a chord, or an error naming the first key a Mac does not have.</summary>
    public static bool TryMap(IReadOnlyList<VirtualKey> chord, out ushort[] codes, out string? error)
    {
        codes = new ushort[chord.Count];
        for (var i = 0; i < chord.Count; i++)
        {
            if (!TryGet(chord[i], out codes[i]))
            {
                error = $"A Mac keyboard has no {chord[i]} key.";
                return false;
            }
        }
        error = null;
        return true;
    }
}
