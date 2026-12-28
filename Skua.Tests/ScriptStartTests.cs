using CommunityToolkit.Mvvm.Messaging;
using Avalonia.Threading;
using Skua.App.Avalonia.ViewModels;
using Skua.App.Avalonia.ViewModels.AppLogs;
using Skua.Core.Interfaces;
using Skua.Core.Models;
using Skua.Shared.Avalonia.Services;
using Skua.Shared.Avalonia.ViewModels;

namespace Skua.Tests;

public class ScriptStartTests : IAsyncLifetime
{
    private const string UntilReleased = """while (AppDomain.CurrentDomain.GetData("test.release") == null && !bot.Manager.ShouldExit) Thread.Sleep(10);""";
    private readonly TestClient _client = TestClient.Instance;
    private IScriptManager Manager => _client.Manager;
    private readonly string _farm = TestEnvironment.WriteScript("A/Farm.cs");
    private readonly string _other = TestEnvironment.WriteScript("A/Other.cs");
    private readonly string _broken = TestEnvironment.WriteScript("A/Broken.cs", "this is not C#");

    public Task InitializeAsync() => _client.ResetAsync();
    public Task DisposeAsync() => _client.ResetAsync();

    private static string Remember(string account, string script, string name)
    {
        string key = ScriptOptionProfiles.ScriptKey(script);
        string storage = ScriptOptionProfiles.Create(key, name)!.Storage;
        File.WriteAllText(ScriptOptionProfiles.OptionsFile(storage), $"Options:who={name}\n");
        ScriptOptionProfiles.SetSelection(account, key, storage);
        return storage;
    }

    private async Task<string?> RunAsync(Func<Task<Exception?>> start)
    {
        Assert.Null(await start());
        return await _client.StorageOfRunAsync();
    }

    [Fact]
    public async Task Account_start_uses_that_accounts_profile_unless_the_launcher_set_one()
    {
        string alice = Remember("alice", _farm, "Alice's"), bob = Remember("bob", _farm, "Bob's");
        Manager.SetLoadedScript(_farm);
        _client.LaunchedAs = "alice";
        Assert.Equal(alice, await RunAsync(Manager.StartScriptWithAccountOptions));
        Assert.Equal("Alice's", TestClient.Who);

        // Bob logs in by hand in the client launched for Alice
        _client.LoggedInAs = "bob";
        Assert.Equal(bob, await RunAsync(Manager.StartScriptWithAccountOptions));

        Manager.OverrideStorage = "Queue_x";
        Assert.Equal("Queue_x", await RunAsync(Manager.StartScriptWithAccountOptions));
    }

    [Fact]
    public async Task Restart_keeps_the_last_options_only_for_the_same_script_and_account()
    {
        string alice = Remember("alice", _farm, "Alice's"), bob = Remember("bob", _farm, "Bob's"), aliceOther = Remember("alice", _other, "Other");
        _client.LoggedInAs = "alice";
        Manager.SetLoadedScript(_farm);
        Manager.OverrideStorage = "Queue_x";
        Assert.Equal("Queue_x", await RunAsync(Manager.StartScript));
        Manager.OverrideStorage = null;

        Assert.Equal("Queue_x", await RunAsync(Manager.StartScriptWithLastOptions));
        // Disconnected during a re-login: still the same account
        _client.LoggedInAs = null;
        Assert.Equal("Queue_x", await RunAsync(Manager.StartScriptWithLastOptions));

        _client.LoggedInAs = "bob";
        Assert.Equal(bob, await RunAsync(Manager.StartScriptWithLastOptions));
        _client.LoggedInAs = "alice";
        Assert.Equal(alice, await RunAsync(Manager.StartScriptWithLastOptions));
        Manager.SetLoadedScript(_other);
        Assert.Equal(aliceOther, await RunAsync(Manager.StartScriptWithLastOptions));
    }

