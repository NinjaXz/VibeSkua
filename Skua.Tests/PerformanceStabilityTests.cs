using Skua.Core.Interfaces;
using Skua.Core.Scripts;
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
}
