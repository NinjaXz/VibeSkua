using CommunityToolkit.Mvvm.Messaging;
using Newtonsoft.Json.Linq;
using Skua.Core.Messaging;
using Skua.Core.Models;
using Skua.Core.Models.Items;
using System.Diagnostics;
using System.Globalization;

namespace Skua.Core.Scripts;

// The Game4000 client keeps the equipped class in two places that can each fall behind the server after a class
// change: the inventory flags (bEquip, what Skua reads) and the avatar model (objData.eqp.ar, only updated while the
// avatar's movie clip exists). A stale flag made scripts resend an equip the server had already applied until the game
// answered "Please slow down", then report "could not be equipped".
//
// Class checks therefore go by the server's own word: the last equipItem packet for this player's class slot, the last
// updateClass packet for this player, or the class flagged in the last inventory load, whichever came later. The server
// sometimes answers a class equip with updateClass alone (seen 2026-12-16 when the stop routine re-entered the house
// during the equip), and updateClass names the class rather than its ItemID, so the name is matched against the classes
// in the inventory, never other items (an armor can share a class's name). The client's state is never written; when it
// disagrees with the server, or an equip is not confirmed, the recent packets and the client's state go to the script
// log so the cause can be seen.
//
// Other items (weapons, armor, helms, capes, consumables) keep answering from the client's flag, but their equips are
// traced the same way: on 2026-12-16 every equip of every kind failed on all Army accounts at once, with no server
// class change for the failed classes, so the cause is not limited to the class slot.
public partial class ScriptInventory
{
    private const string ClassSlot = "ar";
    private const int MaxEquipTrace = 60;
    private const int MaxUnknownUidClasses = 200;
    private static readonly TimeSpan DivergenceGrace = TimeSpan.FromSeconds(2);

    // A statement from the server of which class a player has on.
    private sealed record ServerClass(int ItemId, DateTime At, string Source);

    private readonly object _classLock = new();
    // Last class statement per uid: equipItem packets come for every player on the map, the inventory load only for us.
    private readonly Dictionary<int, ServerClass> _equipPackets = new();
    private ServerClass? _inventoryLoadClass;
    // This player's last updateClass, by name: resolved to an ItemID on the script thread, where the inventory can be read.
    private (string Name, DateTime At)? _updateClass;
    // The last updateClass that named exactly one class: a later one that names none, or several, does not replace it,
    // as an ambiguous inventory load does not replace the last clear statement.
    private ServerClass? _resolvedUpdateClass;
    private readonly EquipTrace _equipTrace = new(MaxEquipTrace);
    // UtcNow ticks of the last "too soon after combat" warning (written on the Flash callback thread).
    private long _combatRefusedAtTicks;
    private string? _lastDivergence;
    // This player's uid, learned on the script thread (the packet handler must not call Flash). 0 until known.
    private volatile int _myUid;
    // Diagnostics only: the last item the server equipped on this player, per slot.
    private readonly Dictionary<string, ServerClass> _ownSlotPackets = new();

    private void RegisterClassEquipTracking()
    {
        IMessenger messenger = StrongReferenceMessenger.Default;
        messenger.Register<ScriptInventory, ExtensionPacketMessage, int>(this, (int)MessageChannels.GameEvents, (r, m) => r.OnClassPacket(m));
        messenger.Register<ScriptInventory, LoginMessage, int>(this, (int)MessageChannels.GameEvents, (r, _) => r.ResetClassTracking("login"));
        messenger.Register<ScriptInventory, LogoutMessage, int>(this, (int)MessageChannels.GameEvents, (r, _) => r.ResetClassTracking("logout"));
    }

    private void ResetClassTracking(string reason)
    {
        lock (_classLock)
        {
            _equipPackets.Clear();
            _ownSlotPackets.Clear();
            _inventoryLoadClass = null;
            _updateClass = null;
            _resolvedUpdateClass = null;
            _myUid = 0;
            _lastDivergence = null;
            TraceLocked($"reset {reason}");
        }
    }

