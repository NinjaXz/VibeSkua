using CommunityToolkit.Mvvm.Messaging;
using Skua.Core;
using Skua.Core.Interfaces;
using Skua.Core.Messaging;
using Skua.Core.Models;
using Skua.Core.Scripts;
using Skua.Core.Services;

namespace Skua.Tests;

public class StabilityTests : IAsyncLifetime
{
    private static readonly string _worker = Path.Combine(AppContext.BaseDirectory, "Skua.Tests.exe");
    private readonly TestClient _client = TestClient.Instance;
    private IScriptManager Manager => _client.Manager;

    public Task InitializeAsync() => _client.ResetAsync();

    public Task DisposeAsync()
    {
        CompilerWorker.ExecutablePath = null;
        return _client.ResetAsync();
    }

    [Fact]
    public async Task Stopping_a_script_stuck_in_a_wait_ends_it()
    {
        Manager.SetLoadedScript(TestEnvironment.WriteScript("A/Stuck.cs", "Thread.Sleep(Timeout.Infinite);"));
        Assert.Null(await Manager.StartScript());
        await Manager.StopScript();
        Assert.True(SpinWait.SpinUntil(() => !Manager.ScriptRunning, 5000));
    }

    // Review of #88: the stop left its mark for the next run, whose crash then looked like a normal stop.
    [Fact]
    public async Task A_crash_after_a_stop_during_compile_is_still_reported()
    {
        object recipient = new();
        int errors = 0;
        StrongReferenceMessenger.Default.Register<ScriptErrorMessage, int>(recipient, (int)MessageChannels.ScriptStatus, (_, _) => Interlocked.Increment(ref errors));
        try
        {
            Manager.SetLoadedScript(TestEnvironment.WriteScript("A/StoppedEarly.cs"));
            Task<Exception?> start = Manager.StartScript();
            await Manager.StopScript();
            Assert.False(Manager.ScriptRunning); // a new start right after the stop is not refused
            Assert.IsAssignableFrom<OperationCanceledException>(await start);

            Manager.SetLoadedScript(TestEnvironment.WriteScript("A/Crashes.cs", "throw new InvalidOperationException(\"crash\");"));
            Assert.Null(await Manager.StartScript());
            Assert.True(SpinWait.SpinUntil(() => !Manager.ScriptRunning, 5000));
            Assert.Equal(1, errors);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(recipient);
        }
    }

    // The stop interrupts the script's thread when it takes long. Landing in the cleanup, that closed the client.
    [Fact]
    public async Task Stopping_never_interrupts_the_cleanup_after_a_script()
    {
        object recipient = new();
        Exception? interrupted = null;
        bool cleaned = false;
        StrongReferenceMessenger.Default.Register<ScriptStoppingMessage, int>(recipient, (int)MessageChannels.ScriptStatus, (_, _) =>
        {
            try { Thread.Sleep(14000); }
            catch (ThreadInterruptedException e) { interrupted = e; }
            cleaned = true;
        });
        try
        {
            Manager.SetLoadedScript(TestEnvironment.WriteScript("A/Waits.cs", "while (!bot.Manager.ShouldExit) Thread.Sleep(10);"));
            Assert.Null(await Manager.StartScript());
            await Manager.StopScript();
            Assert.True(SpinWait.SpinUntil(() => !Manager.ScriptRunning, 15000));
            Assert.True(cleaned);
            Assert.Null(interrupted);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(recipient);
        }
    }

    [Fact]
    public async Task A_failing_listener_does_not_leave_the_script_running()
    {
        object recipient = new();
        StrongReferenceMessenger.Default.Register<ScriptStoppedMessage, int>(recipient, (int)MessageChannels.ScriptStatus, (_, _) => throw new InvalidOperationException("listener"));
        try
        {
            Manager.SetLoadedScript(TestEnvironment.WriteScript("A/Short.cs"));
            Assert.Null(await Manager.StartScript());
            Assert.True(SpinWait.SpinUntil(() => !Manager.ScriptRunning, 5000));
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(recipient);
        }
    }

    [Fact]
    public async Task The_compiler_helper_runs_scripts_and_reports_the_same_errors()
    {
        Assert.False(SkuaCompilerErrors("A/BadHere.cs", null, out string here));
        // Errors are never cached, so this compile runs again; the count shows the helper answered it, not the
        // client's fallback (which would report the same errors).
        int helperResults = CompilerWorker.HelperResults;
        Assert.False(SkuaCompilerErrors("A/BadHere.cs", _worker, out string helper));
        Assert.True(CompilerWorker.HelperResults > helperResults, "The helper did not answer the compile.");
        Assert.Contains("CS", here);
        Assert.Equal(here, helper);

        CompilerWorker.ExecutablePath = _worker;
        Manager.SetLoadedScript(TestEnvironment.WriteScript("A/Helped.cs"));
        Assert.Null(await Manager.StartScript());
        Assert.Equal("Helped_Own", await _client.StorageOfRunAsync());
    }

    [Fact]
    public async Task A_compiler_helper_that_does_not_work_is_replaced_by_the_client()
    {
        // Starts and ends at once, without answering
        CompilerWorker.ExecutablePath = Path.Combine(Environment.SystemDirectory, "whoami.exe");
        Manager.SetLoadedScript(TestEnvironment.WriteScript("A/Alone.cs"));
        Assert.Null(await Manager.StartScript());
        Assert.Equal("Alone_Own", await _client.StorageOfRunAsync());
    }

    private bool SkuaCompilerErrors(string script, string? worker, out string error)
    {
        CompilerWorker.ExecutablePath = worker;
        Manager.SetLoadedScript(TestEnvironment.WriteScript(script, "int x = \"text\"; Missing();"));
        Exception? e = Manager.StartScript().GetAwaiter().GetResult();
        error = e?.Message ?? string.Empty;
        return e is null;
    }
}
