using System.Diagnostics;
using Skua.Core;

namespace Skua.Tests;

// Re-review of #89: a 32-bit client that hangs, ends early or fails to start must not leave an empty tab.
public class ClientStartWatchTests
{
    private static Process StartHungProcess()
        => Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 >nul") { CreateNoWindow = true, UseShellExecute = false })!;

    [Fact]
    public async Task A_client_that_runs_without_a_window_is_given_up_at_the_deadline()
    {
        using Process hung = StartHungProcess();
        try
        {
            Stopwatch startedAt = Stopwatch.StartNew();
            bool shown = await ClientStartWatch.WaitForWindowAsync(() => false, () => hung.HasExited, startedAt, TimeSpan.FromSeconds(1.5), pollMs: 50);
            Assert.False(shown);
            Assert.InRange(startedAt.ElapsedMilliseconds, 1400, 5000);
            Assert.False(hung.HasExited); // still hung: the caller ends it and starts the tab again as 64-bit
        }
        finally
        {
            hung.Kill(true);
        }
    }

    [Fact]
    public async Task A_client_that_ends_before_its_window_is_a_failure_at_once()
    {
        using Process early = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 3") { CreateNoWindow = true, UseShellExecute = false })!;
        Stopwatch startedAt = Stopwatch.StartNew();
        bool shown = await ClientStartWatch.WaitForWindowAsync(() => false, () => early.HasExited, startedAt, TimeSpan.FromSeconds(30), pollMs: 50);
        Assert.False(shown);
        Assert.True(startedAt.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_slow_client_that_shows_its_window_before_the_deadline_is_kept()
    {
        using Process slow = StartHungProcess();
        try
        {
            Stopwatch startedAt = Stopwatch.StartNew();
            bool shown = await ClientStartWatch.WaitForWindowAsync(() => startedAt.ElapsedMilliseconds > 700, () => slow.HasExited, startedAt,
                TimeSpan.FromSeconds(20), pollMs: 50);
            Assert.True(shown);
            Assert.True(startedAt.Elapsed < TimeSpan.FromSeconds(5));
        }
        finally
        {
            slow.Kill(true);
        }
    }

    [Fact]
    public void The_deadline_is_bounded_but_longer_than_the_first_window_search()
    {
        Assert.InRange(ClientStartWatch.Deadline32Bit, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2));
    }

    [Theory]
    [InlineData(true, false, false, true, true)]   // 32-bit, no window, first time, tab open: start again as 64-bit
    [InlineData(false, false, false, true, false)] // a 64-bit client is not retried
    [InlineData(true, true, false, true, false)]   // it showed its window after all
    [InlineData(true, false, true, true, false)]   // already restarted once
    [InlineData(true, false, false, false, false)] // the tab was closed, or the program is closing
    public void Only_a_failed_32_bit_start_of_an_open_tab_starts_again_once(bool is32Bit, bool shown, bool retried, bool tabOpen, bool expected)
        => Assert.Equal(expected, ClientStartWatch.ShouldRetryAs64Bit(is32Bit, shown, retried, tabOpen));
}
