using System.Diagnostics;
using Skua.Core.Services;

namespace Skua.Tests;

public sealed class LogExportTests : IDisposable
{
    private readonly string _base = Directory.CreateDirectory(Path.Combine(TestEnvironment.Root, $"Logs_{Guid.NewGuid():N}")).FullName;
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(20);

    public void Dispose()
    {
        TestEnvironment.RequireInsideRoot(_base);
        Directory.Delete(_base, recursive: true);
    }

    private static ScriptLogExport.Target Client(int position, bool alive = true) => new(position, () => alive);

    [Fact]
    public async Task Simultaneous_exports_do_not_mix()
    {
        await Task.WhenAll(Enumerable.Range(0, 6).Select(async n =>
        {
            string folder = ScriptLogExport.CreateExportFolder(_base);
            int token = ScriptLogExport.CreateRequest(folder);
            Task<ScriptLogExport.Result> wait = ScriptLogExport.WaitAsync(folder, [Client(1), Client(11)], TimeSpan.FromSeconds(10), Poll);
            await Task.WhenAll(new[] { 1, 11 }.Select(p => Task.Run(() => Assert.True(ScriptLogExport.WriteLog(token, p, "Farm.cs", () => [$"export {n}"])))));
            Assert.True((await wait).IsComplete);
            ScriptLogExport.DeleteRequest(token);
            Assert.Equal(2, Directory.GetFiles(folder).Length);
            Assert.All(Directory.GetFiles(folder), f => Assert.Equal($"export {n}", File.ReadAllText(f).Trim()));
        }));
    }

    [Fact]
    public async Task A_closed_or_failing_client_ends_the_wait_early_and_is_not_counted()
    {
        string folder = ScriptLogExport.CreateExportFolder(_base);
        int token = ScriptLogExport.CreateRequest(folder);
        Assert.True(ScriptLogExport.WriteLog(token, 1, null, () => ["ok"]));
        Assert.False(ScriptLogExport.WriteLog(token, 2, "Farm.cs", () => throw new IOException("disk full")));
        Stopwatch elapsed = Stopwatch.StartNew();

        // 1 saved its log and closed right after; 3 closed without answering
        ScriptLogExport.Result result = await ScriptLogExport.WaitAsync(folder, [Client(1, alive: false), Client(2), Client(3, alive: false)], TimeSpan.FromSeconds(30), Poll);
        ScriptLogExport.DeleteRequest(token);

        Assert.Equal(new ScriptLogExport.Result(1, 3), result);
        Assert.False(result.IsComplete);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Equal("NoScript-P1.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(folder))));
    }

    [Fact]
    public async Task A_silent_client_times_out_and_its_partial_log_is_not_counted()
    {
        string folder = ScriptLogExport.CreateExportFolder(_base);
        File.WriteAllText(Path.Combine(folder, "Farm-P1.txt.part"), "half");
        ScriptLogExport.Result result = await ScriptLogExport.WaitAsync(folder, [Client(1)], TimeSpan.FromMilliseconds(300), Poll).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, result.Saved);
        Assert.Empty(Directory.GetFiles(folder));
    }

    [Fact]
    public void A_late_client_finds_no_request()
    {
        string folder = ScriptLogExport.CreateExportFolder(_base);
        int token = ScriptLogExport.CreateRequest(folder);
        ScriptLogExport.DeleteRequest(token);
        Assert.False(ScriptLogExport.WriteLog(token, 1, "Farm.cs", () => ["late"]));
        Assert.Empty(Directory.GetFiles(folder));
    }
}
