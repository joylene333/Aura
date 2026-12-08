using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Agent.MacOS;

/// <summary>
/// The two macOS permissions FlowDesk needs, which only the person at the Mac can grant in System Settings:
/// Screen Recording (to see the screen) and Accessibility (to send mouse and keyboard input and read
/// windows). Without them macOS does not fail loudly: screenshots show only the desktop and input is
/// dropped. So FlowDesk checks first and says what to turn on.
/// </summary>
[SupportedOSPlatform("macos")]
public static class MacPermissions
{
    public const string ScreenRecordingMissing =
        "FlowDesk may not see this Mac's screen yet. On the Mac, open System Settings > Privacy & Security > Screen & System Audio Recording, " +
        "turn on FlowDesk, then quit and reopen FlowDesk.";

    public const string AccessibilityMissing =
        "FlowDesk may not control this Mac yet. On the Mac, open System Settings > Privacy & Security > Accessibility, " +
        "turn on FlowDesk, then try again.";

    private static int _askedScreen, _askedAccessibility;

    public static bool CanRecordScreen => MacNative.CGPreflightScreenCaptureAccess();

    public static bool CanControl => MacNative.AXIsProcessTrusted();

    /// <summary>Asks macOS to show its permission prompts, once per run, for what is missing.</summary>
    public static void RequestMissing(ILogger? logger = null)
    {
        logger ??= NullLogger.Instance;
        try
        {
            if (!CanRecordScreen && Interlocked.Exchange(ref _askedScreen, 1) == 0)
            {
                logger.LogWarning("Screen Recording is not allowed for FlowDesk; asking macOS to show its prompt");
                MacNative.CGRequestScreenCaptureAccess();
            }
            if (!CanControl && Interlocked.Exchange(ref _askedAccessibility, 1) == 0)
            {
                logger.LogWarning("Accessibility is not allowed for FlowDesk; asking macOS to show its prompt");
                using var key = new CfString("AXTrustedCheckOptionPrompt"); // the value of kAXTrustedCheckOptionPrompt
                using var options = new CfObject(MacNative.CreateDictionary([key.Handle], [MacNative.CFBoolean(true)]));
                MacNative.AXIsProcessTrustedWithOptions(options.Handle);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not ask macOS for FlowDesk's permissions");
        }
    }

    public static void EnsureScreenRecording()
    {
        if (CanRecordScreen) return;
        RequestMissing();
        throw new InvalidOperationException(ScreenRecordingMissing);
    }

    public static void EnsureAccessibility()
    {
        if (CanControl) return;
        RequestMissing();
        throw new InvalidOperationException(AccessibilityMissing);
    }
}
