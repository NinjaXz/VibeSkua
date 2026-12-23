using System.Collections.Concurrent;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.Messaging;
using Newtonsoft.Json;
using Skua.Core.Interfaces;
using Skua.Core.Models.Items;
using Skua.Core.Scripts;
using Xunit;

namespace Skua.Tests;

// A failed read of world.myAvatar.items used to give an empty list. Scripts then reported the equipped class as
// "not in inventory or bank" and stopped, while the game showed it equipped.
public class InventoryReadTests
{
    private const string ClassName = "Verus DoomKnight";

    private static readonly string ItemsJson = JsonConvert.SerializeObject(new[]
    {
        new { ItemID = 77, sName = ClassName, sType = "Class", sES = "ar", bEquip = 1, CharItemID = 7, iQty = 1 }
    });

    private sealed class ItemsFlash : IFlashUtil
    {
        // What each read of world.myAvatar.items returns, in order; the last one repeats.
        public string?[] Reads = { ItemsJson };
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
                    case "world.myAvatar.items":
                        if (Throw is not null)
                            throw Throw;
                        int read = Interlocked.Increment(ref ItemReads) - 1;
                        return Reads[Math.Min(read, Reads.Length - 1)];
                    case "world.myAvatar.items.length":
                        return GameItemCount?.ToString();
                }
            }
            return type == typeof(bool) ? false : null;
        }

        public object FromFlashXml(XElement el) => el;
        public IFlashObject<T> CreateFlashObject<T>(string path) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private static (ScriptInventory Inventory, ConcurrentQueue<string> DebugLog) Inventory(ItemsFlash flash)
    {
        ConcurrentQueue<string> debug = new();
        IScriptPlayer player = Stub.Of<IScriptPlayer>(s => s.Set("LoggedIn", _ => true).Set("Playing", _ => true));
        ILogService logger = Stub.Of<ILogService>(s => s.Set("DebugLog", args => { debug.Enqueue((string)args![0]!); return null; }));
        ScriptInventory inventory = new(new(() => flash), new(() => Stub.Of<IScriptSend>()), new(() => Stub.Of<IScriptOption>()),
            new(() => Stub.Of<IScriptWait>()), new(() => Stub.Of<IScriptMap>()), new(() => Stub.Of<IScriptManager>()),
            new(() => player), logger);
        return (inventory, debug);
    }

    [Fact]
    public void A_read_that_comes_back_empty_while_the_game_holds_items_is_read_again()
    {
        ItemsFlash flash = new() { Reads = new[] { null, ItemsJson } };
        (ScriptInventory inventory, ConcurrentQueue<string> debug) = Inventory(flash);
        try
        {
            Assert.True(((IScriptInventory)inventory).Contains(ClassName));
            Assert.Equal(2, flash.ItemReads);
            Assert.Contains(debug, line => line.Contains("Inventory read failed"));
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    [Fact]
    public void A_read_that_cannot_be_parsed_is_read_again_and_the_equipped_class_is_seen()
    {
        ItemsFlash flash = new() { Reads = new[] { "[{\"ItemID\":", ItemsJson } };
        (ScriptInventory inventory, _) = Inventory(flash);
        try
        {
            InventoryItem item = Assert.Single(inventory.Items);
            Assert.Equal(ClassName, item.Name);
            Assert.True(item.Equipped);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    [Fact]
    public void A_character_with_no_items_yet_gets_an_empty_list_without_retries()
    {
        ItemsFlash flash = new() { Reads = new string?[] { null }, GameItemCount = 0 };
        (ScriptInventory inventory, ConcurrentQueue<string> debug) = Inventory(flash);
        try
        {
            Assert.Empty(inventory.Items);
            Assert.Equal(1, flash.ItemReads);
            Assert.Empty(debug);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    [Fact]
    public void A_read_that_keeps_failing_gives_up_after_the_retries()
    {
        ItemsFlash flash = new() { Reads = new string?[] { null } };
        (ScriptInventory inventory, _) = Inventory(flash);
        try
        {
            Assert.Empty(inventory.Items);
            Assert.Equal(4, flash.ItemReads);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    [Fact]
    public void Cancellation_is_not_swallowed()
    {
        ItemsFlash flash = new() { Throw = new OperationCanceledException() };
        (ScriptInventory inventory, _) = Inventory(flash);
        try
        {
            Assert.Throws<OperationCanceledException>(() => inventory.Items);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    // Sourcery on #85: an empty list is accepted only when the game confirms it holds no items.
    [Fact]
    public void An_empty_list_while_the_game_holds_items_is_read_again()
    {
        ItemsFlash flash = new() { Reads = new[] { "[]", ItemsJson } };
        (ScriptInventory inventory, _) = Inventory(flash);
        try
        {
            Assert.True(((IScriptInventory)inventory).Contains(ClassName));
            Assert.Equal(2, flash.ItemReads);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    [Fact]
    public void A_count_that_cannot_be_read_counts_as_a_failed_read()
    {
        ItemsFlash flash = new() { Reads = new[] { null, ItemsJson }, GameItemCount = null };
        (ScriptInventory inventory, _) = Inventory(flash);
        try
        {
            Assert.True(((IScriptInventory)inventory).Contains(ClassName));
            Assert.Equal(2, flash.ItemReads);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }
}
