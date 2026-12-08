using FlowDesk.Agent.Windows;

namespace FlowDesk.Agent.Tests;

/// <summary>A test that needs a real Windows desktop; skipped elsewhere.</summary>
public sealed class WindowsDesktopFactAttribute : FactAttribute
{
    public WindowsDesktopFactAttribute()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) Skip = "Needs a Windows desktop.";
    }
}

public class WindowsOverlayLifetimeTests
{
    /// <summary>
    /// The frame is made again each time the settings are applied. A later frame must handle its own messages
    /// even after the first one is gone and collected: before the fix, its messages went to the first frame's
    /// collected window procedure and the process crashed (ExecutionEngineException in DispatchMessage).
    /// </summary>
    [WindowsDesktopFact]
    public void A_frame_made_after_another_was_closed_shows_and_hides()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;

        var first = new WindowsScreenOverlay(OverlayColor.Green);
        first.Show(OverlayState.Working());
        WaitUntil(() => first.IsShown);
        first.Hide();
        first.Dispose();
        first = null;
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        var second = new WindowsScreenOverlay(OverlayColor.Blue);
        try
        {
            Assert.True(second.IsAvailable);
            second.Show(OverlayState.Working());
            Assert.True(WaitUntil(() => second.IsShown), "The second frame's updates did not run.");
            using (second.ConcealForCapture()) { }
            second.Hide();
            Assert.True(WaitUntil(() => !second.IsShown), "The second frame did not hide.");
        }
        finally
        {
            second.Dispose();
        }
    }

    private static bool WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 50; i++)
        {
            if (condition()) return true;
            Thread.Sleep(50);
        }
        return condition();
    }
}
