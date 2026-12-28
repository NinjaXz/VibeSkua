using Skua.Core.Interfaces;

namespace Skua.Core.Scripts;

/// <summary>
/// The pause between reads of the inventory or bank list after a read failed.
/// </summary>
internal static class ItemsReadRetry
{
    public const int Retries = 3;
    public const int DelayMs = 150;

    /// <summary>
    /// Whether this thread may wait between reads. A thread with a synchronization context runs a window (the views
    /// read the inventory too), so it reads again at once instead of freezing the window.
    /// </summary>
    public static bool MayWait => SynchronizationContext.Current is null;

    /// <summary>
    /// Waits before the next read. Throws <see cref="OperationCanceledException"/> as soon as the script running on
    /// this thread is being stopped, so a stopped script never gets an empty list back from a failed read.
    /// </summary>
    public static void Pause(IScriptManager manager)
    {
        CancellationToken token = Thread.CurrentThread.Name == "Script Thread"
            ? manager.ScriptCts?.Token ?? CancellationToken.None
            : CancellationToken.None;
        token.ThrowIfCancellationRequested();
        if (!MayWait)
            return;
        if (token.CanBeCanceled)
        {
            token.WaitHandle.WaitOne(DelayMs);
            token.ThrowIfCancellationRequested();
        }
        else
        {
            Thread.Sleep(DelayMs);
        }
    }
}
