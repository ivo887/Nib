using System;
using Microsoft.UI.Dispatching;

namespace Nib.App.Platform;

/// <summary>
/// Timers on the UI thread that go quiet once the window is closing. The thread keeps running its queue for a moment after the
/// window is gone, and a timer that touches a closed element or visual then ends the app with an error: Windows fails fast on
/// an exception that leaves a dispatcher callback, without <c>Application.UnhandledException</c> or crash.log.
/// </summary>
internal static class UiTimers
{
    /// <summary>The window is closing: no timer and no queued callback may touch the UI any more.</summary>
    public static bool Closed { get; set; }

    /// <summary>Queues work on the UI thread; dropped when the window is closing by the time it runs.</summary>
    public static bool Post(this DispatcherQueue ui, Action action, DispatcherQueuePriority priority = DispatcherQueuePriority.Normal) =>
        ui.TryEnqueue(priority, () => { if (!Closed) action(); });

    public static DispatcherQueueTimer Create(DispatcherQueue ui, double intervalMs, Action tick)
    {
        var t = ui.CreateTimer();
        t.Interval = TimeSpan.FromMilliseconds(intervalMs);
        t.IsRepeating = false;
        t.Tick += (_, _) => { if (!Closed) tick(); };
        return t;
    }
}