    // Runs on the Flash callback thread: it must never throw and never call back into Flash.
    private void OnClassPacket(ExtensionPacketMessage message)
    {
        try
        {
            if (message.Packet is not JObject packet || packet["params"] is not JObject parameters)
                return;

            if (parameters["dataObj"] is JArray strPacket)
            {
                string? strCmd = strPacket.Count > 0 ? (string?)strPacket[0] : null;
                if (strCmd is "warning" or "server")
                {
                    string text = strPacket.ToString(Newtonsoft.Json.Formatting.None);
                    if (IsCombatRefusal(text))
                        Interlocked.Exchange(ref _combatRefusedAtTicks, DateTime.UtcNow.Ticks);
                    AddTrace($"pkt {strCmd} {Shorten(text)}");
                }
                return;
            }

            if ((string?)parameters["type"] != "json" || parameters["dataObj"] is not JObject data)
                return;

            string? cmd = (string?)data["cmd"];
            switch (cmd)
            {
                case "equipItem":
                case "unequipItem":
                {
                    int uid = ToInt(data["uid"]);
                    int itemId = ToInt(data["ItemID"]);
                    string? slot = (string?)data["strES"];
                    int me = _myUid;
                    bool own = me == 0 || uid == me;
                    lock (_classLock)
                    {
                        // Every player on the map sends these. Once this player's uid is known only its own is kept; before
                        // that the others are kept so this player's is not missed, within a bound.
                        if (cmd == "equipItem" && slot == ClassSlot && uid > 0 && itemId > 0 && (me == 0 || uid == me))
                        {
                            // A crowd of other players makes room by dropping the oldest statement, never all of them:
                            // this player's own, if recent, survives.
                            if (me == 0 && _equipPackets.Count >= MaxUnknownUidClasses && !_equipPackets.ContainsKey(uid))
                                _equipPackets.Remove(_equipPackets.MinBy(e => e.Value.At).Key);
                            _equipPackets[uid] = new ServerClass(itemId, DateTime.UtcNow, "equipItem");
                        }
                        if (own && uid == me && slot is not null)
                        {
                            if (cmd == "equipItem")
                                _ownSlotPackets[slot] = new ServerClass(itemId, DateTime.UtcNow, cmd);
                            else
                                _ownSlotPackets.Remove(slot);
                        }
                        // Before this player's uid is known only class-slot equips are traced (any of them may be this
                        // player's); other players' gear changes would crowd the trace out.
                        if (uid == me || (me == 0 && slot == ClassSlot))
                            TraceLocked($"pkt {cmd} uid={uid} ItemID={itemId} strES={slot} sType={(string?)data["sType"]}");
                    }
                    break;
                }

                case "updateClass":
                {
                    int uid = ToInt(data["uid"]);
                    int me = _myUid;
                    string? className = (string?)data["sClassName"];
                    lock (_classLock)
                    {
                        // Only kept once this player's uid is known: other players' updateClass packets share the room.
                        if (me != 0 && uid == me && !string.IsNullOrWhiteSpace(className))
                            _updateClass = (className, DateTime.UtcNow);
                        if (me == 0 || uid == me)
                            TraceLocked($"pkt updateClass uid={uid} sClassName={className}");
                    }
                    break;
                }

                case "loadInventoryBig":
                {
                    ServerClass? flagged = null;
                    int classCount = 0;
                    if (data["items"] is JArray items)
                    {
                        foreach (JToken token in items)
                        {
                            if (token is not JObject item || (string?)item["sES"] != ClassSlot || ToInt(item["bEquip"]) != 1)
                                continue;
                            classCount++;
                            flagged = new ServerClass(ToInt(item["ItemID"]), DateTime.UtcNow, "loadInventoryBig");
                        }
                    }
                    lock (_classLock)
                    {
                        // Only an unambiguous load says which class is on.
                        if (classCount == 1)
                            _inventoryLoadClass = flagged;
                        TraceLocked($"pkt loadInventoryBig flaggedClasses={classCount} ItemID={flagged?.ItemId}");
                    }
                    break;
                }

                case "retrieveInventory":
                case "initInventory":
                case "moveToArea":
                    AddTrace($"pkt {cmd}{(cmd == "moveToArea" ? " " + (string?)data["strMapName"] : string.Empty)}");
                    break;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[Equip] Could not read packet: {ex.Message}");
        }
    }

    // The newest server statement of this player's class, or null when none was seen this session.
    private ServerClass? LatestServerClass(List<InventoryItem>? items)
    {
        int uid = Player.ID;
        if (uid > 0)
            _myUid = uid;
        ServerClass? packet, load;
        (string Name, DateTime At)? update;
        lock (_classLock)
        {
            packet = uid > 0 && _equipPackets.TryGetValue(uid, out ServerClass? p) ? p : null;
            // The uid is known now: the other players' statements are no longer needed.
            if (uid > 0 && _equipPackets.Count > (packet is null ? 0 : 1))
            {
                _equipPackets.Clear();
                if (packet is not null)
                    _equipPackets[uid] = packet;
            }
            load = _inventoryLoadClass;
            update = _updateClass;
        }

        // updateClass names the class: it counts only when exactly one class in the inventory has that name.
        ServerClass? byName;
        lock (_classLock)
        {
            if (update is { } u && items is not null && (_resolvedUpdateClass is null || u.At > _resolvedUpdateClass.At))
            {
                List<InventoryItem> named = items.FindAll(i => i.Category == ItemCategory.Class && i.Name == u.Name);
                if (named.Count == 1)
                    _resolvedUpdateClass = new ServerClass(named[0].ID, u.At, "updateClass");
            }
            byName = _resolvedUpdateClass;
        }

        ServerClass? latest = null;
        foreach (ServerClass? candidate in new[] { packet, load, byName })
        {
            if (candidate is not null && (latest is null || candidate.At > latest.At))
                latest = candidate;
        }
        return latest;
    }

    // The equipped class from one inventory snapshot: the server's statement when it names a class in the inventory,
    // otherwise the client's flag. A disagreement between the two is logged once.
    private InventoryItem? EquippedClassIn(List<InventoryItem>? items)
    {
        if (items is null)
            return null;

        List<InventoryItem> flagged = items.FindAll(i => i.Category == ItemCategory.Class && i.Equipped);
        ServerClass? server = LatestServerClass(items);
        InventoryItem? confirmed = server is null ? null : items.Find(i => i.ID == server.ItemId && i.Category == ItemCategory.Class);
        if (confirmed is null)
            return flagged.Count > 0 ? flagged[0] : null;

        // The packet reaches Skua while the client is still handling it, so a fresh statement can briefly lead the flags.
        if ((flagged.Count != 1 || flagged[0].ID != confirmed.ID) && DateTime.UtcNow - server!.At > DivergenceGrace)
            ReportDivergence(confirmed, server!, flagged);
        return confirmed;
    }

    public InventoryItem? EquippedClass => EquippedClassIn(Items);

    public bool IsEquipped(int id) => IsEquippedIn(Items, i => i.ID == id);

    public bool IsEquipped(string name) => IsEquippedIn(Items, i => i.Name == name);

    private bool IsEquippedIn(List<InventoryItem>? items, Predicate<InventoryItem> match)
    {
        // A class that shares its name with another item is the one meant: it is checked against the server.
        InventoryItem? item = items?.Find(i => i.Category == ItemCategory.Class && match(i)) ?? items?.Find(match);
        if (item is null)
            return false;
        if (item.Category != ItemCategory.Class)
            return item.Equipped;
        return EquippedClassIn(items)?.ID == item.ID;
    }

    private void EquipClass(InventoryItem target)
    {
        List<InventoryItem>? items = Items;
        InventoryItem? current = EquippedClassIn(items);
        if (current?.ID == target.ID)
        {
            AddTrace($"skip {target.Name} ({target.ID}): already on, {DescribeFlags(items)}");
            return;
        }

        WaitOutOfCombat();
        Wait.ForActionCooldown(GameActions.EquipItem);
        string before = EquipStateJson(target.ID);
        AddTrace($"send {target.Name} ItemID={target.ID} CharItemID={target.CharItemID} from={current?.Name ?? "none"}");
        AddTrace($"state before {before}");

        bool equipped = SendAndConfirm(
            () =>
            {
                // The game sends nothing for an item its own flag says is on. The server has another class on (checked
                // above), so that flag is out of date: the request goes out as a packet.
                if (Items?.Find(i => i.ID == target.ID)?.Equipped == true)
                {
                    AddTrace($"client already flags {target.Name}: sending the packet directly");
                    Send.Packet($"%xt%zm%equipItem%{Map.RoomID}%{target.ID}%");
                    return;
                }
                dynamic request = new System.Dynamic.ExpandoObject();
                request.ItemID = target.ID;
                Flash.CallGameFunction("world.sendEquipItemRequest", request);
            },
            (poll, elapsedMs) =>
            {
                List<InventoryItem>? now = Items;
                bool on = IsEquippedIn(now, i => i.ID == target.ID);
                AddTrace($"poll {poll} +{elapsedMs}ms equipped={on} server={DescribeServer(now)} {DescribeFlags(now)}");
                return on;
            },
            out long elapsed);

        if (equipped)
        {
            Logger.DebugLog($"[Equip] {target.Name} equipped after {elapsed}ms.");
            return;
        }

        if (LeftUnconfirmedByStop(target.Name, elapsed))
            return;
        AddTrace($"state after {EquipStateJson(target.ID)}");
        DumpTrace($"{target.Name} (ItemID {target.ID}) not confirmed after {elapsed}ms" + (Player.Playing ? string.Empty : ", player not playing"));
    }

    // The server refuses every equip during a fight and for a moment after it ("You cannot do that too soon after
    // combat."). On 2026-12-17 the stop routine equipped mid-fight on six Army accounts at once: each equip was refused,
    // polled to its timeout and logged as failed, and the script's own retry only got through four seconds later.
    private static readonly TimeSpan CombatWaitLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CombatRefusalBackoff = TimeSpan.FromMilliseconds(1500);

    /// <summary>Whether a server warning is the game refusing an action because the player is (just) in combat.</summary>
    public static bool IsCombatRefusal(string? warning) =>
        warning?.Contains("too soon after combat", StringComparison.OrdinalIgnoreCase) == true;

    // Waits a few seconds for the fight to end; a fight that goes on (monsters that keep attacking) does not block the
    // equip for longer, it is sent anyway and the refusal handled as before.
    private void WaitOutOfCombat()
    {
        if (!Player.Playing || !Player.InCombat)
            return;
        Stopwatch watch = Stopwatch.StartNew();
        while (Player.Playing && Player.InCombat && watch.Elapsed < CombatWaitLimit)
            Thread.Sleep(100);
        AddTrace(Player.InCombat
            ? $"still in combat after {watch.ElapsedMilliseconds}ms, sending anyway"
            : $"waited {watch.ElapsedMilliseconds}ms for the fight to end");
    }

    // Sends the equip and polls until poll says it is on. A combat refusal for this send stops the polling at once:
    // after the fight the equip goes out one more time.
    // The stop routine of a script equips from another thread. On the script's own thread Flash gives no answers once
    // the script is stopping, so there is nothing to wait for.
    private bool CanConfirmWhileStopping => Manager.ShouldExit && Thread.CurrentThread.Name != "Script Thread";
    private static readonly TimeSpan StoppingConfirmLimit = TimeSpan.FromMilliseconds(1500);

    // An equip that could not be confirmed because the script was stopping is no failure worth the whole trace.
    private bool LeftUnconfirmedByStop(string name, long elapsedMs)
    {
        if (!Manager.ShouldExit)
            return false;
        Logger.DebugLog($"[Equip] {name} not confirmed after {elapsedMs}ms: the script was stopping.");
        return true;
    }

    private bool SendAndConfirm(Action send, Func<int, long, bool> poll, out long elapsedMs)
    {
        Stopwatch watch = Stopwatch.StartNew();
        int polls = 0;
        for (int attempt = 1; ; attempt++)
        {
            long sentAt = DateTime.UtcNow.Ticks;
            send();
            bool equipped = false, refused = false;
            Wait.ForTrue(() =>
            {
                if (!Player.Playing)
                    return true;
                equipped = poll(++polls, watch.ElapsedMilliseconds);
                refused = !equipped && Interlocked.Read(ref _combatRefusedAtTicks) >= sentAt;
                return equipped || refused;
            }, Wait.OverrideTimeout ? Wait.ItemActionTimeout : 10);

            // While the script is stopping that wait looks only once, before the server has answered.
            Stopwatch stopping = Stopwatch.StartNew();
            while (!equipped && !refused && CanConfirmWhileStopping && Player.Playing && stopping.Elapsed < StoppingConfirmLimit)
            {
                Thread.Sleep(100);
                equipped = poll(++polls, watch.ElapsedMilliseconds);
                refused = !equipped && Interlocked.Read(ref _combatRefusedAtTicks) >= sentAt;
            }

            if (equipped || !refused || attempt >= 2 || !Player.Playing)
            {
                elapsedMs = watch.ElapsedMilliseconds;
                return equipped;
            }

            AddTrace("refused as too soon after combat: sending again after the fight");
            WaitOutOfCombat();
            Thread.Sleep(CombatRefusalBackoff);
            Wait.ForActionCooldown(GameActions.EquipItem);
        }
    }

    private void ReportDivergence(InventoryItem confirmed, ServerClass server, List<InventoryItem> flagged)
    {
        string key = $"{confirmed.ID}|{string.Join(",", flagged.Select(f => f.ID))}";
        lock (_classLock)
        {
            if (key == _lastDivergence)
                return;
            _lastDivergence = key;
        }
        AddTrace($"state divergence {EquipStateJson(confirmed.ID)}");
        DumpTrace($"client flags disagree with the server: server says {confirmed.Name} ({confirmed.ID}, from {server.Source} at {server.At:HH:mm:ss.fff}), client flags {(flagged.Count == 0 ? "none" : string.Join(", ", flagged.Select(f => $"{f.Name} ({f.ID})")))}; using the server's");
    }

    // Any item but a class: the client's flag stays the answer. The attempt is traced and, when the flag never turns
    // on, logged with the client's state and the server's equip packets, as for classes.
    private void EquipWithDiagnostics(InventoryItem? target, int id, Action send, bool waitOutOfCombat = true)
    {
        int uid = Player.ID;
        if (uid > 0)
            _myUid = uid;

        if (waitOutOfCombat)
            WaitOutOfCombat();
        Wait.ForActionCooldown(GameActions.EquipItem);
        string name = target?.Name ?? "(not in inventory)";
        string? slot = target?.ItemGroup;
        AddTrace($"send {name} ItemID={id} CharItemID={target?.CharItemID} slot={slot} type={target?.CategoryString}");
        AddTrace($"state before {EquipStateJson(id)}");

        bool equipped = SendAndConfirm(
            send,
            (poll, elapsedMs) =>
            {
                InventoryItem? now = Items?.Find(i => i.ID == id);
                bool on = now?.Equipped == true;
                AddTrace($"poll {poll} +{elapsedMs}ms equipped={on} inInventory={now is not null} server={DescribeServerSlot(slot)}");
                return on;
            },
            out long elapsed);

        if (equipped)
        {
            Logger.DebugLog($"[Equip] {name} equipped after {elapsed}ms.");
            return;
        }

        if (LeftUnconfirmedByStop(name, elapsed))
            return;
        AddTrace($"state after {EquipStateJson(id)}");
        DumpTrace($"{name} (ItemID {id}, slot {slot ?? "?"}) not confirmed after {elapsed}ms" + (Player.Playing ? string.Empty : ", player not playing"));
    }

    private string DescribeServerSlot(string? slot)
    {
        if (slot is null)
            return "?";
        lock (_classLock)
            return _ownSlotPackets.TryGetValue(slot, out ServerClass? last) ? $"{last.ItemId}@{last.At:HH:mm:ss.fff}" : "none";
    }

    private string EquipStateJson(int targetId)
    {
        try
        {
            string? state = Flash.Call<string>("equipState", targetId);
            return $"{CompactEquipState(state, targetId)} mapLoaded={Flash.IsWorldLoaded}";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"(unavailable: {ex.Message})";
        }
    }

    private string DescribeServer(List<InventoryItem>? items)
    {
        ServerClass? server = LatestServerClass(items);
        return server is null ? "none" : $"{server.ItemId}@{server.Source}";
    }

    private static string DescribeFlags(List<InventoryItem>? items)
    {
        if (items is null)
            return "flags=(no inventory)";
        List<InventoryItem> flagged = items.FindAll(i => i.Category == ItemCategory.Class && i.Equipped);
        return $"flags=[{string.Join(",", flagged.Select(f => $"{f.Name}:{f.ID}"))}]";
    }

    private void AddTrace(string line)
    {
        lock (_classLock)
            TraceLocked(line);
    }

    private void TraceLocked(string line) => _equipTrace.Add(DateTime.Now, line);

    private void DumpTrace(string headline)
    {
        string[] lines;
        lock (_classLock)
            lines = _equipTrace.Lines();
        Logger.ScriptLog($"[Equip] {AsText(headline)}. Recent equip events:");
        foreach (string line in lines)
            Logger.ScriptLog($"[Equip]   {AsText(line)}");
    }

    // The trace quotes what the server sent (warnings, item names). Script logs are also shown on the remote dashboard,
    // so angle brackets are swapped for look-alikes: server text can never become markup there.
    private static string AsText(string text) => text.Replace('<', '\u2039').Replace('>', '\u203A');

    private static int ToInt(JToken? token)
    {
        if (token is null)
            return 0;
        return token.Type switch
        {
            JTokenType.Integer => token.Value<int>(),
            JTokenType.Float => (int)token.Value<double>(),
            JTokenType.Boolean => token.Value<bool>() ? 1 : 0,
            JTokenType.String => int.TryParse((string?)token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0,
            _ => 0
        };
    }

    private static string Shorten(string text) => text.Length <= 200 ? text : text[..200] + "...";

    private const int MaxEquipStateLength = 1200;

    /// <summary>
    /// The client's equip state for the log without the list of every owned class (thousands of characters per line on
    /// 2026-12-17): only the classes that are flagged on or are the target stay, with the count of the others.
    /// </summary>
    public static string CompactEquipState(string? state, int targetId)
    {
        if (string.IsNullOrWhiteSpace(state))
            return state ?? string.Empty;
        try
        {
            if (JToken.Parse(state) is JObject json && json["classes"] is JArray classes)
            {
                JArray kept = new(classes.OfType<JObject>().Where(c => ToInt(c["bEquip"]) == 1 || ToInt(c["id"]) == targetId));
                json["classes"] = kept;
                json["classesOmitted"] = classes.Count - kept.Count;
                state = json.ToString(Newtonsoft.Json.Formatting.None);
            }
        }
        catch (Newtonsoft.Json.JsonException)
        {
            // Not JSON: logged as it came, only cut to length.
        }
        return state.Length <= MaxEquipStateLength ? state : state[..MaxEquipStateLength] + "...";
    }
}

/// <summary>
/// The recent equip events, oldest first, at most <c>capacity</c> entries. A line equal to the one before it is
/// counted instead of added: a server repeating the same warning every second filled the whole trace on 2026-12-17
/// (229 lines of "Item already in your Bank.") and pushed out the events that explain the failure.
/// </summary>
public sealed class EquipTrace(int capacity)
{
    private sealed class Entry(DateTime first, string text)
    {
        public DateTime First { get; } = first;
        public DateTime Last { get; set; } = first;
        public string Text { get; } = text;
        public int Count { get; set; } = 1;
    }

    private readonly LinkedList<Entry> _entries = new();

    public int Count => _entries.Count;

    public void Add(DateTime at, string text)
    {
        if (_entries.Last?.Value is { } last && last.Text == text)
        {
            last.Count++;
            last.Last = at;
            return;
        }
        _entries.AddLast(new Entry(at, text));
        while (_entries.Count > capacity)
            _entries.RemoveFirst();
    }

    public string[] Lines() => _entries
        .Select(e => e.Count == 1
            ? $"{e.First:HH:mm:ss.fff} {e.Text}"
            : $"{e.First:HH:mm:ss.fff} {e.Text} (x{e.Count}, last {e.Last:HH:mm:ss.fff})")
        .ToArray();
}
