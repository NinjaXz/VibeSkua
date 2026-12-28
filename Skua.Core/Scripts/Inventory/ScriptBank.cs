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
        ILogService logger,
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
        _logger = logger;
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
    private readonly ILogService _logger;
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

    private readonly FlashItemsReader<InventoryItem> _itemsReader = new("world.bankinfo.items", i => i.Clone());

    // Same rule as the inventory (ScriptInventory.Items): a read that failed while the game holds bank items is tried
    // again and logged, instead of looking like an empty bank. Cancellation is never swallowed.

    public List<InventoryItem> Items
    {
        get
        {
            List<InventoryItem>? items = ReadItems(out string? failure);
            for (int retry = 1; items is null && retry <= ItemsReadRetry.Retries; retry++)
            {
                LogItemsReadFailure(ref _lastItemsFailureLog, $"Bank read failed ({failure}); reading again ({retry}/{ItemsReadRetry.Retries}).");
                ItemsReadRetry.Pause(Manager);
                items = ReadItems(out failure);
            }
            if (items is null)
                LogItemsReadFailure(ref _lastItemsGaveUpLog, $"Bank read failed ({failure}) after {ItemsReadRetry.Retries} retries; treating it as empty.");
            return items ?? new();
        }
    }

    // At most one line of each kind every few seconds, so a failure that keeps happening doesn't flood the debug log.
    // Giving up has its own limit: it comes right after the "reading again" lines and tells a wrong empty list from a
    // read that recovered.
    private long _lastItemsFailureLog;
    private long _lastItemsGaveUpLog;

    private void LogItemsReadFailure(ref long lastLog, string message)
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref lastLog);
        if (now - last < 5000 || Interlocked.CompareExchange(ref lastLog, now, last) != last)
            return;
        _logger.DebugLog(message);
    }

    // The bank items, or null when the read failed while the game holds bank items. A bank that is not loaded, or is
    // really empty, gives an empty list, not a failure.
    private List<InventoryItem>? ReadItems(out string? failure)
    {
        failure = null;
        List<InventoryItem>? items;
        try
        {
            items = _itemsReader.Read(Flash);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            failure = $"{e.GetType().Name}: {e.Message}";
            return null;
        }
        if (items is { Count: > 0 })
            return items;

        // Nothing, or an empty list, came back: accept it only when the game confirms it holds no items. A count that
        // can't be read is a failed read too, except for a bank that was not loaded this session (no items to read yet) or
        // a player who is not logged in: a dropped connection leaves Loaded set until the next logout.
        int held;
        try
        {
            held = Flash.GetGameObject("world.bankinfo.items.length", -1);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            held = -1;
        }
        if (held == 0 || (held < 0 && (!Loaded || !Player.LoggedIn)))
            return items ?? new();
        failure = held > 0 ? "the game holds items but the read returned none" : "the read returned none and the item count could not be read";
        return null;
    }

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