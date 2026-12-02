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

    // Game4000 can leave bEquip on the class slot stale: its equipItem handler updates objData.eqp (the model) but
    // skips the inventory flag in some states. eqp.ar and strClassName come straight from the server's equipItem and
    // updateClass packets, so they are the truth; this copies them onto the class items' bEquip.
    // Only the class slot: other slots can keep an eqp entry after an unequip that does not unload the model.
    // Returns whether any flag changed.
    public static function syncClassEquip():String {
        try {
            var avatar:* = Main.instance.game.world.myAvatar;
            if (avatar == null || avatar.items == null || avatar.objData == null) {
                return "false";
            }
            var target:Object = null;
            var item:Object;
            var eqp:* = avatar.objData.eqp;
            if (eqp != null && eqp.ar != null && eqp.ar.ItemID != null) {
                for each (item in avatar.items) {
                    if (item != null && item.sES == "ar" && int(item.ItemID) == int(eqp.ar.ItemID)) {
                        target = item;
                        break;
                    }
                }
            }
            if (target == null && avatar.objData.strClassName != null) {
                var className:String = String(avatar.objData.strClassName).toLowerCase();
                for each (item in avatar.items) {
                    if (item != null && item.sES == "ar" && String(item.sName).toLowerCase() == className) {
                        target = item;
                        break;
                    }
                }
            }
            if (target == null) {
                return "false";
            }
            var changed:Boolean = false;
            for each (item in avatar.items) {
                if (item == null || item.sES != "ar") {
                    continue;
                }
                var wanted:int = item == target ? 1 : 0;
                if (int(item.bEquip) != wanted) {
                    item.bEquip = wanted;
                    changed = true;
                }
            }
            return changed.toString();
        } catch (e:Error) {
        }
        return "false";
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
}
}
