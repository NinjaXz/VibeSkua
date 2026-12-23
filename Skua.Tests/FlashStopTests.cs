using System.Reflection;
using Skua.App.Avalonia.Flash;

namespace Skua.Tests;

// Re-review of #85: the Flash call layer answered a stop with an empty value, so the read above it never saw it.
public class FlashStopTests
{
    private static bool IsScriptStop(Exception e) =>
        (bool)typeof(FlashUtil).GetMethod("IsScriptStop", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [e])!;

    [Theory]
    [InlineData(typeof(OperationCanceledException))]
    [InlineData(typeof(TaskCanceledException))]
    [InlineData(typeof(ThreadInterruptedException))]
    public void A_stop_of_the_script_goes_through_on_the_script_thread(Type exception)
    {
        Exception e = (Exception)Activator.CreateInstance(exception)!;
        bool onScript = false, onOther = true;
        Thread script = new(() => onScript = IsScriptStop(e)) { Name = "Script Thread" };
        Thread other = new(() => onOther = IsScriptStop(e)) { Name = "Status bar" };
        script.Start(); other.Start();
        script.Join(); other.Join();

        Assert.True(onScript);
        // Elsewhere (status bar, plugins, shutting down) it stays an empty answer, as before.
        Assert.False(onOther);
    }

    [Fact]
    public void Other_failures_still_give_an_empty_answer_on_the_script_thread()
    {
        bool stop = true;
        Thread script = new(() => stop = IsScriptStop(new InvalidOperationException())) { Name = "Script Thread" };
        script.Start();
        script.Join();
        Assert.False(stop);
    }
}
