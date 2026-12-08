namespace FlowDesk.Agent;

public enum OverlayMode
{
    /// <summary>FlowDesk is moving the mouse and typing.</summary>
    Working,
    /// <summary>FlowDesk is paused until the person answers in the web app's chat; they may use the PC.</summary>
    WaitingForUser,
}

/// <summary>What the on-screen frame says.</summary>
public sealed record OverlayState(OverlayMode Mode, string Title, string Hint, string? Detail = null)
{
    public static OverlayState Working(string? detail = null) =>
        new(OverlayMode.Working, "FlowDesk is controlling this computer", "Move the mouse to take over", detail);

    public static OverlayState WaitingForUser(string? question = null) =>
        new(OverlayMode.WaitingForUser, "FlowDesk is waiting for your answer in the chat", "You can use the computer", question);
}

/// <summary>
/// A frame around the screen, like the border a meeting app draws while you share your screen, so
/// anyone at the PC can see that FlowDesk is in control. It lets clicks through and stays out of the
/// screenshots FlowDesk takes.
/// </summary>
public interface IScreenOverlay
{
    /// <summary>Shows the frame, or updates what it says.</summary>
    void Show(OverlayState state);

    void Hide();

    /// <summary>
    /// Keeps the frame out of a screenshot. Where Windows can exclude the window from captures this
    /// does nothing; otherwise the frame is hidden until the returned object is disposed.
    /// </summary>
    IDisposable ConcealForCapture();
}

public sealed class NullScreenOverlay : IScreenOverlay
{
    public static NullScreenOverlay Instance { get; } = new();
    public void Show(OverlayState state) { }
    public void Hide() { }
    public IDisposable ConcealForCapture() => NoopDisposable.Instance;
}

internal sealed class NoopDisposable : IDisposable
{
    public static NoopDisposable Instance { get; } = new();
    public void Dispose() { }
}
