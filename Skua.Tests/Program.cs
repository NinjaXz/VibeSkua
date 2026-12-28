using System.Diagnostics;
using Skua.Core;
using Skua.Core.Models;
using Skua.Core.Services;
using Skua.Shared.Avalonia.Services;

namespace Skua.Tests;

/// <summary>The other VibeSkua processes of the concurrency tests (see <see cref="ChildProcess"/>).</summary>
public static class Program
{
    public static int Main(string[] args)
    {
        switch (args.FirstOrDefault())
        {
            case CopyDataReceiver.Argument:
                return CopyDataReceiver.Run(int.Parse(args[1]));
            case "set-setting":
            {
                // set-setting <role> <key> <count>: saves 1..count to one setting
                UnifiedSettingsService settings = new();
                settings.Initialize(Enum.Parse<AppRole>(args[1]));
                WaitForStart();
                for (int i = 1; i <= int.Parse(args[3]); i++)
                    settings.Set(args[2], i.ToString());
                return 0;
            }
            case "add-accounts":
            {
                // add-accounts <prefix> <count>: adds accounts to the one shared dictionary
                UnifiedSettingsService settings = new();
                settings.Initialize(AppRole.Manager);
                WaitForStart();
                for (int i = 0; i < int.Parse(args[2]); i++)
                {
                    string name = $"{args[1]}{i}";
                    if (!settings.TryUpdate("ManagedAccounts", new Dictionary<string, AccountData>(), accounts => new(accounts) { [name] = new AccountData { DisplayName = name } }, out _))
                        return 2;
                }
                return 0;
            }
            case "abandon-mutex":
            {
                Mutex mutex = new(false, ClientFileSources.GlobalName("VibeSkua.Settings.IO"));
                mutex.WaitOne();
                Process.GetCurrentProcess().Kill();
                return 0;
            }
            case "create-profiles":
            {
                // create-profiles <script key> <account> <count>
                WaitForStart();
                for (int i = 0; i < int.Parse(args[3]); i++)
                {
                    if (ScriptOptionProfiles.Create(args[1], $"{args[2]} {i}") is not { } created)
                        return 2;
                    ScriptOptionProfiles.SetSelection(args[2], args[1], created.Storage);
                }
                return 0;
            }
            case "get-setting":
            {
                UnifiedSettingsService settings = new();
                settings.Initialize(AppRole.Manager);
                Console.Write(settings.Get<string>(args[1]));
                return 0;
            }
            case CompilerWorker.Argument:
            {
                // Takes one request, keeps it for the test and ends without an answer
                if (Environment.GetEnvironmentVariable("VIBESKUA_TEST_HELPER_REQUEST") is { Length: > 0 } requestFile)
                {
                    File.WriteAllText(requestFile, Console.In.ReadLine());
                    return 1;
                }
                CompilerWorker.RunServer(Console.OpenStandardInput(), Console.OpenStandardOutput());
                return 0;
            }
            case PluginHost.Argument:
                return PluginHost.Run();
            case "data-dir":
            {
                Console.Write(ClientFileSources.SkuaDIR);
                return 0;
            }
        }
        return 1;
    }

    // All children start together, so their writes really overlap.
    private static void WaitForStart()
    {
        string file = Path.Combine(ClientFileSources.SkuaDIR, "start");
        while (!File.Exists(file))
            Thread.Sleep(5);
    }
}

internal static class ChildProcess
{
    /// <summary>Starts a process that shares this one's data folder.</summary>
    public static Process Start(params string[] args) =>
        Start(args, (TestEnvironment.ParentDataDirVariable, ClientFileSources.SkuaDIR));

    public static Process Start(string[] args, params (string Name, string? Value)[] environment)
    {
        ProcessStartInfo info = new(Path.Combine(AppContext.BaseDirectory, "Skua.Tests.exe")) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (string arg in args)
            info.ArgumentList.Add(arg);
        foreach ((string name, string? value) in environment)
            info.Environment[name] = value;
        return Process.Start(info)!;
    }

    public static async Task RunTogetherAsync(IEnumerable<string[]> children)
    {
        string start = Path.Combine(ClientFileSources.SkuaDIR, "start");
        File.Delete(start);
        List<Process> processes = children.Select(child => Start(child)).ToList();
        await Task.Delay(1500);
        File.WriteAllText(start, string.Empty);
        foreach (Process process in processes)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
        }
    }
}
