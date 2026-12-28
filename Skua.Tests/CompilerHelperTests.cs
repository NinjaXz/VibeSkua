using CommunityToolkit.Mvvm.DependencyInjection;
using Skua.Core;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Skua.Tests;

/// <summary>Concurrent compilations and a helper that goes away in the middle of one.</summary>
public class CompilerHelperTests : IAsyncLifetime
{
    private static readonly string _worker = Path.Combine(AppContext.BaseDirectory, "Skua.Tests.exe");
    private readonly TestClient _client = TestClient.Instance;

    public Task InitializeAsync() => _client.ResetAsync();

    public Task DisposeAsync()
    {
        CompilerWorker.ExecutablePath = null;
        return _client.ResetAsync();
    }

    [Fact]
    public async Task Concurrent_compilations_through_the_helper_each_get_their_own_result()
    {
        CompilerWorker.ExecutablePath = _worker;
        int helperResults = CompilerWorker.HelperResults;
        const int count = 8;

        // Even numbers compile, odd numbers have an error: every caller has to get its own answer back.
        (Type? Type, string Error)[] results = await Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(() =>
        {
            Compiler compiler = Ioc.Default.GetRequiredService<Compiler>();
            string body = i % 2 == 0 ? $"public int Value() => {i};" : $"public int Value() => \"{i}\";";
            Type? type = compiler.CompileClassToType($"public class Concurrent{i} {{ {body} }} // {Guid.NewGuid()}",
                Random.Shared.Next(), scriptName: $"Concurrent{i}");
            return (type, compiler.ErrorMessage ?? string.Empty);
        })));

        for (int i = 0; i < count; i++)
        {
            if (i % 2 == 0)
            {
                Assert.NotNull(results[i].Type);
                Assert.Equal($"Concurrent{i}", results[i].Type!.Name);
                Assert.Equal(i, (int)results[i].Type!.GetMethod("Value")!.Invoke(Activator.CreateInstance(results[i].Type!), null)!);
            }
            else
            {
                Assert.Null(results[i].Type);
                Assert.Contains("CS0029", results[i].Error);
            }
        }
        Assert.Equal(count, CompilerWorker.HelperResults - helperResults);
    }

    [Fact]
    public async Task A_helper_that_ends_during_a_compilation_leaves_it_to_the_client_and_is_replaced()
    {
        // A helper an earlier test left running would be stopped before this compile's request reaches it, and a new one
        // would then answer: only the helper this compile starts may be running.
        foreach (Process idle in Helpers())
        {
            idle.Kill();
            idle.WaitForExit(5000);
        }
        await Task.Delay(300); // the client notices the end

        CompilerWorker.ExecutablePath = _worker;
        int helperResults = CompilerWorker.HelperResults;

        StringBuilder methods = new();
        // Large, so the helper cannot answer before it is stopped.
        for (int m = 0; m < 20000; m++)
            methods.Append($"public int M{m}(int x) => x * {m} + {m};\n");
        Stopwatch watch = Stopwatch.StartNew();
        Task<Type?> compile = Task.Run(() => Ioc.Default.GetRequiredService<Compiler>()
            .CompileClassToType($"public class Ended {{ {methods} }} // {Guid.NewGuid()}", Random.Shared.Next(), scriptName: "Ended"));

        Process[] helpers = [];
        for (int wait = 0; helpers.Length == 0 && wait < 1000; wait++)
        {
            helpers = [.. Helpers()];
            if (helpers.Length == 0)
                await Task.Delay(10);
        }
        Assert.NotEmpty(helpers);
        await Task.Delay(100);
        foreach (Process helper in helpers)
            helper.Kill();
        Assert.False(compile.IsCompleted, "The compilation ended before the helper was stopped.");

        Type? type = await compile;
        Assert.NotNull(type);
        Assert.Equal("Ended", type!.Name);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"The client waited {watch.Elapsed} for a helper that had ended.");
        Assert.Equal(helperResults, CompilerWorker.HelperResults);

        // The next compilation starts a new helper.
        Type? next = Ioc.Default.GetRequiredService<Compiler>()
            .CompileClassToType($"public class AfterEnded {{ }} // {Guid.NewGuid()}", Random.Shared.Next(), scriptName: "AfterEnded");
        Assert.NotNull(next);
        Assert.Equal(helperResults + 1, CompilerWorker.HelperResults);
    }

    [Fact]
    public void A_helper_whose_input_closes_finishes_the_compilations_it_already_received()
    {
        // The client closing (or exiting) closes the helper's input right after the last request.
        string folder = Path.Combine(Path.GetTempPath(), "skua-helper-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
            string[] references = [typeof(object).Assembly.Location, Path.Combine(runtime, "System.Runtime.dll")];
            StringBuilder requests = new();
            for (int id = 1; id <= 4; id++)
            {
                string source = id == 4 ? "public class Broken { int X => \"x\"; }" : $"public class Closed{id} {{ }}";
                requests.AppendLine(JsonSerializer.Serialize(new CompilerWorker.Request(id, source, Path.Combine(folder, $"{id}.dll"), false, references)));
            }

            using MemoryStream input = new(new UTF8Encoding(false).GetBytes(requests.ToString()));
            using MemoryStream output = new();
            CompilerWorker.RunServer(input, output);

            Dictionary<int, string?> results = Encoding.UTF8.GetString(output.ToArray())
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => JsonSerializer.Deserialize<CompilerWorker.Result>(line)!)
                .ToDictionary(r => r.Id, r => r.Error);
            Assert.Equal([1, 2, 3, 4], results.Keys.Order());
            for (int id = 1; id <= 3; id++)
            {
                Assert.Null(results[id]);
                Assert.True(File.Exists(Path.Combine(folder, $"{id}.dll")));
            }
            Assert.Contains("CS0029", results[4]);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch { }
        }
    }

    private static IEnumerable<Process> Helpers() =>
        Process.GetProcessesByName("Skua.Tests").Where(p => p.Id != Environment.ProcessId);
}
