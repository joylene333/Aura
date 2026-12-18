using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FlowDesk.Agent.MacOS;

/// <summary>The macOS system calls FlowDesk uses: Core Graphics (screen, input, windows), Core Foundation
/// (the values those return), the Accessibility API and libproc. Every pointer returned by a Create or Copy
/// function is released by the caller with <see cref="CFRelease"/>.</summary>
[SupportedOSPlatform("macos")]
internal static class MacNative
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string LibProc = "/usr/lib/libproc.dylib";

    [StructLayout(LayoutKind.Sequential)]
    public struct CGPoint(double x, double y) { public double X = x, Y = y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct CGSize { public double Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    public struct CGRect { public CGPoint Origin; public CGSize Size; }

    [StructLayout(LayoutKind.Sequential)]
    public struct CFRange(nint location, nint length) { public nint Location = location, Length = length; }

    // ---- display -------------------------------------------------------------------------------

    [DllImport(CoreGraphics)] public static extern uint CGMainDisplayID();
    [DllImport(CoreGraphics)] public static extern CGRect CGDisplayBounds(uint display);
    [DllImport(CoreGraphics)] public static extern int CGGetActiveDisplayList(uint maxDisplays, [Out] uint[] displays, out uint count);
    [DllImport(CoreGraphics)] public static extern IntPtr CGDisplayCopyDisplayMode(uint display);
    [DllImport(CoreGraphics)] public static extern nuint CGDisplayModeGetPixelWidth(IntPtr mode);
    [DllImport(CoreGraphics)] public static extern nuint CGDisplayModeGetPixelHeight(IntPtr mode);
    [DllImport(CoreGraphics)] public static extern void CGDisplayModeRelease(IntPtr mode);

    [DllImport(CoreGraphics)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool CGPreflightScreenCaptureAccess();
    [DllImport(CoreGraphics)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool CGRequestScreenCaptureAccess();

    // ---- input events --------------------------------------------------------------------------

    public const int LeftMouseDown = 1, LeftMouseUp = 2, RightMouseDown = 3, RightMouseUp = 4, MouseMoved = 5,
        LeftMouseDragged = 6, OtherMouseDown = 25, OtherMouseUp = 26;
    public const int ButtonLeft = 0, ButtonRight = 1, ButtonCenter = 2;
    public const int HidEventTap = 0;
    public const int MouseEventClickState = 1;
    public const int ScrollUnitLine = 1;

    [DllImport(CoreGraphics)] public static extern IntPtr CGEventCreate(IntPtr source);
    [DllImport(CoreGraphics)] public static extern CGPoint CGEventGetLocation(IntPtr evt);
    [DllImport(CoreGraphics)] public static extern IntPtr CGEventCreateMouseEvent(IntPtr source, int type, CGPoint position, int button);
    [DllImport(CoreGraphics)] public static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort keyCode, [MarshalAs(UnmanagedType.U1)] bool keyDown);
    [DllImport(CoreGraphics)] public static extern IntPtr CGEventCreateScrollWheelEvent2(IntPtr source, int units, uint wheelCount, int wheel1, int wheel2, int wheel3);
    [DllImport(CoreGraphics)] public static extern void CGEventSetIntegerValueField(IntPtr evt, int field, long value);
    [DllImport(CoreGraphics)] public static extern void CGEventSetFlags(IntPtr evt, ulong flags);
    [DllImport(CoreGraphics)] public static extern void CGEventKeyboardSetUnicodeString(IntPtr evt, nuint length, char[] text);
    [DllImport(CoreGraphics)] public static extern void CGEventPost(int tap, IntPtr evt);

    // ---- windows -------------------------------------------------------------------------------

    public const uint WindowListOptionAll = 0, WindowListOnScreenOnly = 1, WindowListExcludeDesktopElements = 16;

    [DllImport(CoreGraphics)] public static extern IntPtr CGWindowListCopyWindowInfo(uint option, uint relativeToWindow);

    // ---- Accessibility -------------------------------------------------------------------------

    public const int AXSuccess = 0;

    [DllImport(ApplicationServices)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool AXIsProcessTrusted();
    [DllImport(ApplicationServices)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool AXIsProcessTrustedWithOptions(IntPtr options);
    [DllImport(ApplicationServices)] public static extern IntPtr AXUIElementCreateApplication(int pid);
    [DllImport(ApplicationServices)] public static extern IntPtr AXUIElementCreateSystemWide();
    [DllImport(ApplicationServices)] public static extern int AXUIElementCopyAttributeValue(IntPtr element, IntPtr attribute, out IntPtr value);
    [DllImport(ApplicationServices)] public static extern int AXUIElementSetAttributeValue(IntPtr element, IntPtr attribute, IntPtr value);
    [DllImport(ApplicationServices)] public static extern int AXUIElementPerformAction(IntPtr element, IntPtr action);
    [DllImport(ApplicationServices)] public static extern int AXUIElementIsAttributeSettable(IntPtr element, IntPtr attribute, [MarshalAs(UnmanagedType.U1)] out bool settable);
    [DllImport(ApplicationServices)] public static extern int AXUIElementGetPid(IntPtr element, out int pid);
    [DllImport(ApplicationServices)] public static extern int AXUIElementSetMessagingTimeout(IntPtr element, float seconds);
    [DllImport(ApplicationServices)] public static extern nuint AXValueGetTypeID();
    [DllImport(ApplicationServices)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool AXValueGetValue(IntPtr value, int type, out CGPoint point);
    [DllImport(ApplicationServices)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool AXValueGetValue(IntPtr value, int type, out CGSize size);
    [DllImport(ApplicationServices)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool AXValueGetValue(IntPtr value, int type, out CFRange range);

    /// <summary>AXValueType: what an AXValue holds.</summary>
    public const int AXValueCGPoint = 1, AXValueCGSize = 2, AXValueCFRange = 4;

    // ---- processes -----------------------------------------------------------------------------

    [DllImport(LibProc)] private static extern int proc_pidpath(int pid, byte[] buffer, uint size);

    /// <summary>The program file a process runs, or null.</summary>
    public static string? ProcessPath(int pid)
    {
        if (pid <= 0) return null;
        var buffer = new byte[4096]; // PROC_PIDPATHINFO_MAXSIZE
        var length = proc_pidpath(pid, buffer, (uint)buffer.Length);
        return length > 0 ? System.Text.Encoding.UTF8.GetString(buffer, 0, length) : null;
    }

    // ---- Core Foundation -----------------------------------------------------------------------

    public const int NumberSInt64 = 4, NumberDouble = 13;

    [DllImport(CoreFoundation)] public static extern void CFRelease(IntPtr value);
    [DllImport(CoreFoundation)] public static extern IntPtr CFRetain(IntPtr value);
    [DllImport(CoreFoundation)] public static extern nuint CFGetTypeID(IntPtr value);
    [DllImport(CoreFoundation)] public static extern nuint CFStringGetTypeID();
    [DllImport(CoreFoundation)] public static extern nuint CFNumberGetTypeID();
    [DllImport(CoreFoundation)] public static extern nuint CFBooleanGetTypeID();
    [DllImport(CoreFoundation)] public static extern nuint CFArrayGetTypeID();
    [DllImport(CoreFoundation)] public static extern nuint CFDictionaryGetTypeID();
    [DllImport(CoreFoundation)] public static extern IntPtr CFStringCreateWithCharacters(IntPtr allocator, char[] chars, nint length);
    [DllImport(CoreFoundation)] public static extern nint CFStringGetLength(IntPtr text);
    [DllImport(CoreFoundation)] public static extern void CFStringGetCharacters(IntPtr text, CFRange range, char[] buffer);
    [DllImport(CoreFoundation)] public static extern nint CFArrayGetCount(IntPtr array);
    [DllImport(CoreFoundation)] public static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, nint index);
    [DllImport(CoreFoundation)] public static extern IntPtr CFDictionaryGetValue(IntPtr dictionary, IntPtr key);
    [DllImport(CoreFoundation)] public static extern IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr[] keys, IntPtr[] values, nint count, IntPtr keyCallbacks, IntPtr valueCallbacks);
    [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool CFNumberGetValue(IntPtr number, int type, out long value);
    [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool CFNumberGetValue(IntPtr number, int type, out double value);
    [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool CFBooleanGetValue(IntPtr boolean);

    private static readonly Lazy<IntPtr> CoreFoundationHandle = new(() => NativeLibrary.Load(CoreFoundation));

    /// <summary>kCFBooleanTrue / kCFBooleanFalse: global constants, read from the library.</summary>
    public static IntPtr CFBoolean(bool value) =>
        Marshal.ReadIntPtr(NativeLibrary.GetExport(CoreFoundationHandle.Value, value ? "kCFBooleanTrue" : "kCFBooleanFalse"));

    /// <summary>A dictionary of Core Foundation objects (keys and values retained by it).</summary>
    public static IntPtr CreateDictionary(IntPtr[] keys, IntPtr[] values) =>
        CFDictionaryCreate(IntPtr.Zero, keys, values, keys.Length,
            NativeLibrary.GetExport(CoreFoundationHandle.Value, "kCFTypeDictionaryKeyCallBacks"),
            NativeLibrary.GetExport(CoreFoundationHandle.Value, "kCFTypeDictionaryValueCallBacks"));

    /// <summary>A new CFString; release it with <see cref="CFRelease"/> (or use <see cref="CfString"/>).</summary>
    public static IntPtr CreateString(string text) => CFStringCreateWithCharacters(IntPtr.Zero, text.ToCharArray(), text.Length);

    public static bool IsType(IntPtr value, nuint typeId) => value != IntPtr.Zero && CFGetTypeID(value) == typeId;

    public static string? ReadString(IntPtr value)
    {
        if (!IsType(value, CFStringGetTypeID())) return null;
        var length = CFStringGetLength(value);
        var buffer = new char[length];
        CFStringGetCharacters(value, new CFRange(0, length), buffer);
        return new string(buffer);
    }

    public static long? ReadLong(IntPtr value) =>
        IsType(value, CFNumberGetTypeID()) && CFNumberGetValue(value, NumberSInt64, out long number) ? number : null;

    public static double? ReadDouble(IntPtr value) =>
        IsType(value, CFNumberGetTypeID()) && CFNumberGetValue(value, NumberDouble, out double number) ? number : null;

    public static bool? ReadBool(IntPtr value) =>
        IsType(value, CFBooleanGetTypeID()) ? CFBooleanGetValue(value)
        : IsType(value, CFNumberGetTypeID()) ? ReadLong(value) != 0 : null;

    /// <summary>A value of a CFDictionary by string key; not retained (valid while the dictionary is).</summary>
    public static IntPtr Get(IntPtr dictionary, string key)
    {
        using var name = new CfString(key);
        return CFDictionaryGetValue(dictionary, name.Handle);
    }
}

/// <summary>
/// Asks an application to describe its web content to the Accessibility API. Chromium browsers (Chrome, Edge, Brave,
/// Opera, Vivaldi) and Electron apps leave a page's fields out until a screen reader asks, and they read
/// AXManualAccessibility as that request; other applications ignore it. Asked once per process.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacWebContent
{
    private static readonly HashSet<int> Asked = [];
    private static readonly Lock Gate = new();

    public static void Enable(int pid)
    {
        if (pid <= 0) return;
        lock (Gate)
        {
            if (!Asked.Add(pid)) return;
        }
        using var app = new CfObject(MacNative.AXUIElementCreateApplication(pid));
        if (app.IsNull) return;
        using var name = new CfString("AXManualAccessibility");
        MacNative.AXUIElementSetAttributeValue(app.Handle, name.Handle, MacNative.CFBoolean(true));
    }
}

/// <summary>A CFString released when disposed.</summary>
[SupportedOSPlatform("macos")]
internal readonly struct CfString(string text) : IDisposable
{
    public IntPtr Handle { get; } = MacNative.CreateString(text);
    public void Dispose() { if (Handle != IntPtr.Zero) MacNative.CFRelease(Handle); }
}

/// <summary>A Core Foundation object released when disposed.</summary>
[SupportedOSPlatform("macos")]
internal readonly struct CfObject(IntPtr handle) : IDisposable
{
    public IntPtr Handle { get; } = handle;
    public bool IsNull => Handle == IntPtr.Zero;
    public void Dispose() { if (Handle != IntPtr.Zero) MacNative.CFRelease(Handle); }
}
