using System.Reflection;

namespace FlowDesk.Agent;

/// <summary>Windows virtual-key codes for the keys the agent may press.</summary>
[Obfuscation(Exclude = true, ApplyToMembers = true)]
public enum VirtualKey : ushort
{
    Backspace = 0x08, Tab = 0x09, Enter = 0x0D, Shift = 0x10, Control = 0x11, Alt = 0x12,
    Pause = 0x13, CapsLock = 0x14, Escape = 0x1B, Space = 0x20, PageUp = 0x21, PageDown = 0x22,
    End = 0x23, Home = 0x24, Left = 0x25, Up = 0x26, Right = 0x27, Down = 0x28,
    PrintScreen = 0x2C, Insert = 0x2D, Delete = 0x2E,
    D0 = 0x30, D1, D2, D3, D4, D5, D6, D7, D8, D9,
    A = 0x41, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    LeftWindows = 0x5B, Apps = 0x5D,
    NumPad0 = 0x60, NumPad1, NumPad2, NumPad3, NumPad4, NumPad5, NumPad6, NumPad7, NumPad8, NumPad9,
    Multiply = 0x6A, Add = 0x6B, Subtract = 0x6D, Decimal = 0x6E, Divide = 0x6F,
    F1 = 0x70, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
    NumLock = 0x90, ScrollLock = 0x91,
    OemSemicolon = 0xBA, OemPlus = 0xBB, OemComma = 0xBC, OemMinus = 0xBD, OemPeriod = 0xBE,
    OemSlash = 0xBF, OemTilde = 0xC0, OemOpenBracket = 0xDB, OemBackslash = 0xDC,
    OemCloseBracket = 0xDD, OemQuote = 0xDE,
}

public static class VirtualKeyExtensions
{
    /// <summary>Keys that need KEYEVENTF_EXTENDEDKEY, or SendInput delivers the numpad variant.</summary>
    public static bool IsExtended(this VirtualKey key) => key is
        VirtualKey.PageUp or VirtualKey.PageDown or VirtualKey.End or VirtualKey.Home or
        VirtualKey.Left or VirtualKey.Up or VirtualKey.Right or VirtualKey.Down or
        VirtualKey.Insert or VirtualKey.Delete or VirtualKey.Divide or VirtualKey.NumLock or
        VirtualKey.PrintScreen or VirtualKey.LeftWindows or VirtualKey.Apps;

    public static bool IsModifier(this VirtualKey key) => key is
        VirtualKey.Shift or VirtualKey.Control or VirtualKey.Alt or VirtualKey.LeftWindows;
}
