using System.Diagnostics;

namespace Skua.Core;

/// <summary>
/// Watches a 32-bit client until it shows its window. A client that ends first, or that shows nothing before the
/// deadline, is a failed 32-bit start: its tab starts again as 64-bit (once), and so do the clients after it.
/// </summary>
public static class ClientStartWatch
{
    /// <summary>
    /// How long a 32-bit client may take to show its window. Generous, because a client on a machine that starts many
    /// at once can be slow without being broken; bounded, so a hung one does not leave an empty tab.
    /// </summary>
    public static readonly TimeSpan Deadline32Bit = TimeSpan.FromSeconds(60);

    /// <summary>Waits until the client shows its window, ends, or the deadline passes.</summary>
    /// <param name="startedAt">Measures the time since the client was started.</param>
    /// <returns>True when the window was shown; false when the client ended or the deadline passed first.</returns>
    public static async Task<bool> WaitForWindowAsync(Func<bool> windowShown, Func<bool> exited, Stopwatch startedAt, TimeSpan deadline,
        CancellationToken token = default, int pollMs = 250)
    {
        while (true)
        {
            if (windowShown())
                return true;
            if (exited() || startedAt.Elapsed >= deadline || token.IsCancellationRequested)
                return windowShown();
            try
            {
                await Task.Delay(pollMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>Whether a client that did not show its window starts again as a 64-bit process.</summary>
    /// <param name="is32Bit">Whether the client was a 32-bit process.</param>
    /// <param name="windowShown">Whether it showed its window after all.</param>
    /// <param name="alreadyRetried">Whether this tab already started again once: a 64-bit failure is not retried.</param>
    /// <param name="tabOpen">Whether the tab is still open and the program not closing.</param>
    public static bool ShouldRetryAs64Bit(bool is32Bit, bool windowShown, bool alreadyRetried, bool tabOpen)
        => is32Bit && !windowShown && !alreadyRetried && tabOpen;
}
