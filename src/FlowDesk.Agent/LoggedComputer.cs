using System.ComponentModel;
using Microsoft.Extensions.Logging;

namespace FlowDesk.Agent;

/// <summary>
/// Logs failures of the real mouse, keyboard and screen calls before passing them on. Without this,
/// a failed click only reaches the model as a generic tool error and leaves no trace.
/// </summary>
internal sealed class LoggedComputer(IComputer inner, ILogger logger) : IComputer
{
    private const int AccessDenied = 5;

    public ScreenSize GetScreenSize() => Run(nameof(GetScreenSize), inner.GetScreenSize);
    public RawScreenshot CaptureScreen() => Run("Screen capture", inner.CaptureScreen);
    public ScreenPoint GetCursorPosition() => Run(nameof(GetCursorPosition), inner.GetCursorPosition);
    public void MoveMouse(ScreenPoint point) => Run("Mouse move", () => inner.MoveMouse(point));
    public void Click(ScreenPoint point, MouseButton button, int clickCount) => Run("Click", () => inner.Click(point, button, clickCount));
    public void Drag(ScreenPoint from, ScreenPoint to) => Run("Drag", () => inner.Drag(from, to));
    public void Scroll(ScreenPoint point, int verticalClicks, int horizontalClicks) => Run("Scroll", () => inner.Scroll(point, verticalClicks, horizontalClicks));
    public void PressKeys(IReadOnlyList<VirtualKey> chord) => Run("Key press", () => inner.PressKeys(chord));
    public void TypeText(string text, TimeSpan delayBetweenKeys) => Run("Typing", () => inner.TypeText(text, delayBetweenKeys));
    public IReadOnlyList<DisplayInfo> GetDisplays() => Run("Listing the displays", inner.GetDisplays);
    public RawScreenshot CaptureDisplay(DisplayInfo display) => Run("Screen capture", () => inner.CaptureDisplay(display));

    private void Run(string operation, Action action) => Run(operation, () => { action(); return 0; });

    private T Run<T>(string operation, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == AccessDenied)
        {
            logger.LogError(ex, "{Operation} was blocked by Windows (access denied). If the application runs as administrator, " +
                                "FlowDesk must run as administrator too; a locked screen or the sign-in screen also blocks input.", operation);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Operation} failed", operation);
            throw;
        }
    }
}
