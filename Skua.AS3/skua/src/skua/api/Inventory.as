package skua.api {

import skua.Main;

public class Inventory {

    private static function categories():* {
        var domain:* = Main.instance.game.loaderInfo.applicationDomain;
        return domain.hasDefinition("InvCat") ? domain.getDefinition("InvCat") : null;
    }

    public static function hasInventoryCategories():String {
        return (categories() != null).toString();
    }

    public static function inventoryBagUsedSlots():int {
        var cat:* = categories();
        var items:Array = Main.instance.game.world.myAvatar.items;
        return cat == null ? items.length : cat.countBag(items);
    }

    public static function inventoryMiscSlots():int {
        var cat:* = categories();
        return cat == null ? 0 : cat.MISC_SLOTS;
    }

    public static function inventoryMiscUsedSlots():int {
        var cat:* = categories();
        return cat == null ? 0 : cat.countMisc(Main.instance.game.world.myAvatar.items);
    }

    public static function isFavoriteItem(itemID:int):String {
        var domain:* = Main.instance.game.loaderInfo.applicationDomain;
        if (domain == null || !domain.hasDefinition("liteAssets.draw.FavStore")) {
            return false.toString();
        }
        var store:* = domain.getDefinition("liteAssets.draw.FavStore");
        return Boolean(store.has(itemID)).toString();
    }

    public static function inventoryPool(itemJson:String):String {
        var cat:* = categories();
        return cat == null ? "bag" : cat.poolOf(JSON.parse(itemJson));
    }

    // Quantity is the amount purchased, rather than the desired final stack.
    public static function inventoryHasSpaceFor(itemJson:String, quantity:int = 1, purchase:Boolean = false, outgoingJson:String = null):String {
        var world:* = Main.instance.game.world;
        var item:Object = JSON.parse(itemJson);
        var cat:* = categories();
        var owned:*;
        if (cat == null) {
            for each (owned in world.myAvatar.items) {
                if (int(owned.ItemID) == int(item.ItemID) && int(owned.iQty) < int(owned.iStk)) return "true";
            }
            return (outgoingJson != null || world.myAvatar.items.length < int(world.myAvatar.objData.iBagSlots)).toString();
        }
        if (cat.isHouse(item)) {
            return (world.myAvatar.houseitems.length < int(world.myAvatar.objData.iHouseSlots)).toString();
        }
        var freed:int = purchase ? cat.freedBy(world.myAvatar.items, item, quantity) : 0;
        if (outgoingJson != null && cat.poolOf(JSON.parse(outgoingJson)) == cat.poolOf(item)) freed++;
        return (!cat.isFullFor(world.myAvatar.items, item, int(world.myAvatar.objData.iBagSlots), freed)).toString();
    }

    // Read-only snapshot of every place the client keeps what is equipped (inventory flags, avatar model, class name),
    // of the item being equipped and of the avatar's load state, for the equip diagnostics. Changes nothing.
    public static function equipState(targetId:int = 0):String {
        var state:Object = {};
        try {
            var world:* = Main.instance.game.world;
            var avatar:* = world.myAvatar;
            state.avatar = avatar != null;
            if (avatar == null) {
                return JSON.stringify(state);
            }
            var classes:Array = [];
            var equipped:Array = [];
            var targets:Array = [];
            if (avatar.items != null) {
                for each (var item:* in avatar.items) {
                    if (item == null) {
                        continue;
                    }
                    var entry:Object = {name: String(item.sName), id: int(item.ItemID), charId: int(item.CharItemID), slot: String(item.sES), bEquip: int(item.bEquip)};
                    if (item.sES == "ar") {
                        classes.push(entry);
                    } else if (int(item.bEquip) == 1) {
                        equipped.push(entry);
                    }
                    if (targetId > 0 && int(item.ItemID) == targetId) {
                        targets.push(entry);
                    }
                }
            }
            state.classes = classes;
            state.equipped = equipped;
            state.target = targets;
            state.itemCount = avatar.items == null ? -1 : int(avatar.items.length);
            var objData:* = avatar.objData;
            state.objData = objData != null;
            if (objData != null) {
                state.strClassName = objData.strClassName == null ? null : String(objData.strClassName);
                var eqp:* = objData.eqp;
                if (eqp != null) {
                    var model:Object = {};
                    for (var slot:String in eqp) {
                        var worn:* = eqp[slot];
                        model[slot] = worn == null || worn.ItemID == null ? null : int(worn.ItemID);
                    }
                    state.eqp = model;
                }
            }
            state.uid = field(avatar, "uid");
            state.pMC = field(avatar, "pMC") != null;
            state.invLoaded = field(avatar, "invLoaded");
            state.firstLoad = field(avatar, "firstLoad");
            state.isMyAvatar = field(avatar, "isMyAvatar");
            var avatars:* = field(world, "avatars");
            if (avatars != null && state.uid != null) {
                state.sameAvatarObject = avatars[state.uid] === avatar;
            }
            var lock:* = field(world, "lock");
            if (lock != null && lock.equipItem != null) {
                state.equipLock = {ts: lock.equipItem.ts, cd: lock.equipItem.cd};
            }
        } catch (e:Error) {
            state.error = e.message;
        }
        return JSON.stringify(state);
    }

    // A property some client builds may not have: reading a missing one on a sealed class throws.
    private static function field(obj:*, name:String):* {
        try {
            return obj[name];
        } catch (e:Error) {
        }
        return null;
    }
}
}
