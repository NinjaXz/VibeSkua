using System.Collections.Concurrent;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.Messaging;
using Newtonsoft.Json;
using Skua.Core.Interfaces;
using Skua.Core.Scripts;
using Xunit;

namespace Skua.Tests;

// ScriptBank.Items follows the inventory's rule: a failed read is not reported as an empty bank, and cancellation is
// never swallowed.
public class BankReadTests
{
    private static readonly string BankJson = JsonConvert.SerializeObject(new[]
    {
        new { ItemID = 501, sName = "Dragon Scale", sType = "Item", sES = "None", CharItemID = 9, iQty = 12 }
    });

    private sealed class BankFlash : IFlashUtil
    {
        // What each read of world.bankinfo.items returns, in order; the last one repeats.
        public string?[] Reads = { BankJson };
        public int? GameItemCount = 1; // null: the count can't be read
        public Exception? Throw;
        public int ItemReads;

        public event FlashCallHandler? FlashCall { add { } remove { } }
        public void InitializeFlash() { }
        public string? Call(string function, params object[] args) => (string?)Call(function, typeof(string), args);
        public T? Call<T>(string function, params object[] args) => (T?)Call(function, typeof(T), args);

        public object? Call(string function, Type type, params object[] args)
        {
            if (function == "getGameObject" && args.Length > 0)
            {
                switch ((string)args[0])
                {
                    case "world.bankinfo.items":
                        if (Throw is not null)
                            throw Throw;
                        int read = Interlocked.Increment(ref ItemReads) - 1;
                        return Reads[Math.Min(read, Reads.Length - 1)];
                    case "world.bankinfo.items.length":
                        return GameItemCount?.ToString();
                }
            }
            return type == typeof(bool) ? false : null;
        }

        public object FromFlashXml(XElement el) => el;
        public IFlashObject<T> CreateFlashObject<T>(string path) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private static (ScriptBank Bank, ConcurrentQueue<string> DebugLog) Bank(BankFlash flash, IScriptManager? manager = null, bool loggedIn = true)
    {
        ConcurrentQueue<string> debug = new();
        ILogService logger = Stub.Of<ILogService>(s => s.Set("DebugLog", args => { debug.Enqueue((string)args![0]!); return null; }));
        ScriptBank bank = new(new(() => flash), new(() => Stub.Of<IScriptSend>()), new(() => Stub.Of<IScriptMap>()),
            new(() => Stub.Of<IScriptWait>()), new(() => Stub.Of<IScriptInventory>()), new(() => Stub.Of<IScriptOption>()),
            new(() => manager ?? Stub.Of<IScriptManager>()), new(() => Stub.Of<IScriptPlayer>(s => s.Set("LoggedIn", _ => loggedIn))), logger, new(() => Stub.Of<IScriptHouseInv>()));
        return (bank, debug);
    }

    [Fact]
    public void A_read_that_comes_back_empty_while_the_game_holds_bank_items_is_read_again()
    {
        BankFlash flash = new() { Reads = new[] { null, BankJson } };
        (ScriptBank bank, ConcurrentQueue<string> debug) = Bank(flash);
        try
        {
            Assert.Single(bank.Items);
            Assert.Equal(2, flash.ItemReads);
            Assert.Contains(debug, line => line.Contains("Bank read failed"));
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(bank);
        }
    }

    [Fact]
    public void A_read_that_cannot_be_parsed_is_read_again()
    {
        BankFlash flash = new() { Reads = new[] { "[{\"ItemID\":", BankJson } };
        (ScriptBank bank, _) = Bank(flash);
        try
        {
            Assert.Equal("Dragon Scale", Assert.Single(bank.Items).Name);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(bank);
        }
    }

    [Fact]
    public void An_empty_or_unloaded_bank_gives_an_empty_list_without_retries()
    {
        BankFlash flash = new() { Reads = new string?[] { null }, GameItemCount = 0 };
        (ScriptBank bank, ConcurrentQueue<string> debug) = Bank(flash);
        try
        {
            Assert.Empty(bank.Items);
            Assert.Equal(1, flash.ItemReads);
            Assert.Empty(debug);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(bank);
        }
    }

