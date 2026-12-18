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
    private const int ItemsReadRetries = 3;
    private const int ItemsReadRetryDelayMs = 150;

    public List<InventoryItem> Items
    {
        get
        {
            List<InventoryItem>? items = ReadItems(out string? failure);
            for (int retry = 1; items is null && retry <= ItemsReadRetries; retry++)
            {
                LogItemsReadFailure($"Inventory read failed ({failure}); reading again ({retry}/{ItemsReadRetries}).");
                Thread.Sleep(ItemsReadRetryDelayMs);
                items = ReadItems(out failure);
            }
            if (items is null)
                LogItemsReadFailure($"Inventory read failed ({failure}) after {ItemsReadRetries} retries; treating it as empty.");
            return items ?? new();
        }
    }

    // At most one line every few seconds, so a failure that keeps happening doesn't flood the debug log.
    private long _lastItemsFailureLog;

    private void LogItemsReadFailure(string message)
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastItemsFailureLog);
        if (now - last < 5000 || Interlocked.CompareExchange(ref _lastItemsFailureLog, now, last) != last)
            return;
        Logger.DebugLog(message);
    }

    // The items, or null when the read failed while the game holds items. A game with no items yet (logging in) gives
    // an empty list, not a failure.
    private List<InventoryItem>? ReadItems(out string? failure)
    {
        failure = null;
        string? json;
        try
        {
            json = Flash.GetGameObject("world.myAvatar.items");
            if (!string.IsNullOrWhiteSpace(json) && json != "null" && json != "undefined")
                return JsonConvert.DeserializeObject<List<InventoryItem>>(json) ?? new();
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

        // Nothing came back: either the game has no items yet, or the call itself failed.
        try
        {
            if (Player.LoggedIn && Flash.GetGameObject<int>("world.myAvatar.items.length") > 0)
            {
                failure = "the game holds items but the read returned none";
                return null;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Can't tell: keep the empty list, as before.
        }
        return new();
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

        EquipWithDiagnostics(owned, id, () =>
        {
            dynamic item = new ExpandoObject();
            item.ItemID = id;
            Flash.CallGameFunction("world.sendEquipItemRequest", item);
        });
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
        });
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