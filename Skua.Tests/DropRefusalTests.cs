using System.Collections.Concurrent;
using System.Reflection;
using CommunityToolkit.Mvvm.Messaging;
using Skua.Core.Interfaces;
using Skua.Core.Messaging;
using Skua.Core.Models.Items;
using Skua.Core.Scripts;

namespace Skua.Tests;

// Found in the logs of 2026-12-17: the drop loop re-sent getDrop every 1-2s for items the server kept refusing
// (229 "Item already in your Bank", 66 "full stack"), because any freed slot counted as a reason to retry.
public class DropRefusalTests
{
    private sealed class Game
    {
        public readonly List<InventoryItem> Inventory = new();
        public readonly List<InventoryItem> Bank = new();
        public int FreeSlots = 10;
        public readonly ConcurrentQueue<string> Packets = new();
    }

    private static ScriptDrop NewDrop(Game game)
    {
        IScriptInventory inventory = Stub.Of<IScriptInventory>(s => s
            .Set("Items", _ => game.Inventory)
            .Set("FreeSlots", _ => game.FreeSlots)
            .Set("MiscFreeSlots", _ => 0)
            .Set("HasSpaceFor", _ => true));
        IScriptBank bank = Stub.Of<IScriptBank>(s => s.Set("Items", _ => game.Bank));
        IScriptSend send = Stub.Of<IScriptSend>(s => s.Set("Packet", a => { game.Packets.Enqueue((string)a![0]!); return null; }));
        return new ScriptDrop(
            new(() => Stub.Of<IFlashUtil>()), new(() => send), new(() => Stub.Of<IScriptMap>()), new(() => Stub.Of<IScriptWait>()),
            new(() => Stub.Of<IScriptOption>()), new(() => Stub.Of<IScriptPlayer>()), new(() => inventory),
            new(() => bank), new(() => Stub.Of<IScriptTempInv>()));
    }

    // Runs one pass the way the automatic loop does: refused drops are held back.
    private static int LoopPass(ScriptDrop drop, Game game)
    {
        var loopToken = (AsyncLocal<CancellationToken?>)typeof(ScriptDrop).GetField("_loopToken", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(drop)!;
        int before = game.Packets.Count;
        loopToken.Value = CancellationToken.None;
        try { drop.PickupAll(skipWait: true); }
        finally { loopToken.Value = null; }
        return game.Packets.Count - before;
    }

    private static void Refuse(int id) =>
        StrongReferenceMessenger.Default.Send<DropPickupResultMessage, int>(new(id, false), (int)MessageChannels.GameEvents);

    private static void Run(Action<ScriptDrop, Game> test)
    {
        Game game = new();
        ScriptDrop drop = NewDrop(game);
        try { test(drop, game); }
        finally { StrongReferenceMessenger.Default.UnregisterAll(drop); }
    }

    private static void Drop(int id) =>
        StrongReferenceMessenger.Default.Send<ItemDroppedMessage, int>(new(new ItemBase { ID = id, Name = $"Item {id}", Quantity = 1 }), (int)MessageChannels.GameEvents);

    [Fact]
    public void ItemInBank_NotResentWhenSlotsFree_ResentWhenBankQuantityChanges() => Run((drop, game) =>
    {
        const int id = 910001;
        game.Bank.Add(new InventoryItem { ID = id, Name = "Banked", Quantity = 1 });
        Drop(id);
        Assert.Equal(1, LoopPass(drop, game));
        Refuse(id);

        game.FreeSlots += 3;
        Assert.Equal(0, LoopPass(drop, game));
        Assert.Equal(0, LoopPass(drop, game));

        game.Bank.Clear();
        Assert.Equal(1, LoopPass(drop, game));
    });

    [Fact]
    public void FullStack_NotResentWhenSlotsFree_ResentWhenStackIsUsed() => Run((drop, game) =>
    {
        const int id = 910002;
        InventoryItem stack = new() { ID = id, Name = "Stacked", Quantity = 300, MaxStack = 300 };
        game.Inventory.Add(stack);
        Drop(id);
        Assert.Equal(1, LoopPass(drop, game));
        Refuse(id);

        game.FreeSlots += 1;
        Assert.Equal(0, LoopPass(drop, game));

        stack.Quantity = 290;
        Assert.Equal(1, LoopPass(drop, game));
    });

    [Fact]
    public void BagFull_ResentOnceASlotFrees() => Run((drop, game) =>
    {
        const int id = 910003;
        game.FreeSlots = 0;
        Drop(id);
        Assert.Equal(1, LoopPass(drop, game));
        Refuse(id);

        Assert.Equal(0, LoopPass(drop, game));
        game.FreeSlots = 1;
        Assert.Equal(1, LoopPass(drop, game));
    });

    [Fact]
    public void ExplicitPickup_AlwaysResends() => Run((drop, game) =>
    {
        const int id = 910004;
        game.Bank.Add(new InventoryItem { ID = id, Name = "Banked", Quantity = 1 });
        Drop(id);
        drop.Pickup(id);
        Refuse(id);

        int before = game.Packets.Count;
        drop.Pickup(id);
        Assert.Equal(before + 1, game.Packets.Count);
    });
}
