using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.Linux;

/// <summary>
/// Reads the control that has the keyboard focus through AT-SPI, the accessibility interface of Linux desktops,
/// in any application that supports it (GTK and Qt apps, LibreOffice, Firefox, Chromium and Electron apps, Java
/// with the access bridge): its kind, name, value, and for a cell in a table or spreadsheet its row and column.
/// </summary>
/// <remarks>
/// libatspi is not thread-safe and delivers its events through a GLib main loop, so all of its calls run on one
/// thread of FlowDesk's own with its own GLib context. That thread listens for focus changes, because a
/// spreadsheet announces its current cell that way rather than in the tree of controls (a sheet has millions of
/// cells). When no event has named the focus yet, the active window's controls are searched for it.
/// Applications only describe themselves while the desktop's accessibility support is on, so the reader turns it
/// on (as a screen reader does) for the applications started after it.
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed partial class LinuxFocusReader : IFocusReader
{
    private const string LibAtspi = "libatspi.so.0";
    private const string LibGLib = "libglib-2.0.so.0";
    private const string LibGObject = "libgobject-2.0.so.0";
    private const string LibGio = "libgio-2.0.so.0";

    // AtspiStateType and AtspiRole values (atspi-constants.h).
    private const int StateActive = 1, StateDefunct = 6, StateEditable = 7, StateFocused = 12, StateManagesDescendants = 31;
    private const int RolePasswordText = 40, RoleMenuBar = 34, RoleStatusBar = 54, RoleToolBar = 63, RoleDocumentFrame = 82, RoleDocumentWeb = 95;
    private const int CoordScreen = 0;
    private const nuint GTypeObject = 20 << 2; // G_TYPE_OBJECT

    /// <summary>The fallback search looks at no more controls than this, so a huge window cannot hold it up.</summary>
    private const int MaxSearched = 3000;

    /// <summary>Text longer than this is not read in full: the model sees 200 characters at most.</summary>
    private const int MaxTextRead = 1000;

    private static readonly Lazy<LinuxFocusReader> Instance = new(() => new LinuxFocusReader());

    private readonly ConcurrentQueue<Action> _work = new();
    private readonly ManualResetEventSlim _started = new();
    private ILogger _logger = NullLogger.Instance;
    private IntPtr _context;
    private volatile bool _available;
    private int _pending;

    // Only touched on the reader's thread. Each holds a reference.
    /// <summary>The last control an event said has the focus.</summary>
    private static IntPtr _focused;

    /// <summary>The last item a table or list named as its current one (a spreadsheet's current cell), and that table.</summary>
    private static IntPtr _item, _itemContainer;

    /// <summary>The reader for this process: libatspi keeps one connection per process, so there is only one.</summary>
    public static LinuxFocusReader Create(ILogger? logger = null)
    {
        var reader = Instance.Value;
        if (logger is not null) reader._logger = logger;
        return reader;
    }

    private LinuxFocusReader() { }

    private readonly Lock _startGate = new();
    private Thread? _thread;

    public FocusedControl? Read(TimeSpan timeout)
    {
        Start();
        if (!_started.Wait(timeout) || !_available) return null;
        // One read at a time: if the last one is still stuck on an application that does not answer, skip this one.
        if (Interlocked.CompareExchange(ref _pending, 1, 0) != 0) return null;

        int activePid;
        X11Rect monitor;
        try
        {
            (activePid, monitor) = X11.Shared.Run(x =>
            {
                var active = x.ActiveWindow();
                return (active == 0 ? 0 : x.ProcessOf(active), x.PrimaryMonitor());
            });
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _pending, 0);
            _logger.LogDebug(ex, "Could not find the active window");
            return null;
        }

        var result = new TaskCompletionSource<FocusedControl?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Enqueue(() =>
        {
            try { result.TrySetResult(activePid > 0 ? ReadOnThread(activePid, monitor) : null); }
            catch (Exception ex) { result.TrySetException(ex); }
            finally { Volatile.Write(ref _pending, 0); }
        });
        g_main_context_wakeup(_context);

        try
        {
            if (result.Task.Wait(timeout)) return result.Task.Result;
            _logger.LogDebug("The focused control did not answer within {Ms:0} ms", timeout.TotalMilliseconds);
        }
        catch (AggregateException ex)
        {
            _logger.LogDebug(ex.InnerException, "Could not read the focused control");
        }
        return null;
    }

    private void Start()
    {
        lock (_startGate)
        {
            if (_thread is not null) return;
            _thread = new Thread(Run) { IsBackground = true, Name = "FlowDesk AT-SPI" };
            _thread.Start();
        }
    }

    // ---- the reader's thread ------------------------------------------------------------------

    private unsafe void Run()
    {
        try
        {
            if (!HasSessionBus())
            {
                _logger.LogInformation("There is no D-Bus session, so FlowDesk cannot read which control has the keyboard focus");
                return;
            }

            _context = g_main_context_new();
            g_main_context_push_thread_default(_context);
            TurnOnAccessibility();

            var init = atspi_init();
            if (init > 1)
            {
                _logger.LogInformation("The desktop's accessibility service is not available ({Code}), so FlowDesk cannot read which control has the keyboard focus", init);
                return;
            }
            atspi_set_main_context(_context);
            atspi_set_timeout(400, 2000);

            var listener = atspi_event_listener_new(&OnEvent, IntPtr.Zero, IntPtr.Zero);
            foreach (var type in new[] { "object:state-changed:focused", "object:active-descendant-changed" })
            {
                atspi_event_listener_register(listener, type, out var error);
                if (Failed(error)) _logger.LogDebug("Could not listen for {Event} events", type);
            }
            _available = true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _logger.LogInformation("libatspi is not installed, so FlowDesk cannot read which control has the keyboard focus");
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not start reading the keyboard focus");
            return;
        }
        finally
        {
            _started.Set();
        }

        while (true)
        {
            // Waits for an event, or for a read to be queued (g_main_context_wakeup).
            g_main_context_iteration(_context, 1);
            while (_work.TryDequeue(out var work)) work();
        }
    }

    private static bool HasSessionBus() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")) ||
        (Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime && File.Exists(Path.Combine(runtime, "bus")));

    /// <summary>
    /// Sets org.a11y.Status.IsEnabled, which tells applications (Qt and LibreOffice among them) to describe their
    /// controls; screen readers set it the same way. Applications already running may only notice it on restart.
    /// </summary>
    private void TurnOnAccessibility()
    {
        var bus = g_bus_get_sync(2 /* G_BUS_TYPE_SESSION */, IntPtr.Zero, out var error);
        if (Failed(error) || bus == IntPtr.Zero) return;
        try
        {
            var parameters = g_variant_new_tuple(
                [g_variant_new_string("org.a11y.Status"), g_variant_new_string("IsEnabled"), g_variant_new_variant(g_variant_new_boolean(1))], 3);
            var reply = g_dbus_connection_call_sync(bus, "org.a11y.Bus", "/org/a11y/bus", "org.freedesktop.DBus.Properties", "Set",
                parameters, IntPtr.Zero, 0, 2000, IntPtr.Zero, out error);
            if (reply != IntPtr.Zero) g_variant_unref(reply);
            if (!Failed(error)) _logger.LogInformation("Turned on the desktop's accessibility support, so applications report which control has the keyboard focus");
        }
        finally
        {
            g_object_unref(bus);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnEvent(IntPtr e, IntPtr userData)
    {
        try
        {
            // struct AtspiEvent { gchar *type; AtspiAccessible *source; gint detail1; gint detail2; GValue any_data; ... }
            var type = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(e, 0)) ?? "";
            var source = Marshal.ReadIntPtr(e, 8);
            var detail1 = Marshal.ReadInt32(e, 16);
            if (type.StartsWith("object:state-changed:focused", StringComparison.Ordinal))
            {
                if (detail1 == 1) Hold(ref _focused, source);
                else if (source == _focused) Hold(ref _focused, IntPtr.Zero);
            }
            else if (type.StartsWith("object:active-descendant-changed", StringComparison.Ordinal) &&
                     g_type_check_value_holds(e + 24, GTypeObject) != 0 && g_value_get_object(e + 24) is var child and not 0)
            {
                Hold(ref _item, child);
                Hold(ref _itemContainer, source);
            }
        }
        catch
        {
            // Nothing may escape into native code.
        }
        finally
        {
            g_boxed_free(atspi_event_get_type(), e); // the event belongs to the listener (transfer full)
        }
    }

    private static void Hold(ref IntPtr field, IntPtr accessible)
    {
        if (accessible != IntPtr.Zero) g_object_ref(accessible);
        if (field != IntPtr.Zero) g_object_unref(field);
        field = accessible;
    }

    private FocusedControl? ReadOnThread(int activePid, X11Rect monitor)
    {
        // The control the last event named, if it is still there, in the active application, and still focused
        // (an application does not always say when its focus moves on). A control that has the focus can contain
        // another that has it too (a window pane and the sheet in it): the innermost one counts, so a container
        // is searched.
        var element = IntPtr.Zero;
        if (_focused != IntPtr.Zero)
        {
            atspi_accessible_clear_cache_single(_focused);
            if (!HasState(_focused, StateDefunct) && ProcessId(_focused) == activePid && HasState(_focused, StateFocused))
            {
                var searched = 0;
                element = FindFocused(_focused, ref searched, inside: true);
            }
        }
        if (element == IntPtr.Zero) element = Search(activePid);
        if (element == IntPtr.Zero) return null;

        // A table or list that keeps the focus itself: its current item is what the person works in.
        if (HasState(element, StateManagesDescendants) && CurrentItem(element) is var item and not 0)
        {
            g_object_unref(element);
            element = item;
        }
        try
        {
            return Describe(element, activePid, monitor);
        }
        finally
        {
            g_object_unref(element);
        }
    }

    /// <summary>
    /// The current item of a table or list, with a reference held: the one it last announced, or the one item it has
    /// selected; else zero.
    /// </summary>
    private static IntPtr CurrentItem(IntPtr container)
    {
        if (_itemContainer == container && _item != IntPtr.Zero)
        {
            atspi_accessible_clear_cache_single(_item);
            if (!HasState(_item, StateDefunct)) return g_object_ref(_item);
        }
        return SelectedChild(container);
    }

    /// <summary>The focused control in the active window of an application, with a reference held; else zero.</summary>
    private static IntPtr Search(int pid)
    {
        var desktop = atspi_get_desktop(0);
        if (desktop == IntPtr.Zero) return IntPtr.Zero;
        try
        {
            var count = atspi_accessible_get_child_count(desktop, out var error);
            if (Failed(error)) return IntPtr.Zero;
            for (var i = 0; i < count; i++)
            {
                var app = atspi_accessible_get_child_at_index(desktop, i, out error);
                if (Failed(error) || app == IntPtr.Zero) continue;
                try
                {
                    if (ProcessId(app) != pid) continue;
                    var searched = 0;
                    var windows = atspi_accessible_get_child_count(app, out error);
                    if (Failed(error)) continue;
                    for (var w = 0; w < windows; w++)
                    {
                        var window = atspi_accessible_get_child_at_index(app, w, out error);
                        if (Failed(error) || window == IntPtr.Zero) continue;
                        try
                        {
                            if (!HasState(window, StateActive)) continue;
                            if (FindFocused(window, ref searched) is var found and not 0) return found;
                        }
                        finally { g_object_unref(window); }
                    }
                }
                finally { g_object_unref(app); }
            }
            return IntPtr.Zero;
        }
        finally
        {
            g_object_unref(desktop);
        }
    }

    /// <summary>The innermost focused control in or at an element, with a reference held; else zero.</summary>
    /// <param name="inside">The element is the one an event named: search all of it.</param>
    private static IntPtr FindFocused(IntPtr element, ref int searched, bool inside = false)
    {
        if (++searched > MaxSearched) return IntPtr.Zero;
        var focused = HasState(element, StateFocused);
        // A table or list with very many children announces its current item through events instead.
        if (HasState(element, StateManagesDescendants)) return focused ? g_object_ref(element) : IntPtr.Zero;
        // Menus, tool bars and status bars are large, and seldom keep the focus while the person works in a
        // document: when one has it, an event names it or a control in it.
        if (!inside && !focused && atspi_accessible_get_role(element, out var roleError) is RoleMenuBar or RoleToolBar or RoleStatusBar &&
            !Failed(roleError))
            return IntPtr.Zero;

        var count = Math.Min(atspi_accessible_get_child_count(element, out var error), 500);
        if (Failed(error)) count = 0;
        for (var i = 0; i < count && searched <= MaxSearched; i++)
        {
            var child = atspi_accessible_get_child_at_index(element, i, out error);
            if (Failed(error) || child == IntPtr.Zero) continue;
            try
            {
                if (FindFocused(child, ref searched, inside) is var found and not 0) return found;
            }
            finally { g_object_unref(child); }
        }
        return focused ? g_object_ref(element) : IntPtr.Zero;
    }

    /// <summary>For a focused table that holds its own focus, the one item it has selected (its current cell); else zero.</summary>
    private static IntPtr SelectedChild(IntPtr element)
    {
        var selection = atspi_accessible_get_selection_iface(element);
        if (selection == IntPtr.Zero) return IntPtr.Zero;
        try
        {
            if (atspi_selection_get_n_selected_children(selection, out var error) != 1 || Failed(error)) return IntPtr.Zero;
            var child = atspi_selection_get_selected_child(selection, 0, out error);
            return Failed(error) ? IntPtr.Zero : child;
        }
        finally { g_object_unref(selection); }
    }

    private static FocusedControl Describe(IntPtr element, int pid, X11Rect monitor)
    {
        var role = atspi_accessible_get_role(element, out var error);
        Failed(error);
        var password = role == RolePasswordText;
        var roleName = TakeString(atspi_accessible_get_role_name(element, out error), error);
        var name = TakeString(atspi_accessible_get_name(element, out error), error);

        int? row = null, column = null;
        var cell = atspi_accessible_get_table_cell(element);
        if (cell != IntPtr.Zero)
        {
            try
            {
                atspi_table_cell_get_position(cell, out var r, out var c, out error);
                if (!Failed(error) && r >= 0 && c >= 0) (row, column) = (r, c);
            }
            finally { g_object_unref(cell); }
        }

        return new FocusedControl(
            ProcessId: pid,
            Role: string.IsNullOrWhiteSpace(roleName) ? "control" : roleName.Trim(),
            Name: name?.Trim() ?? "",
            Value: password ? null : Value(element),
            IsPassword: password,
            Row: row,
            Column: column,
            Bounds: Bounds(element, monitor),
            // A browser's page itself (Firefox, Chromium): a click on a label or the background leaves the focus there.
            IsWebPage: role is RoleDocumentWeb or RoleDocumentFrame && !HasState(element, StateEditable));
    }

    /// <summary>The control's text, or its number for a slider or spin button; never called for a password field.</summary>
    private static string? Value(IntPtr element)
    {
        var text = atspi_accessible_get_text_iface(element);
        if (text != IntPtr.Zero)
        {
            try
            {
                var length = atspi_text_get_character_count(text, out var error);
                if (!Failed(error) && length >= 0)
                    return TakeString(atspi_text_get_text(text, 0, Math.Min(length, MaxTextRead), out error), error) ?? "";
            }
            finally { g_object_unref(text); }
        }

        var value = atspi_accessible_get_value_iface(element);
        if (value != IntPtr.Zero)
        {
            try
            {
                var number = atspi_value_get_current_value(value, out var error);
                if (!Failed(error)) return number.ToString("G15", System.Globalization.CultureInfo.InvariantCulture);
            }
            finally { g_object_unref(value); }
        }
        return null;
    }

    /// <summary>Where the control is, relative to the primary monitor like screenshots.</summary>
    private static ScreenRect? Bounds(IntPtr element, X11Rect monitor)
    {
        var component = atspi_accessible_get_component_iface(element);
        if (component == IntPtr.Zero) return null;
        try
        {
            var rect = atspi_component_get_extents(component, CoordScreen, out var error);
            if (Failed(error) || rect == IntPtr.Zero) return null;
            try
            {
                // struct AtspiRect { gint x, y, width, height; }
                var bounds = new ScreenRect(Marshal.ReadInt32(rect, 0) - monitor.X, Marshal.ReadInt32(rect, 4) - monitor.Y,
                    Marshal.ReadInt32(rect, 8), Marshal.ReadInt32(rect, 12));
                return bounds.IsEmpty ? null : bounds;
            }
            finally { g_free(rect); }
        }
        finally { g_object_unref(component); }
    }

    private static int ProcessId(IntPtr element)
    {
        var pid = atspi_accessible_get_process_id(element, out var error);
        return Failed(error) ? 0 : (int)pid;
    }

    private static bool HasState(IntPtr element, int state)
    {
        var set = atspi_accessible_get_state_set(element);
        if (set == IntPtr.Zero) return false;
        try { return atspi_state_set_contains(set, state) != 0; }
        finally { g_object_unref(set); }
    }

    private static string? TakeString(IntPtr text, IntPtr error)
    {
        if (Failed(error) || text == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(text); }
        finally { g_free(text); }
    }

    /// <summary>Frees a GError, if there is one, and says whether there was.</summary>
    private static bool Failed(IntPtr error)
    {
        if (error == IntPtr.Zero) return false;
        g_error_free(error);
        return true;
    }

    // ---- libatspi, GLib, GObject and GIO -------------------------------------------------------

    [DllImport(LibAtspi)] private static extern int atspi_init();
    [DllImport(LibAtspi)] private static extern void atspi_set_main_context(IntPtr context);
    [DllImport(LibAtspi)] private static extern void atspi_set_timeout(int value, int startupTime);
    [DllImport(LibAtspi)] private static extern unsafe IntPtr atspi_event_listener_new(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> callback, IntPtr userData, IntPtr destroy);
    [DllImport(LibAtspi)] private static extern int atspi_event_listener_register(IntPtr listener, [MarshalAs(UnmanagedType.LPUTF8Str)] string type, out IntPtr error);
    [DllImport(LibAtspi)] private static extern nuint atspi_event_get_type();
    [DllImport(LibAtspi)] private static extern IntPtr atspi_get_desktop(int index);
    [DllImport(LibAtspi)] private static extern int atspi_accessible_get_child_count(IntPtr accessible, out IntPtr error);
    [DllImport(LibAtspi)] private static extern IntPtr atspi_accessible_get_child_at_index(IntPtr accessible, int index, out IntPtr error);
    [DllImport(LibAtspi)] private static extern int atspi_accessible_get_role(IntPtr accessible, out IntPtr error);
    [DllImport(LibAtspi)] private static extern IntPtr atspi_accessible_get_role_name(IntPtr accessible, out IntPtr error);
    [DllImport(LibAtspi)] private static extern IntPtr atspi_accessible_get_name(IntPtr accessible, out IntPtr error);
    [DllImport(LibAtspi)] private static extern uint atspi_accessible_get_process_id(IntPtr accessible, out IntPtr error);
    [DllImport(LibAtspi)] private static extern IntPtr atspi_accessible_get_state_set(IntPtr accessible);
    [DllImport(LibAtspi)] private static extern int atspi_state_set_contains(IntPtr set, int state);
    [DllImport(LibAtspi)] private static extern void atspi_accessible_clear_cache_single(IntPtr accessible);
    [DllImport(LibAtspi)] private static extern IntPtr atspi_accessible_get_text_iface(IntPtr accessible);
    [DllImport(LibAtspi)] private static extern int atspi_text_get_character_count(IntPtr text, out IntPtr error);
    [DllImport(LibAtspi)] private static extern IntPtr atspi_text_get_text(IntPtr text, int start, int end, out IntPtr error);
    [DllImport(LibAtspi)] private static extern IntPtr atspi_accessible_get_value_iface(IntPtr accessible);
    [DllImport(LibAtspi)] private static extern double atspi_value_get_current_value(IntPtr value, out IntPtr error);
    [DllImport(LibAtspi)] private static extern IntPtr atspi_accessible_get_table_cell(IntPtr accessible);
    [DllImport(LibAtspi)] private static extern int atspi_table_cell_get_position(IntPtr cell, out int row, out int column, out IntPtr error);
    [DllImport(LibAtspi)] private static extern IntPtr atspi_accessible_get_selection_iface(IntPtr accessible);
    [DllImport(LibAtspi)] private static extern int atspi_selection_get_n_selected_children(IntPtr selection, out IntPtr error);
    [DllImport(LibAtspi)] private static extern IntPtr atspi_selection_get_selected_child(IntPtr selection, int index, out IntPtr error);
    [DllImport(LibAtspi)] private static extern IntPtr atspi_accessible_get_component_iface(IntPtr accessible);
    [DllImport(LibAtspi)] private static extern IntPtr atspi_component_get_extents(IntPtr component, int coordType, out IntPtr error);

    [DllImport(LibGLib)] private static extern IntPtr g_main_context_new();
    [DllImport(LibGLib)] private static extern void g_main_context_push_thread_default(IntPtr context);
    [DllImport(LibGLib)] private static extern int g_main_context_iteration(IntPtr context, int mayBlock);
    [DllImport(LibGLib)] private static extern void g_main_context_wakeup(IntPtr context);
    [DllImport(LibGLib)] private static extern void g_free(IntPtr memory);
    [DllImport(LibGLib)] private static extern void g_error_free(IntPtr error);
    [DllImport(LibGLib)] private static extern IntPtr g_variant_new_string([MarshalAs(UnmanagedType.LPUTF8Str)] string text);
    [DllImport(LibGLib)] private static extern IntPtr g_variant_new_boolean(int value);
    [DllImport(LibGLib)] private static extern IntPtr g_variant_new_variant(IntPtr value);
    [DllImport(LibGLib)] private static extern IntPtr g_variant_new_tuple(IntPtr[] children, nuint count);
    [DllImport(LibGLib)] private static extern void g_variant_unref(IntPtr value);

    [DllImport(LibGObject)] private static extern IntPtr g_object_ref(IntPtr instance);
    [DllImport(LibGObject)] private static extern void g_object_unref(IntPtr instance);
    [DllImport(LibGObject)] private static extern void g_boxed_free(nuint type, IntPtr boxed);
    [DllImport(LibGObject)] private static extern int g_type_check_value_holds(IntPtr value, nuint type);
    [DllImport(LibGObject)] private static extern IntPtr g_value_get_object(IntPtr value);

    [DllImport(LibGio)] private static extern IntPtr g_bus_get_sync(int busType, IntPtr cancellable, out IntPtr error);
    [DllImport(LibGio)] private static extern IntPtr g_dbus_connection_call_sync(IntPtr connection,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string busName, [MarshalAs(UnmanagedType.LPUTF8Str)] string objectPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string interfaceName, [MarshalAs(UnmanagedType.LPUTF8Str)] string methodName,
        IntPtr parameters, IntPtr replyType, int flags, int timeoutMs, IntPtr cancellable, out IntPtr error);
}
