using CommunityToolkit.Mvvm.Messaging;
using Newtonsoft.Json;
using Skua.Core.Flash;
using Skua.Core.Interfaces;
using Skua.Core.Messaging;
using Skua.Core.Models.Items;

namespace Skua.Core.Scripts;

public partial class ScriptBank : IScriptBank
{
    public ScriptBank(
        Lazy<IFlashUtil> flash,
        Lazy<IScriptSend> send,
        Lazy<IScriptMap> map,
        Lazy<IScriptWait> wait,
        Lazy<IScriptInventory> inventory,
        Lazy<IScriptOption> options,
        Lazy<IScriptManager> manager,
        Lazy<IScriptPlayer> player,
        Lazy<IScriptHouseInv> house)
    {
        _lazyFlash = flash;
        _lazySend = send;
        _lazyMap = map;
        _lazyWait = wait;
        _lazyInventory = inventory;
        _lazyOptions = options;
        _lazyManager = manager;
        _lazyPlayer = player;
        _lazyHouse = house;

        StrongReferenceMessenger.Default.Register<ScriptBank, BankLoadedMessage>(this, (r, m) => r.Loaded = true);
        StrongReferenceMessenger.Default.Register<ScriptBank, BankLoadedMessage, int>(this, (int)MessageChannels.GameEvents, (r, m) => r.Loaded = true);
        StrongReferenceMessenger.Default.Register<ScriptBank, LogoutMessage>(this, (r, m) => r.Loaded = false);
        StrongReferenceMessenger.Default.Register<ScriptBank, LogoutMessage, int>(this, (int)MessageChannels.GameEvents, (r, m) => r.Loaded = false);
    }

    private readonly Lazy<IFlashUtil> _lazyFlash;
    private readonly Lazy<IScriptSend> _lazySend;
    private readonly Lazy<IScriptMap> _lazyMap;
    private readonly Lazy<IScriptWait> _lazyWait;
    private readonly Lazy<IScriptInventory> _lazyInventory;
    private readonly Lazy<IScriptOption> _lazyOptions;
    private readonly Lazy<IScriptManager> _lazyManager;
    private readonly Lazy<IScriptPlayer> _lazyPlayer;
    private readonly Lazy<IScriptHouseInv> _lazyHouse;

    private IFlashUtil Flash => _lazyFlash.Value;
    private IScriptSend Send => _lazySend.Value;
    private IScriptMap Map => _lazyMap.Value;
    private IScriptWait Wait => _lazyWait.Value;
    private IScriptInventory Inventory => _lazyInventory.Value;
    private IScriptOption Options => _lazyOptions.Value;
    private IScriptManager Manager => _lazyManager.Value;
    private IScriptPlayer Player => _lazyPlayer.Value;
    private IScriptHouseInv House => _lazyHouse.Value;

    public bool Loaded { get; set; } = false;

    [ObjectBinding("world.bankinfo.items", Default = "new()")]
    private List<InventoryItem> _items = new();

    [ObjectBinding("world.myAvatar.objData.iBankSlots")]
    private int _slots;

    [ObjectBinding("world.myAvatar.iBankCount")]
    private int _usedSlots;

    public void Open()
    {
        if (!Flash.IsWorldLoaded || !Player.LoggedIn)
            return;

        string? currentLabel = Flash.GetGameObject<string>("ui.mcPopup.currentLabel");
        if (string.Equals(currentLabel, "Bank", StringComparison.OrdinalIgnoreCase))
            return;

        Flash.CallGameFunction("world.toggleBank");
    }

    public void Load(bool waitForLoad = true)
    {
        string? currentLabel = Flash.GetGameObject<string>("ui.mcPopup.currentLabel");
        if (string.Equals(currentLabel, "Bank", StringComparison.OrdinalIgnoreCase))
            return;
        Send.Packet($"%xt%zm%loadBank%{Map.RoomID}%All%");
        if (waitForLoad)
            Wait.ForBankLoad(20);
    }

    public bool Swap(string invItem, string bankItem)
    {
        return ((IScriptBank)this).TryGetItem(bankItem, out InventoryItem? bank) && Inventory.TryGetItem(invItem, out InventoryItem? inv) && Swap(inv!, bank!);
    }

