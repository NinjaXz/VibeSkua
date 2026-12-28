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

    [ObjectBinding("world.myAvatar.items", Default = "new()")]
    private List<InventoryItem> _items;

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