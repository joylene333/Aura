using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace FlowDesk.Services;

/// <summary>
/// Keeps the device token in the desktop's keyring on Linux (GNOME Keyring, KWallet and others, through libsecret
/// and the Secret Service), as DPAPI keeps it on Windows and the Keychain on a Mac: the settings file only says that
/// the token is in the keyring. Without libsecret or a running keyring, <see cref="Save"/> returns false and the
/// token stays in the settings file, which only this user can read.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class LinuxSecretStore
{
    private const string KeyringLibrary = "libsecret-1.so.0";
    private const string LibGLib = "libglib-2.0.so.0";
    private const string SchemaName = "com.flowdesk.DeviceToken";
    private const string Attribute = "application";
    private const string AttributeValue = "flowdesk";

    /// <summary>A locked keyring may ask the person to unlock it; past this, FlowDesk keeps the token in its file.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>Stores the value, replacing an earlier one. False if there is no keyring or it refused.</summary>
    public static bool Save(string value) => Run(() =>
    {
        using var schema = new Schema();
        using var attributes = new Attributes();
        var ok = secret_password_storev_sync(schema.Handle, attributes.Handle, null, "FlowDesk pairing token", value, IntPtr.Zero, out var error);
        return Check(error, "store the pairing token in") && ok != 0;
    }, false);

    /// <summary>The stored value, or "" when there is none or the keyring could not be read.</summary>
    public static string Load() => Run(() =>
    {
        using var schema = new Schema();
        using var attributes = new Attributes();
        var result = secret_password_lookupv_sync(schema.Handle, attributes.Handle, IntPtr.Zero, out var error);
        if (!Check(error, "read the pairing token from") || result == IntPtr.Zero) return "";
        try { return Marshal.PtrToStringUTF8(result) ?? ""; }
        finally { secret_password_free(result); }
    }, "");

    /// <summary>Removes the stored value, if any.</summary>
    public static void Clear() => Run(() =>
    {
        using var schema = new Schema();
        using var attributes = new Attributes();
        secret_password_clearv_sync(schema.Handle, attributes.Handle, IntPtr.Zero, out var error);
        return Check(error, "remove the pairing token from");
    }, false);

    private static T Run<T>(Func<T> work, T fallback)
    {
        try
        {
            // Off the calling thread, so a keyring that never answers cannot hang the settings window.
            var task = Task.Run(work);
            if (task.Wait(Timeout)) return task.Result;
            Log().LogWarning("The keyring did not answer within {Seconds:0}s", Timeout.TotalSeconds);
        }
        catch (AggregateException ex) when (ex.InnerException is DllNotFoundException or EntryPointNotFoundException)
        {
            Log().LogInformation("libsecret is not installed, so the pairing token is kept in the settings file, readable only by this user");
        }
        catch (Exception ex)
        {
            Log().LogWarning(ex, "Could not use the keyring");
        }
        return fallback;
    }

    private static bool Check(IntPtr error, string action)
    {
        if (error == IntPtr.Zero) return true;
        // GError: GQuark domain; gint code; gchar *message.
        var message = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8)) ?? "unknown error";
        g_error_free(error);
        Log().LogWarning("Could not {Action} the keyring: {Message}", action, message);
        return false;
    }

    private static ILogger Log() => AppLogging.For(nameof(LinuxSecretStore));

    /// <summary>A SecretSchema with one string attribute, in unmanaged memory (libsecret reads it during the call).</summary>
    private sealed class Schema : IDisposable
    {
        // struct { const gchar *name; flags; SecretSchemaAttribute attributes[32] { const gchar *name; type; }; gint reserved; gpointer reserved1..7; }
        private const int Size = 8 + 8 + 32 * 16 + 8 + 7 * 8;
        private readonly IntPtr _name = Marshal.StringToCoTaskMemUTF8(SchemaName);
        private readonly IntPtr _attribute = Marshal.StringToCoTaskMemUTF8(Attribute);

        public Schema()
        {
            Handle = Marshal.AllocCoTaskMem(Size);
            for (var i = 0; i < Size; i += 8) Marshal.WriteInt64(Handle, i, 0);
            Marshal.WriteIntPtr(Handle, 0, _name);
            Marshal.WriteInt32(Handle, 8, 0);         // SECRET_SCHEMA_NONE
            Marshal.WriteIntPtr(Handle, 16, _attribute);
            Marshal.WriteInt32(Handle, 24, 0);        // SECRET_SCHEMA_ATTRIBUTE_STRING; the next (zeroed) name ends the list
        }

        public IntPtr Handle { get; }

        public void Dispose()
        {
            Marshal.FreeCoTaskMem(Handle);
            Marshal.FreeCoTaskMem(_name);
            Marshal.FreeCoTaskMem(_attribute);
        }
    }

    /// <summary>The GHashTable of attributes that identifies FlowDesk's item: application = flowdesk.</summary>
    private sealed class Attributes : IDisposable
    {
        private readonly IntPtr _key = Marshal.StringToCoTaskMemUTF8(Attribute);
        private readonly IntPtr _value = Marshal.StringToCoTaskMemUTF8(AttributeValue);

        public Attributes()
        {
            var glib = NativeLibrary.Load(LibGLib);
            Handle = g_hash_table_new(NativeLibrary.GetExport(glib, "g_str_hash"), NativeLibrary.GetExport(glib, "g_str_equal"));
            g_hash_table_insert(Handle, _key, _value);
        }

        public IntPtr Handle { get; }

        public void Dispose()
        {
            g_hash_table_unref(Handle);
            Marshal.FreeCoTaskMem(_key);
            Marshal.FreeCoTaskMem(_value);
        }
    }

    // gboolean is an int.
    [DllImport(KeyringLibrary)]
    private static extern int secret_password_storev_sync(IntPtr schema, IntPtr attributes,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? collection, [MarshalAs(UnmanagedType.LPUTF8Str)] string label,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string password, IntPtr cancellable, out IntPtr error);

    [DllImport(KeyringLibrary)]
    private static extern IntPtr secret_password_lookupv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

    [DllImport(KeyringLibrary)]
    private static extern int secret_password_clearv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

    [DllImport(KeyringLibrary)] private static extern void secret_password_free(IntPtr password);

    [DllImport(LibGLib)] private static extern IntPtr g_hash_table_new(IntPtr hash, IntPtr equal);
    [DllImport(LibGLib)] private static extern int g_hash_table_insert(IntPtr table, IntPtr key, IntPtr value);
    [DllImport(LibGLib)] private static extern void g_hash_table_unref(IntPtr table);
    [DllImport(LibGLib)] private static extern void g_error_free(IntPtr error);
}
