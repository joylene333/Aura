using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static FlowDesk.Agent.MacOS.MacNative;

namespace FlowDesk.Agent.MacOS;

/// <summary>
/// Lists a Mac's application windows and brings an application to the front with the Accessibility API
/// (un-minimising its window if needed), falling back to <c>open</c>, which also brings a running app forward.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class MacApplicationWindows(ILogger<MacApplicationWindows>? logger = null) : IApplicationWindows
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Ordinary windows of other applications, front to back; minimised and hidden ones after the visible ones.</summary>
    public IReadOnlyList<AppWindow> List()
    {
        var own = Environment.ProcessId;
        var paths = new Dictionary<int, string?>();
        var seen = new HashSet<long>();
        var windows = new List<AppWindow>();
        foreach (var w in MacWindowList.OnScreen().Concat(MacWindowList.All()))
        {
            if (w.Layer != MacWindowList.NormalLayer || w.ProcessId == own || w.ProcessId <= 0 || !seen.Add(w.Id)) continue;
            if (w.Width <= 1 || w.Height <= 1) continue;
            if (!paths.TryGetValue(w.ProcessId, out var path)) paths[w.ProcessId] = path = ProcessPath(w.ProcessId);
            windows.Add(new AppWindow(w.Id, w.ProcessId, path));
        }
        return windows;
    }

    public bool BringToFront(AppWindow window)
    {
        if (MacWindowList.FrontmostProcessId() == window.ProcessId) return true;
        if (TryRaise(window.ProcessId) && WaitForFront(window.ProcessId)) return true;

        // `open` brings a running application forward the way clicking it in the Dock would.
        var bundle = MacPaths.BundleOf(window.ExecutablePath);
        if (bundle is not null)
        {
            try
            {
                var start = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
                start.ArgumentList.Add(bundle);
                using var process = Process.Start(start);
                process?.WaitForExit(5000);
                if (WaitForFront(window.ProcessId)) return true;
            }
            catch (Exception ex) { _logger.LogDebug(ex, "Could not bring {Bundle} forward with open", bundle); }
        }
        _logger.LogWarning("macOS did not let FlowDesk bring the window to the front");
        return false;
    }

    /// <summary>Makes the application frontmost and raises its first window, restoring it if minimised.</summary>
    private bool TryRaise(int processId)
    {
        if (!MacPermissions.CanControl) return false;
        try
        {
            using var app = new CfObject(AXUIElementCreateApplication(processId));
            if (app.IsNull) return false;
            using var frontmost = new CfString("AXFrontmost");
            var ok = AXUIElementSetAttributeValue(app.Handle, frontmost.Handle, CFBoolean(true)) == AXSuccess;

            using var windowsAttribute = new CfString("AXWindows");
            if (AXUIElementCopyAttributeValue(app.Handle, windowsAttribute.Handle, out var list) == AXSuccess && list != IntPtr.Zero)
            {
                using var windows = new CfObject(list);
                if (CFArrayGetCount(windows.Handle) > 0)
                {
                    var first = CFArrayGetValueAtIndex(windows.Handle, 0);
                    using var minimized = new CfString("AXMinimized");
                    AXUIElementSetAttributeValue(first, minimized.Handle, CFBoolean(false));
                    using var raise = new CfString("AXRaise");
                    AXUIElementPerformAction(first, raise.Handle);
                }
            }
            return ok;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not raise process {ProcessId} with the Accessibility API", processId);
            return false;
        }
    }

    private static bool WaitForFront(int processId)
    {
        for (var i = 0; i < 10; i++)
        {
            if (MacWindowList.FrontmostProcessId() == processId) return true;
            Thread.Sleep(100);
        }
        return false;
    }
}