    [Fact]
    public void A_read_that_keeps_failing_gives_up_after_the_retries()
    {
        BankFlash flash = new() { Reads = new string?[] { null } };
        (ScriptBank bank, ConcurrentQueue<string> debug) = Bank(flash);
        try
        {
            Assert.Empty(bank.Items);
            Assert.Equal(4, flash.ItemReads);
            // The line that tells a wrong empty list from a read that recovered.
            Assert.Single(debug, line => line.Contains("treating it as empty"));
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(bank);
        }
    }

    [Fact]
    public void Cancellation_is_not_swallowed()
    {
        BankFlash flash = new() { Throw = new OperationCanceledException() };
        (ScriptBank bank, _) = Bank(flash);
        try
        {
            Assert.Throws<OperationCanceledException>(() => bank.Items);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(bank);
        }
    }

    // Sourcery on #85: an empty list is accepted only when the game confirms the bank holds no items.
    [Fact]
    public void An_empty_list_while_the_game_holds_bank_items_is_read_again()
    {
        BankFlash flash = new() { Reads = new[] { "[]", BankJson } };
        (ScriptBank bank, _) = Bank(flash);
        try
        {
            Assert.Single(bank.Items);
            Assert.Equal(2, flash.ItemReads);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(bank);
        }
    }

    [Theory]
    [InlineData(true, 2)]  // a loaded bank whose count can't be read: read again
    [InlineData(false, 1)] // a bank not loaded this session: nothing to read, no retries
    public void A_count_that_cannot_be_read_is_a_failed_read_only_for_a_loaded_bank(bool loaded, int reads)
    {
        BankFlash flash = new() { Reads = new[] { null, BankJson }, GameItemCount = null };
        (ScriptBank bank, _) = Bank(flash);
        bank.Loaded = loaded;
        try
        {
            Assert.Equal(loaded ? 1 : 0, bank.Items.Count);
            Assert.Equal(reads, flash.ItemReads);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(bank);
        }
    }
    // Re-review of #85: the same stop and window-thread rules as the inventory.
    [Fact]
    public void Stopping_the_script_during_the_retries_stops_the_bank_read()
    {
        using CancellationTokenSource stop = new();
        BankFlash flash = new() { Reads = new string?[] { null } };
        (ScriptBank bank, _) = Bank(flash, Stub.Of<IScriptManager>(s => s.Set("ScriptCts", _ => stop)));
        try
        {
            ThreadRun.Start(() => _ = bank.Items, "Script Thread", out Thread thread, out Func<Exception?> error);
            SpinWait.SpinUntil(() => Volatile.Read(ref flash.ItemReads) >= 1, 5000);
            stop.Cancel();
            Assert.True(thread.Join(5000));
            Assert.IsAssignableFrom<OperationCanceledException>(error());
            Assert.True(flash.ItemReads < 4, $"The stopped script read the bank {flash.ItemReads} times.");
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(bank);
        }
    }

    [Fact]
    public void A_window_thread_reads_the_bank_again_without_waiting()
    {
        BankFlash flash = new() { Reads = new string?[] { null } };
        (ScriptBank bank, _) = Bank(flash);
        try
        {
            System.Diagnostics.Stopwatch watch = new();
            ThreadRun.Start(() =>
            {
                SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
                watch.Start();
                _ = bank.Items;
                watch.Stop();
            }, "Window", out Thread thread, out Func<Exception?> error);
            Assert.True(thread.Join(5000));
            Assert.Null(error());
            Assert.True(flash.ItemReads > 1, "The failed read was not tried again.");
            Assert.True(watch.ElapsedMilliseconds < 150, $"The window thread waited {watch.ElapsedMilliseconds} ms.");
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(bank);
        }
    }

    // Review of #85: a connection that drops without a logout message leaves Loaded set.
    [Fact]
    public void A_loaded_bank_is_not_read_again_after_the_connection_dropped()
    {
        BankFlash flash = new() { Reads = new string?[] { null }, GameItemCount = null };
        (ScriptBank bank, ConcurrentQueue<string> debug) = Bank(flash, loggedIn: false);
        bank.Loaded = true;
        try
        {
            Assert.Empty(bank.Items);
            Assert.Equal(1, flash.ItemReads);
            Assert.Empty(debug);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(bank);
        }
    }
}
