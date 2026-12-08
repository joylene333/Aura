namespace FlowDesk.Agent.Linux;

/// <summary>X11 key symbols for FlowDesk's keys and for typed characters.</summary>
public static class LinuxKeys
{
    private static readonly Dictionary<VirtualKey, uint> Symbols = Build();

    private static Dictionary<VirtualKey, uint> Build()
    {
        var map = new Dictionary<VirtualKey, uint>
        {
            [VirtualKey.Backspace] = 0xff08, [VirtualKey.Tab] = 0xff09, [VirtualKey.Enter] = 0xff0d,
            [VirtualKey.Shift] = 0xffe1, [VirtualKey.Control] = 0xffe3, [VirtualKey.Alt] = 0xffe9,
            [VirtualKey.Pause] = 0xff13, [VirtualKey.CapsLock] = 0xffe5, [VirtualKey.Escape] = 0xff1b, [VirtualKey.Space] = 0x20,
            [VirtualKey.PageUp] = 0xff55, [VirtualKey.PageDown] = 0xff56, [VirtualKey.End] = 0xff57, [VirtualKey.Home] = 0xff50,
            [VirtualKey.Left] = 0xff51, [VirtualKey.Up] = 0xff52, [VirtualKey.Right] = 0xff53, [VirtualKey.Down] = 0xff54,
            [VirtualKey.PrintScreen] = 0xff61, [VirtualKey.Insert] = 0xff63, [VirtualKey.Delete] = 0xffff,
            [VirtualKey.LeftWindows] = 0xffeb, [VirtualKey.Apps] = 0xff67,
            [VirtualKey.Multiply] = 0xffaa, [VirtualKey.Add] = 0xffab, [VirtualKey.Subtract] = 0xffad,
            [VirtualKey.Decimal] = 0xffae, [VirtualKey.Divide] = 0xffaf,
            [VirtualKey.NumLock] = 0xff7f, [VirtualKey.ScrollLock] = 0xff14,
            [VirtualKey.OemSemicolon] = ';', [VirtualKey.OemPlus] = '=', [VirtualKey.OemComma] = ',', [VirtualKey.OemMinus] = '-',
            [VirtualKey.OemPeriod] = '.', [VirtualKey.OemSlash] = '/', [VirtualKey.OemTilde] = '`', [VirtualKey.OemOpenBracket] = '[',
            [VirtualKey.OemBackslash] = '\\', [VirtualKey.OemCloseBracket] = ']', [VirtualKey.OemQuote] = '\'',
        };
        for (var i = 0; i < 10; i++)
        {
            map[(VirtualKey)((ushort)VirtualKey.D0 + i)] = (uint)('0' + i);
            map[(VirtualKey)((ushort)VirtualKey.NumPad0 + i)] = (uint)(0xffb0 + i);
        }
        for (var i = 0; i < 26; i++) map[(VirtualKey)((ushort)VirtualKey.A + i)] = (uint)('a' + i);
        for (var i = 0; i < 12; i++) map[(VirtualKey)((ushort)VirtualKey.F1 + i)] = (uint)(0xffbe + i);
        return map;
    }

    public static bool TryGet(VirtualKey key, out uint keysym) => Symbols.TryGetValue(key, out keysym);

    /// <summary>The key symbol for a character: Latin-1 characters are their own symbol, others are 0x01000000 + the code point.</summary>
    public static uint ForCharacter(int codePoint) => codePoint switch
    {
        '\n' or '\r' => 0xff0d,
        '\t' => 0xff09,
        >= 0x20 and <= 0x7e or >= 0xa0 and <= 0xff => (uint)codePoint,
        _ => 0x01000000u + (uint)codePoint,
    };
}
