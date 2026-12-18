using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Skua.App.Avalonia.AppStartup;
using Skua.App.Avalonia.Services;
using Skua.Core.AppStartup;
using Skua.Core.Interfaces;
using Skua.Core.Interfaces.Services;
using Skua.Core.Models;
using Skua.Core.Options;
using Skua.Core.Scripts;
using Skua.Core.Services;

// The settings file, the profiles file and Ioc.Default are shared by every test.
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace Skua.Tests;

internal static class TestEnvironment
{
    /// <summary>Everything the tests write or delete is inside this folder.</summary>
    public static string Root { get; } = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "VibeSkuaTests"));

    /// <summary>
    /// Set only by <see cref="ChildProcess"/>: the data folder of the test process that started this one. Separate
    /// from <see cref="ClientFileSources.DataDirVariable"/>, which the user may have set to a real data folder.
    /// </summary>
    public const string ParentDataDirVariable = "VIBESKUA_TESTS_PARENT_DATA_DIR";

    // Runs before anything reads ClientFileSources, so no test ever sees the user's own data folder. An existing
    // VIBESKUA_DATA_DIR is always replaced.
    [ModuleInitializer]
    internal static void UseOwnDataFolder()
    {
        string dataDir = Environment.GetEnvironmentVariable(ParentDataDirVariable) is { Length: > 0 } parent
            ? Path.GetFullPath(parent)
            : Path.Combine(Root, Guid.NewGuid().ToString("N"));
        RequireInsideRoot(dataDir);
        Environment.SetEnvironmentVariable(ClientFileSources.DataDirVariable, dataDir);

        if (!string.Equals(ClientFileSources.SkuaDIR, dataDir, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The tests must run on {dataDir}, not on {ClientFileSources.SkuaDIR}.");
        Directory.CreateDirectory(ClientFileSources.SkuaScriptsDIR);
        Directory.CreateDirectory(ClientFileSources.SkuaOptionsDIR);
    }

    public static string ProfilesFile => Path.Combine(ClientFileSources.SkuaOptionsDIR, "script_option_profiles.json");

    public static void RequireInsideRoot(string path)
    {
        if (!Path.GetFullPath(path).StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{path} is outside the tests' own folder {Root}.");
    }

    /// <summary>Deletes the matching files directly in a folder of the tests; throws for any other folder.</summary>
    public static void DeleteFiles(string folder, string pattern = "*")
    {
        RequireInsideRoot(folder);
        foreach (string file in Directory.GetFiles(folder, pattern))
            File.Delete(file);
    }

    public static void ResetProfiles() => DeleteFiles(ClientFileSources.SkuaOptionsDIR);

    /// <summary>A script with one option ("who") that reports the storage and value it runs with.</summary>
    public static string WriteScript(string relativePath, string? body = null)
    {
        string path = Path.Combine(ClientFileSources.SkuaScriptsDIR, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string own = Path.GetFileNameWithoutExtension(relativePath) + "_Own";
        File.WriteAllText(path, $$"""
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using Skua.Core.Interfaces;
            using Skua.Core.Options;

            public class Script
            {
                public string OptionsStorage = "{{own}}";
                public bool DontPreconfigure = true;
                public List<IOption> Options = new() { new Option<string>("who", "Who", "", "script default") };

                public void ScriptMain(IScriptInterface bot)
                {
                    AppDomain.CurrentDomain.SetData("test.script", OptionsStorage);
                    AppDomain.CurrentDomain.SetData("test.storage", bot.Config.Storage);
                    AppDomain.CurrentDomain.SetData("test.who", bot.Config.Get<string>("who"));
                    {{body}}
                }
            }
            """);
        return path;
    }
}

/// <summary>An interface stand-in: members return what <see cref="Set"/> gave them, else an empty value or another stub.</summary>
public class Stub : DispatchProxy
{
    private readonly ConcurrentDictionary<string, Func<object?[]?, object?>> _members = new();
    private readonly ConcurrentDictionary<Type, object> _children = new();

    public static T Of<T>(Action<Stub>? setup = null) where T : class
    {
        T proxy = Create<T, Stub>();
        setup?.Invoke((Stub)(object)proxy);
        return proxy;
    }

    public Stub Set(string member, Func<object?[]?, object?> value)
    {
        _members[member] = value;
        return this;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        string name = method!.Name.StartsWith("get_") ? method.Name[4..] : method.Name;
        return _members.TryGetValue(name, out var value) ? value(args) : Empty(method.ReturnType);
    }

    private object? Empty(Type type)
    {
        if (type == typeof(ValueTask))
            return default(ValueTask);
        if (type == typeof(Task))
            return Task.CompletedTask;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(type.GetGenericArguments()).Invoke(null, [Empty(type.GetGenericArguments()[0])]);
        if (type.IsInterface && type.Namespace?.StartsWith("Skua") == true)
            return _children.GetOrAdd(type, t => typeof(Stub).GetMethod(nameof(Of))!.MakeGenericMethod(t).Invoke(null, [null])!);
        return type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
    }
}

/// <summary>A client without the game: the real script manager, compiler, profiles and resolver around stubbed game services.</summary>
public sealed class TestClient
{
    private static readonly Lazy<TestClient> _instance = new(() => new TestClient());
    public static TestClient Instance => _instance.Value;

    public IScriptManager Manager { get; }
    public ILogService Log { get; }
    public IDialogService Dialogs { get; }
    public ConcurrentQueue<string> Messages { get; } = new();

    /// <summary>Called instead of showing the options window.</summary>
    public Action<IScriptOptionContainer>? OnConfigure { get; set; }

    public string? LoggedInAs { get; set; }
    public string? LaunchedAs { get; set; }

    private TestClient()
    {
        // First, so the dispatcher belongs to that thread and not to whichever test touches a view model first.
        UiThread.Run(() => { }).Wait();

        Dialogs = Stub.Of<IDialogService>(s => s
            .Set("ShowMessageBox", args => { Messages.Enqueue((string)args![0]!); return null; })
            .Set("ShowDialog", args => { if (args![0] is IScriptOptionContainer c) OnConfigure?.Invoke(c); return null; }));

        ServiceCollection services = new();
        services.AddCommonServices();
        services.AddCompiler();
        services.AddSingleton(Dialogs);
        services.AddSingleton<ILogService, LogService>();
        services.AddSingleton(Stub.Of<ISettingsService>());
        services.AddSingleton(Stub.Of<IScriptPlayer>(s => s
            .Set("LoggedIn", _ => LoggedInAs is not null)
            .Set("Username", _ => LoggedInAs ?? string.Empty)));
        services.AddSingleton(Stub.Of<IScriptServers>(s => s.Set("CachedUsername", _ => LaunchedAs)));
        // Really asynchronous, as in the client, so a start is suspended here before it reads the script.
        IScriptAuto auto = Stub.Of<IScriptAuto>(s => s.Set("StopAsync", _ => new ValueTask(Task.Delay(50))));
        services.AddSingleton(Stub.Of<IScriptInterface>(s => s
            .Set("Auto", _ => auto)
            .Set("Manager", _ => Manager)
            .Set("Config", _ => Manager!.RunningConfig)));
        services.AddSingleton(Stub.Of<IScriptHandlers>());
        services.AddSingleton(Stub.Of<IScriptSkill>());
        services.AddSingleton(Stub.Of<IScriptDrop>());
        services.AddSingleton(Stub.Of<IScriptWait>(s => s.Set("ForTrueAsync", args => new ValueTask<bool>(WaitFor((Func<bool>)args![0]!)))));
        services.AddSingleton(Stub.Of<IAuraMonitorService>());
        services.AddTransient<IScriptOptionContainer, ScriptOptionContainer>();
        services.AddSingleton<IScriptManager, ScriptManager>();
        services.AddSingleton<IScriptOptionProfileResolver, ScriptOptionProfileResolver>();
        Ioc.Default.ConfigureServices(services.BuildServiceProvider());

        Log = Ioc.Default.GetRequiredService<ILogService>();
        Manager = Ioc.Default.GetRequiredService<IScriptManager>();
    }

    private static async Task<bool> WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
            await Task.Delay(10);
        return condition();
    }

    public async Task ResetAsync()
    {
        if (Manager.ScriptRunning)
            await Manager.StopScript();
        TestEnvironment.ResetProfiles();
        Messages.Clear();
        OnConfigure = null;
        LoggedInAs = LaunchedAs = null;
        Manager.SetLoadedScript(string.Empty);
        Manager.OverrideStorage = null;
        Manager.SilentConfig = false;
        Log.ClearLog(LogType.Script);
        AppDomain.CurrentDomain.SetData("test.storage", null);
        AppDomain.CurrentDomain.SetData("test.who", null);
        AppDomain.CurrentDomain.SetData("test.release", null);
    }

    /// <summary>Waits for the run to end and returns the options storage the script itself saw.</summary>
    public async Task<string?> StorageOfRunAsync()
    {
        Assert.True(await WaitFor(() => !Manager.ScriptRunning), "The script did not end.");
        return (string?)AppDomain.CurrentDomain.GetData("test.storage");
    }

    public static string? Who => (string?)AppDomain.CurrentDomain.GetData("test.who");
}

/// <summary>One thread that owns Avalonia's dispatcher, for the view models.</summary>
public static class UiThread
{
    private static readonly BlockingCollection<Action> _work = new();

    static UiThread()
    {
        Thread thread = new(() =>
        {
            _ = Dispatcher.UIThread.CheckAccess();
            foreach (Action action in _work.GetConsumingEnumerable())
                action();
        }) { IsBackground = true, Name = "Test UI" };
        thread.Start();
    }

    public static Task<T> Run<T>(Func<T> func)
    {
        TaskCompletionSource<T> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Add(() =>
        {
            try { done.SetResult(func()); }
            catch (Exception ex) { done.SetException(ex); }
        });
        return done.Task;
    }

    public static Task Run(Action action) => Run(() => { action(); return true; });

    public static async Task RunAsync(Func<Task> func) => await await Run<Task>(func);
}
