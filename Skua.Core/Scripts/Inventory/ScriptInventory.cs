using Newtonsoft.Json;
using Skua.Core.Flash;
using Skua.Core.Interfaces;
using Skua.Core.Models;
using Skua.Core.Models.Items;
using Skua.Core.Models.Shops;
using System.Dynamic;

namespace Skua.Core.Scripts;

public partial class ScriptInventory : IScriptInventory
{
    private readonly Lazy<IFlashUtil> _lazyFlash;
    private readonly Lazy<IScriptSend> _lazySend;
    private readonly Lazy<IScriptOption> _lazyOptions;
    private readonly Lazy<IScriptWait> _lazyWait;
    private readonly Lazy<IScriptMap> _lazyMap;
    private readonly Lazy<IScriptManager> _lazyManager;
    private readonly Lazy<IScriptPlayer> _lazyPlayer;
    private readonly ILogService _logger;
    private IFlashUtil Flash => _lazyFlash.Value;
    private IScriptOption Options => _lazyOptions.Value;
    private IScriptWait Wait => _lazyWait.Value;
    private IScriptMap Map => _lazyMap.Value;
    private IScriptManager Manager => _lazyManager.Value;
    private IScriptPlayer Player => _lazyPlayer.Value;
    private IScriptSend Send => _lazySend.Value;
    private ILogService Logger => _logger;

    public ScriptInventory(
        Lazy<IFlashUtil> flash,
        Lazy<IScriptSend> send,
        Lazy<IScriptOption> options,
        Lazy<IScriptWait> wait,
        Lazy<IScriptMap> map,
        Lazy<IScriptManager> manager,
        Lazy<IScriptPlayer> player,
        ILogService logger)
    {
        _lazyFlash = flash;
        _lazySend = send;
        _lazyOptions = options;
        _lazyWait = wait;
        _lazyMap = map;
        _lazyManager = manager;
        _lazyPlayer = player;
        _logger = logger;
        RegisterClassEquipTracking();
    }

    // A failed read of the items gave an empty list, the same as having no items. Scripts then saw the equipped class as
    // "not equipped and not in the inventory" and stopped, while the game showed it equipped. So a read that failed
    // while the game holds items is tried again, and the failure goes to the debug log.

    public List<InventoryItem> Items
    {
        get
        {
            List<InventoryItem>? items = ReadItems(out string? failure);
            for (int retry = 1; items is null && retry <= ItemsReadRetry.Retries; retry++)
            {
                LogItemsReadFailure(ref _lastItemsFailureLog, $"Inventory read failed ({failure}); reading again ({retry}/{ItemsReadRetry.Retries}).");
                ItemsReadRetry.Pause(Manager);
                items = ReadItems(out failure);
            }
            if (items is null)
                LogItemsReadFailure(ref _lastItemsGaveUpLog, $"Inventory read failed ({failure}) after {ItemsReadRetry.Retries} retries; treating it as empty.");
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
        Logger.DebugLog(message);
    }

    private readonly FlashItemsReader<InventoryItem> _itemsReader = new("world.myAvatar.items", i => i.Clone());

    // The items, or null when the read failed while the game holds items. A game with no items yet (logging in) gives
    // an empty list, not a failure.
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
        // can't be read is a failed read too. A player who is not logged in has no items to read, as before.
        int held;
        try
        {
            held = Flash.GetGameObject("world.myAvatar.items.length", -1);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            held = -1;
        }
        if (held == 0 || !Player.LoggedIn)
            return items ?? new();
        failure = held > 0 ? "the game holds items but the read returned none" : "the read returned none and the item count could not be read";
        return null;
    }

    [ObjectBinding("world.myAvatar.objData.iBagSlots")]
    private int _slots;

    // Keep Items complete; only slot usage is category-specific.
    public int UsedSlots => Flash.Call<int>("inventoryBagUsedSlots");
    public bool HasCategories => Flash.Call<bool>("hasInventoryCategories");
    public int MiscSlots => Flash.Call<int>("inventoryMiscSlots");
    public int MiscUsedSlots => Flash.Call<int>("inventoryMiscUsedSlots");
    public int MiscFreeSlots => MiscSlots - MiscUsedSlots;

    public string GetPool(ItemBase item) => Flash.Call<string>("inventoryPool", JsonConvert.SerializeObject(item)) ?? "bag";

    public bool HasSpaceFor(ItemBase item, int quantity = 1) =>
        Flash.Call<bool>("inventoryHasSpaceFor", JsonConvert.SerializeObject(item), quantity, item is ShopItem);

    public bool CanBank(InventoryItem item) => item.Category != ItemCategory.Class || !HasCategories;

    public bool IsFavorited(int itemId) => Flash.Call<bool>("isFavoriteItem", itemId);

    public void EquipItem(int id)
    {
        // Classes are checked against the server's equip packets (see ScriptInventory.ClassEquip.cs).
        if (((IScriptInventory)this).TryGetItem(id, out InventoryItem? owned) && owned!.Category == ItemCategory.Class)
        {
            EquipClass(owned);
            return;
        }

        // Already on: the game would send nothing, so there is no fight to wait out and nothing to confirm.
        if (owned?.Equipped == true)
        {
            AddTrace($"skip {owned.Name} ({id}): already on");
            return;
        }

        EquipWithDiagnostics(owned, id, () =>
        {
            dynamic item = new ExpandoObject();
            item.ItemID = id;
            Flash.CallGameFunction("world.sendEquipItemRequest", item);
        });
    }

    // A name shared by a class and another item means the class, as in IsEquipped(name).
    public void EquipItem(string name)
    {
        IScriptInventory inventory = this;
        if (!inventory.TryGetItem(name, out InventoryItem? item))
            return;
        if (item!.Category != ItemCategory.Class)
            item = Items?.Find(i => i.Category == ItemCategory.Class && i.Name == item.Name) ?? item;
        EquipItem(item.ID);
    }

    public void EquipUsableItem(InventoryItem? item)
    {
        if (item is null)
            return;
        EquipWithDiagnostics(item, item.ID, () =>
        {
            dynamic dynItem = new ExpandoObject();
            dynItem.ItemID = item.ID;
            dynItem.sDesc = item.Description;
            dynItem.sFile = item.FileLink;
            dynItem.sName = item.Name;
            Flash.CallGameFunction("world.equipUseableItem", dynItem);
        }, waitOutOfCombat: false); // potions and the like can be equipped in a fight
    }

    public bool ToBank(InventoryItem item)
    {
        if (!CanBank(item))
            return false;
        Send.Packet($"%xt%zm%bankFromInv%{Map.RoomID}%{item.ID}%{item.CharItemID}%");
        Wait.ForInventoryToBank(item.Name);
        return !((IScriptInventory)this).Contains(item.Name);
    }

    public bool EnsureToBank(string name)
    {
        if (!((IScriptInventory)this).TryGetItem(name, out InventoryItem? item))
            return false;
        if (!CanBank(item!))
            return false;
        int i = 0;
        while (!ToBank(item!) && !Manager.ShouldExit && Player.Playing && ++i < Options.MaximumTries)
            Thread.Sleep(Options.ActionDelay);

        return !((IScriptInventory)this).Contains(name);
    }

    public bool EnsureToBank(int id)
    {
        if (!((IScriptInventory)this).TryGetItem(id, out InventoryItem? item))
            return false;
        if (!CanBank(item!))
            return false;
        int i = 0;
        while (!ToBank(item!) && !Manager.ShouldExit && Player.Playing && ++i < Options.MaximumTries)
            Thread.Sleep(Options.ActionDelay);

        return !((IScriptInventory)this).Contains(id);
    }
}