using Skua.Core.Models.Items;
using System.Text;
using System.Xml.Linq;
using Skua.Core.Interfaces;
using Skua.Core.Models;
using Skua.Core.Models.Quests;
using Skua.Core.Scripts;
using Skua.Core.Services;
using Skua.Core.Utils;

namespace Skua.Tests;

// 2026-12-18 performance pass: script handlers are registered on the script thread while the timer thread runs them,
// and memory is released only when the machine is filling up.
public class PerformanceStabilityTests
{
    [Fact]
    public async Task Handlers_RegisteredWhileTheTimerEnumerates_NeverBreakTheLoop()
    {
        ScriptHandlers handlers = new();
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(2));
        int errors = 0;

        Task writer = Task.Run(() =>
        {
            int i = 0;
            while (!cts.IsCancellationRequested)
            {
                IHandler h = handlers.RegisterHandler(1, _ => true, $"h{i++}");
                if (i % 3 == 0)
                    handlers.Remove(h);
                if (i % 500 == 0)
                    handlers.Clear();
            }
        });
        Task reader = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    List<IHandler> copy = [.. handlers.CurrentHandlers];
                    handlers.Remove(copy.Take(2).ToList());
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref errors);
                }
            }
        });

        await Task.WhenAll(writer, reader);
        Assert.Equal(0, errors);
    }

    [Fact]
    public void Handlers_CurrentHandlers_IsASnapshot()
    {
        ScriptHandlers handlers = new();
        handlers.RegisterHandler(1, _ => true, "a");
        IEnumerable<IHandler> snapshot = handlers.CurrentHandlers;
        handlers.RegisterHandler(1, _ => true, "b");
        Assert.Single(snapshot);
        Assert.Equal(2, handlers.CurrentHandlers.Count());
    }

    [Fact]
    public void SystemMemoryLoad_IsAPercentOnWindows()
    {
        int load = MemoryUtils.SystemMemoryLoad();
        if (OperatingSystem.IsWindows())
            Assert.InRange(load, 1, 100);
        else
            Assert.Equal(-1, load);
    }

    [Fact]
    public async Task Every_reader_gets_its_own_quests_parsed_once_until_the_file_changes()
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

        // Re-review of #84: what one reader changes, no other reader (or the next load) sees.
        Assert.NotSame(loaded[0], quests.CachedDictionary[1]);
        Assert.Same(loaded[0].Requirements.Single().Name, quests.CachedDictionary[1].Requirements.Single().Name); // strings stay shared
        loaded[0].Name = "Changed by the loader";
        loaded[0].Requirements.Single().Name = "Changed item";
        loaded[0].Rewards.Add(new ItemBase { ID = 9, Name = "Added" });
        Assert.Equal("First", quests.CachedDictionary[1].Name);
        Assert.Equal("Sword", quests.CachedDictionary[1].Requirements.Single().Name);
        Assert.Empty(quests.CachedDictionary[1].Rewards);
        loader.ClearCache();
        QuestData reloaded = (await loader.GetFromFileAsync("QuestData.json"))[0];
        Assert.Equal("First", reloaded.Name);
        Assert.Equal("Sword", reloaded.Requirements.Single().Name);
        Assert.Empty(reloaded.Rewards);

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
