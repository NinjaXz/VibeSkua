using Skua.Core.Interfaces;
using Skua.Core.Models.Items;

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
}
