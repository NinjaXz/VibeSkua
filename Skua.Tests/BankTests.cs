using Skua.Core.Interfaces;
using Skua.Core.Models.Items;
using Skua.Core.Scripts;

namespace Skua.Tests;

public class BankTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Moving_by_name_or_id_reports_the_result_of_the_move(bool moves)
    {
        IScriptBank bank = new FakeBank(moves, new InventoryItem { ID = 7, Name = "Helm" });

        Assert.Equal(moves, bank.ToInventory("Helm"));
        Assert.Equal(moves, bank.ToInventory(7));
    }

    [Fact]
    public void Moving_an_item_that_is_not_in_the_bank_reports_false()
    {
        FakeBank bank = new(true);
        IScriptBank scriptBank = bank;

        Assert.False(scriptBank.ToInventory("Helm"));
        Assert.False(scriptBank.ToInventory(7));
        Assert.Equal(0, bank.Moves);
    }

    private sealed class FakeBank(bool moves, params InventoryItem[] items) : IScriptBank
    {
        public int Moves { get; private set; }
        public List<InventoryItem> Items { get; } = [.. items];
        public int Slots => 100;
        public int UsedSlots => Items.Count;
        public bool Loaded { get; set; } = true;

        public bool ToInventory(InventoryItem item)
        {
            Moves++;
            return moves;
        }

        public void Load(bool waitForLoad = true) { }
        public void Open() { }
        public bool Swap(string invItem, string bankItem) => throw new NotSupportedException();
        public bool Swap(int invItem, int bankItem) => throw new NotSupportedException();
        public bool Swap(InventoryItem invItem, InventoryItem bankItem) => throw new NotSupportedException();
        public bool EnsureSwap(string invItem, string bankItem, bool loadBank = true) => throw new NotSupportedException();
        public bool EnsureSwap(int invItem, int bankItem, bool loadBank = true) => throw new NotSupportedException();
        public bool EnsureToInventory(string name, bool loadBank = true) => throw new NotSupportedException();
        public bool EnsureToInventory(int id, bool loadBank = true) => throw new NotSupportedException();
    }

    // The real bank: a move the server applies only while the script waits, as in the game.
    private static (IScriptBank Bank, List<string> Waits) RealBank(InventoryItem item, List<InventoryItem> bag, List<InventoryItem> house)
    {
        List<string> waits = new();
        IFlashUtil flash = Stub.Of<IFlashUtil>(s => s
            .Set("GetGameObject", args => args![0] is "world.bankinfo.items" ? new List<InventoryItem> { item } : args.Length > 1 ? args[1] : null));
        IScriptWait wait = Stub.Of<IScriptWait>(s => s
            .Set("ForBankToInventory", args =>
            {
                waits.Add("bag");
                // A wait by name ends at once when the bag has another item with that name.
                if (args![0] is int || !bag.Any(i => i.Name == (string)args[0]!))
                    bag.Add(item);
                return true;
            })
            .Set("ForBankToHouseInventory", _ => { waits.Add("house"); house.Add(item); return true; }));
        IScriptInventory inventory = Stub.Of<IScriptInventory>(s => s
            .Set("Items", _ => bag).Set("HasSpaceFor", _ => true)
            .Set("Contains", args => bag.Any(i => args![0] is int id ? i.ID == id : i.Name == (string)args[0]!)));
        IScriptHouseInv houseInv = Stub.Of<IScriptHouseInv>(s => s
            .Set("Items", _ => house)
            .Set("Contains", args => house.Any(i => args![0] is int id ? i.ID == id : i.Name == (string)args[0]!)));
        IScriptBank bank = new ScriptBank(new(() => flash), new(() => Stub.Of<IScriptSend>()), new(() => Stub.Of<IScriptMap>()),
            new(() => wait), new(() => inventory), new(() => Stub.Of<IScriptOption>()), new(() => Stub.Of<IScriptManager>()),
            new(() => Stub.Of<IScriptPlayer>()), Stub.Of<ILogService>(), new(() => houseInv));
        return (bank, waits);
    }

    // The game goes by either: most house items come with bHouse off and only their type tells.
    [Theory]
    [InlineData("House", false)]
    [InlineData("Wall Item", false)]
    [InlineData("Floor Item", false)]
    [InlineData("Item", true)]
    public void A_house_item_is_looked_for_in_the_house_inventory(string type, bool flagged)
    {
        InventoryItem item = new() { ID = 8, Name = "Thing", CategoryString = type, House = flagged };
        (IScriptBank bank, List<string> waits) = RealBank(item, [], []);
        Assert.True(bank.ToInventory(item));
        Assert.Equal(["house"], waits);
    }

    [Fact]
    public void An_item_that_shares_its_name_with_one_in_the_bag_is_waited_for_by_id()
    {
        InventoryItem item = new() { ID = 9, Name = "Twin", CategoryString = "Sword" };
        (IScriptBank bank, _) = RealBank(item, [new InventoryItem { ID = 10, Name = "Twin", CategoryString = "Armor" }], []);
        Assert.True(bank.ToInventory(item));
    }
}
