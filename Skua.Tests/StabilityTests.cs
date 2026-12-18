using System.Text;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.Messaging;
using Skua.Core;
using Skua.Core.Interfaces;
using Skua.Core.Messaging;
using Skua.Core.Models;
using Skua.Core.Models.Quests;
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

    // Many clients on one PC load slowly: a login cut at 15 seconds was thrown away again and again.
    [Theory]
    [InlineData(14, false, 30000, true)]
    [InlineData(16, false, 30000, false)]
    [InlineData(16, true, 30000, true)]
    [InlineData(44, true, 0, true)]
    [InlineData(46, true, 30000, false)]
    [InlineData(60, true, 90000, true)]
    [InlineData(60, false, 90000, false)]
    public void A_connected_login_gets_time_to_load(int seconds, bool connected, int loginTimeout, bool expected)
        => Assert.Equal(expected, ScriptServers.IsLoginWaitAllowed(TimeSpan.FromSeconds(seconds), connected, loginTimeout));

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
        Assert.False(SkuaCompilerErrors("A/BadHere.cs", _worker, out string helper));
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

    [Fact]
    public async Task Every_reader_shares_one_copy_of_the_quests_until_the_file_changes()
    {
        string file = ClientFileSources.SkuaQuestsFile;
        File.WriteAllText(file, """[{"ID":1,"Name":"First","Requirements":[{"ItemID":5,"sName":" Sword "}]},{"ID":2,"Name":"Second","Field":null}]""");
        QuestDataLoaderService loader = new(Stub.Of<IScriptQuest>(), Stub.Of<IScriptPlayer>(), Stub.Of<IFlashUtil>(), Stub.Of<IScriptWait>());
        ScriptQuest quests = new(Lazily<IFlashUtil>(), Lazily<IScriptWait>(), Lazily<IScriptOption>(), Lazily<IScriptPlayer>(), Lazily<IScriptSend>(), Lazily<IScriptInventory>(), Lazily<IScriptTempInv>(),
            Lazily<IScriptInventoryHelper>(), Lazily<IScriptLite>(), Lazily<IScriptMap>(), Lazily<IScriptDrop>());

        List<QuestData> loaded = await loader.GetFromFileAsync("QuestData.json");
        quests.LoadCachedQuests();
        Assert.Equal(["First", "Second"], loaded.Select(q => q.Name));
        Assert.Equal("Sword", loaded[0].Requirements.Single().Name);
        Assert.Null(loaded[1].Field);
        Assert.Same(loaded[0], quests.CachedDictionary[1]);

        File.WriteAllText(file, """[{"ID":1,"Name":"Changed quest"}]""", Encoding.UTF8);
        loader.ClearCache();
        Assert.Equal("Changed quest", Assert.Single(await loader.GetFromFileAsync("QuestData.json")).Name);
    }

    private static Lazy<T> Lazily<T>() where T : class => new(() => Stub.Of<T>());

    /// <summary>A game that gives every call the same answer and has nothing loaded.</summary>
    private sealed class FixedFlash(string? json) : IFlashUtil
    {
        public event FlashCallHandler? FlashCall { add { } remove { } }
        public void InitializeFlash() { }
        public string? Call(string function, params object[] args) => json;
        public T? Call<T>(string function, params object[] args) => (T?)Call(function, typeof(T), args);
        public object? Call(string function, Type type, params object[] args) => type == typeof(bool) ? function == "isNull" : json;
        public object FromFlashXml(XElement el) => el;
        public IFlashObject<T> CreateFlashObject<T>(string path) => throw new NotSupportedException();
        public void Dispose() { }
    }

    [Fact]
    public void A_dropped_connection_is_not_reported_as_logged_in()
    {
        string folder = Path.Combine(Path.GetTempPath(), "VibeSkuaTabs");
        string account = Path.Combine(folder, $"{Environment.ProcessId}.txt");
        Directory.CreateDirectory(folder);
        File.WriteAllText(account, "someone");
        try
        {
            ScriptPlayer player = new(new(() => new FixedFlash("null")), Lazily<IScriptOption>(), Lazily<IScriptWait>(), Lazily<IScriptInventory>());
            Assert.False(player.LoggedIn);
        }
        finally
        {
            File.Delete(account);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("7")]
    [InlineData("not json")]
    public void Game_values_read_the_same_with_and_without_an_answer(string? json)
    {
        IFlashUtil flash = new FixedFlash(json);
        bool number = json == "7";
        Assert.Equal(number ? 7 : 3, flash.GetGameObject("a", 3));
        Assert.Equal(number ? "7" : "def", flash.GetGameObject("a", "def"));
        Assert.Equal(number ? 7 : 3, flash.GetGameObjectStatic("a", 3));
        Assert.Equal(number ? "7" : json is "" or "null" ? null : "def", flash.GetGameObjectStatic("a", "def"));
        Assert.Equal(number ? 7 : 3, flash.GetArrayObject("a", 0, 3));
        Assert.Equal(number ? "7" : json is "" or "null" ? null : "def", flash.GetArrayObject("a", 0, "def"));
        Assert.Equal(number ? 7 : 0, flash.CallGameFunction<int>("a"));
        Assert.Equal(number ? "7" : null, flash.CallGameFunction<string>("a"));
    }
}