    [Fact]
    public async Task Restart_after_the_profile_was_deleted_uses_Default()
    {
        string alice = Remember("alice", _farm, "Alice's");
        _client.LoggedInAs = "alice";
        Manager.SetLoadedScript(_farm);
        Assert.Equal(alice, await RunAsync(Manager.StartScriptWithAccountOptions));
        ScriptOptionProfiles.Delete(ScriptOptionProfiles.ScriptKey(_farm), alice);

        Assert.Equal("Farm_Own", await RunAsync(Manager.StartScriptWithLastOptions));
        Assert.Contains(_client.Log.GetLogs(LogType.Script), l => l.Contains("no longer exists"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_with_a_profile_that_cannot_be_checked_uses_Default(bool locked)
    {
        string alice = Remember("alice", _farm, "Alice's");
        _client.LoggedInAs = "alice";
        Manager.SetLoadedScript(_farm);
        Assert.Equal(alice, await RunAsync(Manager.StartScriptWithAccountOptions));
        string saved = File.ReadAllText(TestEnvironment.ProfilesFile);

        if (!locked)
            File.WriteAllText(TestEnvironment.ProfilesFile, "{ broken");
        using (locked ? new FileStream(TestEnvironment.ProfilesFile, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            Assert.Equal("Farm_Own", await RunAsync(Manager.StartScriptWithLastOptions));
        Assert.Contains(_client.Log.GetLogs(LogType.Script), l => l.Contains("could not be checked"));

        // The saved profile and the account's choice are still there
        Assert.Equal(locked ? saved : "{ broken", File.ReadAllText(TestEnvironment.ProfilesFile));
        File.WriteAllText(TestEnvironment.ProfilesFile, saved);
        Assert.Equal(alice, await RunAsync(Manager.StartScriptWithAccountOptions));
        Assert.Equal("Alice's", TestClient.Who);
    }

    [Fact]
    public async Task Restart_keeps_a_queues_own_options_when_the_profiles_cannot_be_read()
    {
        Manager.SetLoadedScript(_farm);
        Manager.OverrideStorage = "Queue_x";
        Assert.Equal("Queue_x", await RunAsync(Manager.StartScript));
        Manager.OverrideStorage = null;
        File.WriteAllText(TestEnvironment.ProfilesFile, "{ broken");
        Assert.Equal("Queue_x", await RunAsync(Manager.StartScriptWithLastOptions));
    }

    [Fact]
    public async Task An_automatic_restart_of_a_running_script_drops_its_deleted_profile()
    {
        string slow = TestEnvironment.WriteScript("A/Slow.cs", UntilReleased);
        string alice = Remember("alice", slow, "Alice's");
        _client.LoggedInAs = "alice";
        Manager.SetLoadedScript(slow);
        Assert.Null(await Manager.StartScriptWithAccountOptions());
        Assert.Equal(alice, Manager.RunOverrideStorage);

        ScriptOptionProfiles.Delete(ScriptOptionProfiles.ScriptKey(slow), alice);
        await Manager.RestartScriptAsync();
        Assert.True(Manager.ScriptRunning);
        Assert.Null(Manager.RunOverrideStorage);
        AppDomain.CurrentDomain.SetData("test.release", true);
        Assert.Equal("Slow_Own", await _client.StorageOfRunAsync());
    }

    [Fact]
    public async Task Loading_another_script_drops_the_override()
    {
        Manager.SetLoadedScript(_farm);
        Manager.OverrideStorage = "Queue_x";
        Manager.SetLoadedScript(_farm);
        Assert.Equal("Queue_x", await RunAsync(Manager.StartScript));
        Manager.SetLoadedScript(_other);
        Assert.Equal("Other_Own", await RunAsync(Manager.StartScript));
    }

    [Fact]
    public async Task A_failed_start_leaves_no_run_state()
    {
        Manager.SetLoadedScript(_farm);
        Manager.OverrideStorage = "Queue_x";
        Assert.Equal("Queue_x", await RunAsync(Manager.StartScript));
        Assert.Equal("Queue_x", Manager.RunOverrideStorage);

        Manager.SetLoadedScript(_broken);
        Manager.OverrideStorage = "Queue_broken";
        Assert.NotNull(await Manager.StartScript());
        Assert.False(Manager.ScriptRunning);
        Assert.Null(Manager.RunOverrideStorage);

        Manager.SetLoadedScript(_farm);
        Assert.Equal("Farm_Own", await RunAsync(Manager.StartScriptWithLastOptions));
    }

    [Fact]
    public async Task A_failed_restart_keeps_the_options_for_the_next_try()
    {
        Manager.SetLoadedScript(_farm);
        Manager.OverrideStorage = "Queue_x";
        Assert.Equal("Queue_x", await RunAsync(Manager.StartScript));
        Manager.OverrideStorage = null;
        using (new FileStream(_farm, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.NotNull(await Manager.StartScriptWithLastOptions());
        Assert.Equal("Queue_x", await RunAsync(Manager.StartScriptWithLastOptions));
    }

    [Fact]
    public async Task Changes_after_a_start_began_do_not_reach_it()
    {
        Manager.SetLoadedScript(_farm);
        Manager.OverrideStorage = "Queue_x";
        Task<Exception?> start = Manager.StartScript();
        Manager.SetLoadedScript(_other);
        Manager.OverrideStorage = "Queue_y";
        Assert.Null(await start);
        Assert.Equal("Queue_x", await _client.StorageOfRunAsync());
        Assert.Equal("Farm_Own", AppDomain.CurrentDomain.GetData("test.script"));
        Assert.Equal("Queue_x", Manager.RunOverrideStorage);
    }

    [Fact]
    public async Task Of_concurrent_starts_one_runs_and_the_others_change_nothing()
    {
        Manager.SetLoadedScript(TestEnvironment.WriteScript("A/Slow.cs", UntilReleased));
        Manager.OverrideStorage = "Queue_first";
        Task<Exception?> first = Manager.StartScript();
        Manager.OverrideStorage = "Queue_second";
        Exception?[] others = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(Manager.StartScript)));
        Assert.Null(await first);
        Assert.All(others, ex => Assert.NotNull(ex));
        Assert.Equal("Queue_first", Manager.RunOverrideStorage);
        AppDomain.CurrentDomain.SetData("test.release", true);
        Assert.Equal("Queue_first", await _client.StorageOfRunAsync());
    }

    [Fact]
    public async Task RestartScript_reuses_the_options_of_the_run_it_restarts()
    {
        Manager.SetLoadedScript(TestEnvironment.WriteScript("A/Slow.cs", UntilReleased));
        Manager.OverrideStorage = "Queue_x";
        Assert.Null(await Manager.StartScript());
        Manager.OverrideStorage = null;
        await Manager.RestartScriptAsync();
        Assert.True(Manager.ScriptRunning);
        Assert.Equal("Queue_x", Manager.RunOverrideStorage);
        AppDomain.CurrentDomain.SetData("test.release", true);
        Assert.Equal("Queue_x", await _client.StorageOfRunAsync());
    }

    [Fact]
    public async Task Scheduler_queue_uses_each_items_options_and_leaves_no_override()
    {
        string alice = Remember("alice", _farm, "Alice's");
        _client.LoggedInAs = "alice";
        ScriptSchedulerViewModel scheduler = new(Manager, Stub.Of<IFileDialogService>(), Stub.Of<IDiscordWebhookService>(), Stub.Of<ISettingsService>(), Stub.Of<IWindowService>(), _client.Dialogs);
        ScriptItemViewModel[] items = [new(_farm), new(_farm) { OptionsProfile = "default" }, new(_farm) { OptionsProfile = alice }];
        foreach ((ScriptItemViewModel item, string expected) in items.Zip([$"Queue_Farm_{items[0].Id}", "Farm_Own", alice]))
        {
            AppDomain.CurrentDomain.SetData("test.storage", null);
            scheduler.ScriptQueue.Clear();
            scheduler.ScriptQueue.Add(item);
            scheduler.StartQueueDirect();
            for (int i = 0; i < 500 && AppDomain.CurrentDomain.GetData("test.storage") is null; i++)
                await Task.Delay(10);
            Assert.Equal(expected, await _client.StorageOfRunAsync());
            Assert.Null(Manager.OverrideStorage);
            Assert.False(Manager.SilentConfig);
            await scheduler.StopQueueCommand.ExecuteAsync(null);
        }
    }

    /// <summary>Runs a queue, handling what is posted to the UI thread, until one of its scripts is running.</summary>
    private async Task<string[]> RunQueueUntilAScriptRunsAsync(Func<Task> afterStart, params string[] scripts)
    {
        _client.LoggedInAs = "alice";
        AppDomain.CurrentDomain.SetData("test.script", null);
        ScriptSchedulerViewModel scheduler = new(Manager, Stub.Of<IFileDialogService>(), Stub.Of<IDiscordWebhookService>(), Stub.Of<ISettingsService>(), Stub.Of<IWindowService>(), _client.Dialogs);
        try
        {
            foreach (string script in scripts)
                scheduler.ScriptQueue.Add(new(script));
            scheduler.StartQueueDirect();
            await afterStart();
            for (int i = 0; i < 1000 && AppDomain.CurrentDomain.GetData("test.script") is null; i++)
            {
                await UiThread.Run(() => Dispatcher.UIThread.RunJobs());
                await Task.Delay(10);
            }
            return [.. scheduler.ScriptQueue.Select(item => item.Status)];
        }
        finally
        {
            await scheduler.StopQueueCommand.ExecuteAsync(null);
            StrongReferenceMessenger.Default.UnregisterAll(scheduler);
            await UiThread.Run(() => Dispatcher.UIThread.RunJobs());
        }
    }

    // The stopped start both sent the stopped message and returned an error, and each moved the queue on.
    [Fact]
    public async Task A_stop_while_a_queued_script_compiles_does_not_skip_the_next_one()
    {
        string first = TestEnvironment.WriteScript("Q/First.cs", UntilReleased);
        string second = TestEnvironment.WriteScript("Q/Second.cs", UntilReleased);
        string third = TestEnvironment.WriteScript("Q/Third.cs", UntilReleased);

        string[] statuses = await RunQueueUntilAScriptRunsAsync(async () =>
        {
            Assert.True(Manager.ScriptRunning);
            Assert.Null(AppDomain.CurrentDomain.GetData("test.script")); // not started yet
            await Manager.StopScript();
        }, first, second, third);

        Assert.Equal("Second_Own", AppDomain.CurrentDomain.GetData("test.script"));
        Assert.Equal(["Completed", "Running", "Queued"], statuses);
    }

    [Fact]
    public async Task A_queued_script_that_does_not_compile_is_marked_failed_and_the_next_one_runs()
    {
        string next = TestEnvironment.WriteScript("Q/Next.cs", UntilReleased);
        string last = TestEnvironment.WriteScript("Q/Last.cs", UntilReleased);

        string[] statuses = await RunQueueUntilAScriptRunsAsync(() => Task.CompletedTask, _broken, next, last);

        Assert.Equal("Next_Own", AppDomain.CurrentDomain.GetData("test.script"));
        Assert.Equal(["Failed", "Running", "Queued"], statuses);
    }

    [Fact]
    public async Task An_automatic_restart_never_waits_on_the_options_window()
    {
        // Without DontPreconfigure a normal start shows the script's options first.
        string asks = TestEnvironment.WriteScript("A/Asks.cs");
        File.WriteAllText(asks, File.ReadAllText(asks).Replace("public bool DontPreconfigure = true;", string.Empty));
        int shown = 0;
        _client.OnConfigure = _ => shown++;
        Manager.SetLoadedScript(asks);
        Assert.Equal("Asks_Own", await RunAsync(Manager.StartScript));
        Assert.Equal(1, shown);

        Assert.Equal("Asks_Own", await RunAsync(Manager.StartScriptWithLastOptions));
        Assert.Equal(1, shown);
    }

    private Task<ScriptLoaderViewModel> NewLoader() => UiThread.Run(() => new ScriptLoaderViewModel(
        Stub.Of<IProcessService>(), Stub.Of<IFileDialogService>(), Manager, Stub.Of<IWindowService>(), _client.Dialogs,
        [new LogTabViewModel("Script", _client.Log, Stub.Of<IDispatcherService>(), LogType.Script)]));

    [Fact]
    public async Task Loader_start_never_gives_one_accounts_choice_to_another()
    {
        string alice = Remember("alice", _farm, "Alice's"), bob = Remember("bob", _farm, "Bob's");
        ScriptLoaderViewModel loader = await NewLoader();
        _client.LoggedInAs = "alice";
        await UiThread.Run(() =>
        {
            loader.LoadScript(_farm);
            Assert.Equal(alice, loader.SelectedScriptProfile!.Storage);
            loader.SelectedScriptProfile = loader.ScriptProfiles[0];
        });
        await UiThread.RunAsync(() => loader.StartScriptAsync(_farm));
        Assert.Equal("Farm_Own", await _client.StorageOfRunAsync());

        _client.LoggedInAs = "bob";
        await UiThread.RunAsync(() => loader.StartScriptAsync(_farm));
        Assert.Equal(bob, await _client.StorageOfRunAsync());
        Assert.Equal(bob, ScriptOptionProfiles.GetSelection("bob", ScriptOptionProfiles.ScriptKey(_farm)));
        Assert.Null(ScriptOptionProfiles.GetSelection("alice", ScriptOptionProfiles.ScriptKey(_farm)));
    }

    [Fact]
    public async Task Loader_choice_made_before_login_is_not_given_to_the_account_that_logs_in()
    {
        string bob = Remember("bob", _farm, "Bob's");
        string picked = ScriptOptionProfiles.Create(ScriptOptionProfiles.ScriptKey(_farm), "Picked")!.Storage;
        File.WriteAllText(ScriptOptionProfiles.OptionsFile(picked), "Options:who=Picked\n");
        ScriptLoaderViewModel loader = await NewLoader();
        _client.LoggedInAs = null;
        await UiThread.Run(() =>
        {
            loader.LoadScript(_farm);
            loader.SelectedScriptProfile = loader.ScriptProfiles.Single(p => p.Storage == picked);
        });

        _client.LoggedInAs = "bob";
        await UiThread.RunAsync(() => loader.StartScriptAsync(_farm));
        Assert.Equal(bob, await _client.StorageOfRunAsync());
        Assert.Equal(bob, ScriptOptionProfiles.GetSelection("bob", ScriptOptionProfiles.ScriptKey(_farm)));
    }

    [Fact]
    public async Task Loader_choice_made_while_disconnected_belongs_to_the_cached_account()
    {
        string alice = Remember("alice", _farm, "Alice's");
        string picked = ScriptOptionProfiles.Create(ScriptOptionProfiles.ScriptKey(_farm), "Picked")!.Storage;
        File.WriteAllText(ScriptOptionProfiles.OptionsFile(picked), "Options:who=Picked\n");
        ScriptLoaderViewModel loader = await NewLoader();
        _client.LaunchedAs = "alice";
        _client.LoggedInAs = null;
        await UiThread.Run(() =>
        {
            loader.LoadScript(_farm);
            // Disconnected, the list already shows the cached account's remembered profile
            Assert.Equal(alice, loader.SelectedScriptProfile!.Storage);
            loader.SelectedScriptProfile = loader.ScriptProfiles.Single(p => p.Storage == picked);
        });
        Assert.Equal(picked, ScriptOptionProfiles.GetSelection("alice", ScriptOptionProfiles.ScriptKey(_farm)));

        // A start while still disconnected runs for the cached account too
        await UiThread.RunAsync(() => loader.StartScriptAsync(_farm));
        Assert.Equal(picked, await _client.StorageOfRunAsync());

        // The same account reconnects: the choice is kept
        _client.LoggedInAs = "alice";
        await UiThread.RunAsync(() => loader.StartScriptAsync(_farm));
        Assert.Equal(picked, await _client.StorageOfRunAsync());
        Assert.Equal(picked, ScriptOptionProfiles.GetSelection("alice", ScriptOptionProfiles.ScriptKey(_farm)));
    }

    [Fact]
    public async Task Loader_choice_made_while_disconnected_is_not_given_to_another_account()
    {
        string bob = Remember("bob", _farm, "Bob's");
        string picked = ScriptOptionProfiles.Create(ScriptOptionProfiles.ScriptKey(_farm), "Picked")!.Storage;
        File.WriteAllText(ScriptOptionProfiles.OptionsFile(picked), "Options:who=Picked\n");
        ScriptLoaderViewModel loader = await NewLoader();
        _client.LaunchedAs = "alice";
        _client.LoggedInAs = null;
        await UiThread.Run(() =>
        {
            loader.LoadScript(_farm);
            loader.SelectedScriptProfile = loader.ScriptProfiles.Single(p => p.Storage == picked);
        });

        // Another account logs in by hand on this client: it starts with its own remembered profile
        _client.LoggedInAs = "bob";
        await UiThread.RunAsync(() => loader.StartScriptAsync(_farm));
        Assert.Equal(bob, await _client.StorageOfRunAsync());
        Assert.Equal(bob, ScriptOptionProfiles.GetSelection("bob", ScriptOptionProfiles.ScriptKey(_farm)));
        Assert.Equal(picked, ScriptOptionProfiles.GetSelection("alice", ScriptOptionProfiles.ScriptKey(_farm)));

        // and the cached account, back later, still has its own choice rather than bob's
        _client.LoggedInAs = "alice";
        await UiThread.RunAsync(() => loader.StartScriptAsync(_farm));
        Assert.Equal(picked, await _client.StorageOfRunAsync());
    }

    [Fact]
    public async Task Loader_uses_the_launchers_profile_for_its_script_only()
    {
        string alice = Remember("alice", _farm, "Alice's"), other = Remember("alice", _other, "Other");
        ScriptOptionProfiles.SetSelection("alice", ScriptOptionProfiles.ScriptKey(_farm), null);
        ScriptLoaderViewModel loader = await NewLoader();
        _client.LoggedInAs = "alice";
        await UiThread.Run(() => loader.UseProfileForNextStart(_farm, alice));
        await UiThread.RunAsync(() => loader.StartScriptAsync(_farm));
        Assert.Equal(alice, await _client.StorageOfRunAsync());

        await UiThread.Run(() => loader.UseProfileForNextStart(_farm, alice));
        await UiThread.RunAsync(() => loader.StartScriptAsync(_other));
        Assert.Equal(other, await _client.StorageOfRunAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Loader_keeps_the_remembered_choice_when_the_profiles_cannot_be_read(bool pickedByHand)
    {
        string alice = Remember("alice", _farm, "Alice's");
        ScriptLoaderViewModel loader = await NewLoader();
        _client.LoggedInAs = "alice";
        await UiThread.Run(() =>
        {
            loader.LoadScript(_farm);
            if (pickedByHand)
            {
                loader.SelectedScriptProfile = loader.ScriptProfiles[0];
                loader.SelectedScriptProfile = loader.ScriptProfiles.Single(p => p.Storage == alice);
            }
            else
            {
                // What the startup handler passes on for a launch profile it could not check
                loader.UseProfileForNextStart(_farm, null, remember: false);
            }
        });
        string saved = File.ReadAllText(TestEnvironment.ProfilesFile);
        File.WriteAllText(TestEnvironment.ProfilesFile, "{ broken");
        await UiThread.RunAsync(() => loader.StartScriptAsync(_farm));
        Assert.Equal("Farm_Own", await _client.StorageOfRunAsync());
        Assert.Equal("{ broken", File.ReadAllText(TestEnvironment.ProfilesFile));

        File.WriteAllText(TestEnvironment.ProfilesFile, saved);
        await UiThread.RunAsync(() => loader.StartScriptAsync(_farm));
        Assert.Equal(alice, await _client.StorageOfRunAsync());
        Assert.Equal(alice, ScriptOptionProfiles.GetSelection("alice", ScriptOptionProfiles.ScriptKey(_farm)));
    }

    [Fact]
    public async Task Loader_falls_back_to_Default_when_the_picked_profile_was_deleted_elsewhere()
    {
        string alice = Remember("alice", _farm, "Alice's");
        ScriptLoaderViewModel loader = await NewLoader();
        _client.LoggedInAs = "alice";
        await UiThread.Run(() =>
        {
            loader.LoadScript(_farm);
            loader.SelectedScriptProfile = loader.ScriptProfiles[0];
            loader.SelectedScriptProfile = loader.ScriptProfiles.Single(p => p.Storage == alice);
        });
        ScriptOptionProfiles.Delete(ScriptOptionProfiles.ScriptKey(_farm), alice);
        await UiThread.RunAsync(() => loader.StartScriptAsync(_farm));
        Assert.Equal("Farm_Own", await _client.StorageOfRunAsync());
        Assert.Equal("Default", loader.SelectedScriptProfile!.Name);
    }
}
