namespace FlowDesk.Agent.Linux;

/// <summary>
/// Whether this Linux desktop session is one FlowDesk can see and control. It works in X11 (Xorg) sessions. In a
/// Wayland session, apps may not read the screen or send input to other apps without the desktop's screen-sharing
/// prompts, which FlowDesk does not use yet, so it says how to log in to an X11 session instead.
/// </summary>
public static class LinuxSession
{
    public const string WaylandMessage =
        "This Linux desktop runs a Wayland session, where FlowDesk cannot see or control the screen yet. Log out, " +
        "choose the X11 (Xorg) session at the login screen (on Ubuntu: the gear button, then \"Ubuntu on Xorg\"), " +
        "and log in again.";

    public const string NoDisplayMessage =
        "FlowDesk needs a graphical X11 desktop session, and none was found (DISPLAY is not set). Start FlowDesk from " +
        "the desktop, not from a remote shell.";

    /// <summary>Why FlowDesk cannot control this session, or null when it can.</summary>
    public static string? Problem() => Problem(Environment.GetEnvironmentVariable);

    internal static string? Problem(Func<string, string?> env)
    {
        var type = env("XDG_SESSION_TYPE")?.Trim().ToLowerInvariant();
        var wayland = type == "wayland" || (string.IsNullOrEmpty(type) && !string.IsNullOrEmpty(env("WAYLAND_DISPLAY")));
        // XWayland shows only X11 apps to FlowDesk; FLOWDESK_ALLOW_XWAYLAND=1 accepts that for testing.
        if (wayland && env("FLOWDESK_ALLOW_XWAYLAND") != "1") return WaylandMessage;
        return string.IsNullOrEmpty(env("DISPLAY")) ? NoDisplayMessage : null;
    }
}