    public bool Swap(int invItem, int bankItem)
    {
        return ((IScriptBank)this).TryGetItem(bankItem, out InventoryItem? bank) && Inventory.TryGetItem(invItem, out InventoryItem? inv) && Swap(inv!, bank!);
    }

    public bool Swap(InventoryItem invItem, InventoryItem bankItem)
    {
        if (!Inventory.CanBank(invItem) || !HasSpaceForSwap(invItem, bankItem))
            return false;
        Send.Packet($"%xt%zm%bankSwapInv%{Map.RoomID}%{invItem.ID}%{invItem.CharItemID}%{bankItem.ID}%{bankItem.CharItemID}%");
        Wait.ForInventoryToBank(invItem.ID);
        return Inventory.Contains(bankItem.ID);
    }

    public bool EnsureSwap(string invItem, string bankItem, bool loadBank = true)
    {
        if (!Inventory.TryGetItem(invItem, out InventoryItem? inv) || !Inventory.CanBank(inv!))
            return false;
        if (loadBank)
            Load();
        if (!((IScriptBank)this).TryGetItem(bankItem, out InventoryItem? bank) || !HasSpaceForSwap(inv!, bank!))
            return false;
        int i = 0;
        while (!Swap(inv!, bank!) && !Manager.ShouldExit && Player.Playing && ++i < Options.MaximumTries)
            Thread.Sleep(Options.ActionDelay);

        return Inventory.Contains(bankItem);
    }

    public bool EnsureSwap(int invItem, int bankItem, bool loadBank = true)
    {
        if (!Inventory.TryGetItem(invItem, out InventoryItem? inv) || !Inventory.CanBank(inv!))
            return false;
        if (loadBank)
            Load();
        if (!((IScriptBank)this).TryGetItem(bankItem, out InventoryItem? bank) || !HasSpaceForSwap(inv!, bank!))
            return false;
        int i = 0;
        while (!Swap(invItem, bankItem) && !Manager.ShouldExit && Player.Playing && ++i < Options.MaximumTries)
            Thread.Sleep(Options.ActionDelay);

        return Inventory.Contains(bankItem);
    }

    private bool HasSpaceForSwap(InventoryItem invItem, InventoryItem bankItem) =>
        Flash.Call<bool>("inventoryHasSpaceFor", JsonConvert.SerializeObject(bankItem), 1, false, JsonConvert.SerializeObject(invItem));

    public bool ToInventory(InventoryItem item)
    {
        if (!Inventory.HasSpaceFor(item))
            return false;
        Send.Packet($"%xt%zm%bankToInv%{Map.RoomID}%{item.ID}%{item.CharItemID}%");
        // By ID: another item with the same name in the bag would end the wait before the server answers.
        if (IsHouseItem(item))
            Wait.ForBankToHouseInventory(item.ID);
        else
            Wait.ForBankToInventory(item.ID);
        return Arrived(item);
    }

    // The game puts unbanked house, floor and wall items in the house inventory, not in the bag.
    private static bool IsHouseItem(InventoryItem item) =>
        item.House || item.Category is ItemCategory.House or ItemCategory.WallItem or ItemCategory.FloorItem;

    private bool Arrived(InventoryItem item) => IsHouseItem(item) ? House.Contains(item.ID) : Inventory.Contains(item.ID);

    public bool EnsureToInventory(string name, bool loadBank = true)
    {
        if (loadBank)
            Load();
        if (!((IScriptBank)this).TryGetItem(name, out InventoryItem? item))
            return false;
        if (!Inventory.HasSpaceFor(item!))
            return false;
        int i = 0;
        while (!((IScriptBank)this).ToInventory(item) && !Manager.ShouldExit && Player.Playing && ++i < Options.MaximumTries)
            Thread.Sleep(Options.ActionDelay);

        return Arrived(item!);
    }

    public bool EnsureToInventory(int id, bool loadBank = true)
    {
        if (loadBank)
            Load();
        if (!((IScriptBank)this).TryGetItem(id, out InventoryItem? item))
            return false;
        if (!Inventory.HasSpaceFor(item!))
            return false;
        int i = 0;
        while (!((IScriptBank)this).ToInventory(item) && !Manager.ShouldExit && Player.Playing && ++i < Options.MaximumTries)
            Thread.Sleep(Options.ActionDelay);

        return Arrived(item!);
    }
}