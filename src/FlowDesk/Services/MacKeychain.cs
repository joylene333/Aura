using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace FlowDesk.Services;

/// <summary>
/// Keeps the device token in the user's login Keychain on a Mac, as DPAPI keeps it on Windows: the settings file
/// only says that the token is in the Keychain.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacKeychain
{
    private const string Service = "FlowDesk";
    private const string Account = "device-token";
    private const int ItemNotFound = -25300;
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";

    /// <summary>Stores the value, replacing an earlier one. False if the Keychain refused.</summary>
    public static bool Save(string value)
    {
        var service = Encoding.UTF8.GetBytes(Service);
        var account = Encoding.UTF8.GetBytes(Account);
        var data = Encoding.UTF8.GetBytes(value);
        var found = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)service.Length, service, (uint)account.Length, account,
            out _, out var oldData, out var item);
        try
        {
            if (oldData != IntPtr.Zero) SecKeychainItemFreeContent(IntPtr.Zero, oldData);
            if (found == 0 && item != IntPtr.Zero)
                return SecKeychainItemModifyAttributesAndData(item, IntPtr.Zero, (uint)data.Length, data) == 0;
            if (found != ItemNotFound) return false;
            var added = SecKeychainAddGenericPassword(IntPtr.Zero, (uint)service.Length, service, (uint)account.Length, account,
                (uint)data.Length, data, out var newItem);
            if (newItem != IntPtr.Zero) CFRelease(newItem);
            return added == 0;
        }
        finally
        {
            if (item != IntPtr.Zero) CFRelease(item);
            Array.Clear(data);
        }
    }

    /// <summary>The stored value, or "" when there is none or the Keychain refused.</summary>
    public static string Load()
    {
        var service = Encoding.UTF8.GetBytes(Service);
        var account = Encoding.UTF8.GetBytes(Account);
        if (SecKeychainFindGenericPassword(IntPtr.Zero, (uint)service.Length, service, (uint)account.Length, account,
                out var length, out var data, out var item) != 0)
            return "";
        try
        {
            if (data == IntPtr.Zero || length == 0) return "";
            var bytes = new byte[length];
            Marshal.Copy(data, bytes, 0, (int)length);
            var value = Encoding.UTF8.GetString(bytes);
            Array.Clear(bytes);
            return value;
        }
        finally
        {
            if (data != IntPtr.Zero) SecKeychainItemFreeContent(IntPtr.Zero, data);
            if (item != IntPtr.Zero) CFRelease(item);
        }
    }

    /// <summary>Removes the stored value, if any.</summary>
    public static void Delete()
    {
        var service = Encoding.UTF8.GetBytes(Service);
        var account = Encoding.UTF8.GetBytes(Account);
        if (SecKeychainFindGenericPassword(IntPtr.Zero, (uint)service.Length, service, (uint)account.Length, account,
                out _, out var data, out var item) != 0)
            return;
        if (data != IntPtr.Zero) SecKeychainItemFreeContent(IntPtr.Zero, data);
        if (item == IntPtr.Zero) return;
        SecKeychainItemDelete(item);
        CFRelease(item);
    }

    [DllImport(Security)]
    private static extern int SecKeychainFindGenericPassword(IntPtr keychainOrArray, uint serviceNameLength, byte[] serviceName,
        uint accountNameLength, byte[] accountName, out uint passwordLength, out IntPtr passwordData, out IntPtr itemRef);

    [DllImport(Security)]
    private static extern int SecKeychainAddGenericPassword(IntPtr keychain, uint serviceNameLength, byte[] serviceName,
        uint accountNameLength, byte[] accountName, uint passwordLength, byte[] passwordData, out IntPtr itemRef);

    [DllImport(Security)]
    private static extern int SecKeychainItemModifyAttributesAndData(IntPtr itemRef, IntPtr attrList, uint length, byte[] data);

    [DllImport(Security)]
    private static extern int SecKeychainItemFreeContent(IntPtr attrList, IntPtr data);

    [DllImport(Security)]
    private static extern int SecKeychainItemDelete(IntPtr itemRef);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr cf);
}
