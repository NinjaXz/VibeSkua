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
        public int BankReads;
        public readonly ConcurrentQueue<string> Packets = new();
    }

    private static ScriptDrop NewDrop(Game game)
    {
        IScriptInventory inventory = Stub.Of<IScriptInventory>(s => s
            .Set("Items", _ => game.Inventory)
            .Set("FreeSlots", _ => game.FreeSlots)
            .Set("MiscFreeSlots", _ => 0)
            .Set("HasSpaceFor", _ => true));
        IScriptBank bank = Stub.Of<IScriptBank>(s => s.Set("Items", _ => { game.BankReads++; return game.Bank; }));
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

    // The held quantities are read at most every few seconds (each read serializes the whole bank in Flash); this
    // stands for that time passing.
    private static void ExpireHeld(ScriptDrop drop) =>
        typeof(ScriptDrop).GetField("_held", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(drop, null);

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
        ExpireHeld(drop);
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
        ExpireHeld(drop);
        Assert.Equal(1, LoopPass(drop, game));
    });

    // Found on 2026-12-20: with a big bank, every pass read the whole bank again for every refused drop, and the
    // game fell to 2-5 fps the longer the script ran.
    [Fact]
    public void RefusedDrops_ReadTheBankOnceWhileTheQuantitiesAreFresh() => Run((drop, game) =>
    {
        int[] ids = { 910010, 910011, 910012 };
        foreach (int id in ids)
        {
            game.Bank.Add(new InventoryItem { ID = id, Name = $"Banked {id}", Quantity = 1 });
            Drop(id);
        }
        Assert.Equal(ids.Length, LoopPass(drop, game));
        foreach (int id in ids)
            Refuse(id);

        int reads = game.BankReads;
        for (int pass = 0; pass < 5; pass++)
            Assert.Equal(0, LoopPass(drop, game));
        Assert.True(game.BankReads - reads <= 1, $"bank read {game.BankReads - reads} times in 5 passes");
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

    // An explicit pickup overlapping the loop's: the server accepts one request and refuses the other after it.
    [Fact]
    public void A_refusal_after_the_drop_was_taken_does_not_hold_back_the_next_one() => Run((drop, game) =>
    {
        const int id = 910005;
        game.Bank.Add(new InventoryItem { ID = id, Name = "Banked", Quantity = 1 });
        Drop(id);
        StrongReferenceMessenger.Default.Send<DropPickupResultMessage, int>(new(id, true), (int)MessageChannels.GameEvents);
        Refuse(id);

        Drop(id);
        Assert.Equal(1, LoopPass(drop, game));
    });

    [Fact]
    public void A_sold_item_makes_the_next_check_read_the_quantities_again() => Run((drop, game) =>
    {
        const int id = 910006;
        InventoryItem stack = new() { ID = id, Name = "Stacked", Quantity = 300, MaxStack = 300 };
        game.Inventory.Add(stack);
        Drop(id);
        Assert.Equal(1, LoopPass(drop, game));
        Refuse(id);
        Assert.Equal(0, LoopPass(drop, game));

        // No ExpireHeld: the sell message alone drops the snapshot
        game.Inventory.Clear();
        StrongReferenceMessenger.Default.Send<ItemSoldMessage, int>(new(id, 300, 0, 0, false), (int)MessageChannels.GameEvents);
        Assert.Equal(1, LoopPass(drop, game));
    });

    // Sourcery on #82, kept as is: with the bank not loaded, "already in your bank" looks like "bag full", so the drop
    // is retried when a slot frees. Bounded: one request per freed slot, never on every pass.
    [Fact]
    public void With_the_bank_not_loaded_a_banked_drop_costs_at_most_one_request_per_freed_slot() => Run((drop, game) =>
    {
        const int id = 910020; // in the bank, but the bank was never loaded: it reads empty
        Drop(id);
        Assert.Equal(1, LoopPass(drop, game));
        Refuse(id);
        Assert.Equal(0, LoopPass(drop, game));

        game.FreeSlots += 1;
        ExpireHeld(drop);
        Assert.Equal(1, LoopPass(drop, game));
        Refuse(id);
        for (int pass = 0; pass < 5; pass++)
            Assert.Equal(0, LoopPass(drop, game));

        game.FreeSlots += 1;
        ExpireHeld(drop);
        Assert.Equal(1, LoopPass(drop, game));
    });

    // Sourcery on #82, kept as is: a unique item is refused whether it sits in the bank or in the inventory, so moving
    // it between the two (same total) is no reason to ask again.
    [Fact]
    public void Moving_a_refused_item_between_bank_and_inventory_does_not_resend_it() => Run((drop, game) =>
    {
        const int id = 910021;
        game.Bank.Add(new InventoryItem { ID = id, Name = "Unique", Quantity = 1 });
        Drop(id);
        Assert.Equal(1, LoopPass(drop, game));
        Refuse(id);

        game.Bank.Clear();
        game.Inventory.Add(new InventoryItem { ID = id, Name = "Unique", Quantity = 1 });
        ExpireHeld(drop);
        Assert.Equal(0, LoopPass(drop, game));

        game.Inventory.Clear(); // sold or used up: the total changed, so it is asked again
        ExpireHeld(drop);
        Assert.Equal(1, LoopPass(drop, game));
    });

    private static void Accept(int id, int quantity) =>
        StrongReferenceMessenger.Default.Send<DropPickupResultMessage, int>(new(id, true) { Quantity = quantity }, (int)MessageChannels.GameEvents);

    // Review of #82: every accepted pickup dropped the snapshot, so normal farming read the bank on almost every pass.
    [Fact]
    public void Accepted_drops_do_not_read_the_bank_again() => Run((drop, game) =>
    {
        const int refusedId = 910030, farmedId = 910031;
        game.Bank.Add(new InventoryItem { ID = refusedId, Name = "Banked", Quantity = 1 });
        Drop(refusedId);
        Assert.Equal(1, LoopPass(drop, game));
        Refuse(refusedId);

        int reads = game.BankReads;
        for (int pass = 0; pass < 10; pass++)
        {
            Drop(farmedId);
            Assert.Equal(1, LoopPass(drop, game));
            Accept(farmedId, 1);
        }
        Assert.True(game.BankReads - reads <= 1, $"bank read {game.BankReads - reads} times in 10 passes");
    });

    [Fact]
    public void An_accepted_quantity_counts_for_the_next_refusal() => Run((drop, game) =>
    {
        const int id = 910032;
        InventoryItem stack = new() { ID = id, Name = "Stacked", Quantity = 295, MaxStack = 300 };
        game.Inventory.Add(stack);
        Drop(910033); // refused, so that a snapshot is taken with 295
        Refuse(910033);
        Drop(id);
        Accept(id, 5);
        stack.Quantity = 300;

        Drop(id);
        Assert.Equal(1, LoopPass(drop, game)); // the other refused drop is held back
        Refuse(id);
        ExpireHeld(drop); // the real quantity is the one counted: no reason to ask again
        Assert.Equal(0, LoopPass(drop, game));
    });

    // Review of #82: a server refusal with no visible reason must not hold a drop back for good.
    [Fact]
    public void A_refused_drop_is_asked_for_again_after_a_while() => Run((drop, game) =>
    {
        const int id = 910034;
        game.Inventory.Add(new InventoryItem { ID = id, Name = "Stacked", Quantity = 10, MaxStack = 300 });
        Drop(id);
        Assert.Equal(1, LoopPass(drop, game));
        Refuse(id);
        Assert.Equal(0, LoopPass(drop, game));

        typeof(ScriptDrop).GetField("_refusalRetryAfter", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(drop, TimeSpan.Zero);
        Assert.Equal(1, LoopPass(drop, game));
    });
}
