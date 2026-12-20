using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Skua.Core.Interfaces;
using Skua.Core.Models.Auras;
using Skua.Core.Models.Monsters;

namespace Skua.Plugin.AuraTracker;

/// <summary>
/// Reads the auras on you or your target using only callbacks the stock client already has, so the
/// tracker needs no change to skua.swf:
/// <list type="bullet">
/// <item>GetAuraSnapshots gives the HUD records (stacks, icon link, time left in the game's own clock).</item>
/// <item>selectArrayObjects over dataLeaf.auras gives the cast records. AQW keeps one per aura name per
/// caster (World.updateAuraData matches nam, casterType and casterId) and never moves a record's ts on a
/// re-cast, only dur and val, so a change in either is taken as a re-cast at that moment.</item>
/// <item>The "pext" packet stream names the caster when the game's own record has none: the aura
/// packet's cInf, or the skill animation that hit the same target in the same combat packet.</item>
/// </list>
/// </summary>
internal sealed class GameAuraReader : IDisposable
{
    private const string SelfLeaf = "world.myAvatar.dataLeaf";
    private const string TargetLeaf = "world.myAvatar.target.dataLeaf";
    private const int NameCacheMs = 3000;
    private static readonly string[] RecordFields = { "nam", "casterType", "casterId", "ts", "dur", "val", "e" };

    private readonly IFlashUtil _flash;
    private readonly IScriptInterface _bot;
    private readonly object _gate = new();
    // "m:3|Decay" -> the caster ("p:123") the packets named, and how ("packet" or "skill").
    private readonly Dictionary<string, (string Caster, string Via)> _watched = new(StringComparer.Ordinal);
    // "m:3|Decay|p|123" -> the record's last dur and val, and when they last changed (Unix ms).
    private readonly Dictionary<string, (double Dur, double Val, double At)> _recasts = new(StringComparer.Ordinal);
    private readonly Dictionary<long, (string Name, string Class, long ReadAt)> _players = new();
    // "m:3|Decay|p|123" -> when an aura packet last showed this caster applying it (Unix ms). The game's
    // record doesn't move on a re-cast that leaves dur and val alone; the packet still arrives.
    private readonly Dictionary<string, double> _applied = new(StringComparer.Ordinal);
    private Dictionary<int, string> _monsters = new();
    private long _monstersReadAt;
    // Goes up on every room change: a monster list read in the old room is not kept.
    private int _room;

    public GameAuraReader(IFlashUtil flash, IScriptInterface bot)
    {
        _flash = flash;
        _bot = bot;
        _flash.FlashCall += OnFlashCall;
    }

    public void Dispose() => _flash.FlashCall -= OnFlashCall;

    /// <summary>
    /// The auras on the subject, or null when the game gave no readable answer. Logged out, or no target,
    /// is a valid empty read.
    /// </summary>
    public AuraTrackerSnapshot? Read(SubjectType subject)
    {
        AuraTrackerSnapshot snap = new();
        if (_flash.IsNull("world.myAvatar"))
            return snap;

        string leaf = subject == SubjectType.Self ? SelfLeaf : TargetLeaf;
        // An unanswered read is a failed one (the last auras stay up); an answered "null" is no target.
        if (!TryLong(SelfLeaf + ".entID", out long? myId) || !TrySubject(leaf, out long? mapId, out string? subjectKey))
            return null;
        snap.MyId = myId;
        if (subjectKey is null)
            return subject == SubjectType.Self ? null : snap;
        snap.SubjectKey = subjectKey;

        if (subject == SubjectType.Target)
        {
            snap.Target = new AuraTrackerTarget
            {
                Name = mapId is not null
                    ? Text("world.myAvatar.target.objData.strMonName")
                    : Text("world.myAvatar.target.objData.strUsername"),
                MapId = mapId,
                IsPlayer = mapId is null
            };
        }

        string? raw = _flash.Call("GetAuraSnapshots", subject.ToString());
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        List<AuraSnapshot>? hud;
        try
        {
            hud = JsonConvert.DeserializeObject<List<AuraSnapshot>>(raw);
        }
        catch (JsonException)
        {
            return null;
        }
        if (hud is null || hud.Count == 0)
            return snap;

        double wall = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Dictionary<string, List<AuraCaster>> casters = new(StringComparer.Ordinal);
        Dictionary<string, (double Ts, double Dur, double Val)> latest = new(StringComparer.Ordinal);
        // The latest end among every caster's record of the aura: one caster's copy can outlast another's.
        Dictionary<string, double> ends = new(StringComparer.Ordinal);
        List<CastRecord>? records = ReadRecords(leaf);
        // The answers above came from separate calls: if the subject changed between them (a new target),
        // they don't belong together, and the next read starts clean.
        if (records is null || !TrySubject(leaf, out _, out string? subjectAfter) || subjectAfter != subjectKey)
            return null;
        foreach (CastRecord rec in records)
        {
            double ts = CastTime(subjectKey, rec, wall);
            if (!latest.TryGetValue(rec.Name, out var seen) || ts > seen.Ts)
                latest[rec.Name] = (ts, rec.Duration, rec.Value);
            if (ts > 0 && rec.Duration > 0)
                ends[rec.Name] = Math.Max(ends.TryGetValue(rec.Name, out double end) ? end : 0, ts + rec.Duration * 1000);
            if (rec.CasterType is not ("p" or "m") || rec.CasterId is null)
                continue;
            if (!casters.TryGetValue(rec.Name, out List<AuraCaster>? list))
                casters[rec.Name] = list = new List<AuraCaster>();
            AuraCaster? found = list.FirstOrDefault(c => c.Type == rec.CasterType && c.Id == rec.CasterId);
            if (found is null)
                list.Add(Describe(rec.CasterType, rec.CasterId.Value, ts, myId));
            else if (ts > found.Timestamp)
                found.Timestamp = ts;
        }

        for (int i = 0; i < hud.Count; i++)
        {
            AuraSnapshot h = hud[i];
            if (string.IsNullOrWhiteSpace(h.Name))
                continue;
            bool hasCast = latest.TryGetValue(h.Name, out var last);
            // A stack that falls off moves only the HUD timer, and a monster's re-cast aura keeps its old
            // HUD timer: the later of the two readings is the one that holds.
            bool hudTimed = h.RemainingTime > 0;
            bool castTimed = ends.TryGetValue(h.Name, out double castEnd);
            double fromCast = castTimed ? (castEnd - wall) / 1000 : 0;
            double remaining = hudTimed && castTimed ? Math.Max(h.RemainingTime, fromCast) : hudTimed ? h.RemainingTime : fromCast;
            double duration = h.Duration > 0 ? h.Duration : hasCast ? last.Dur : 0;

            if (!casters.TryGetValue(h.Name, out List<AuraCaster>? by))
                by = new List<AuraCaster>();
            // The game's record has no caster (its cInf named no one it knew): take the one the aura
            // packet itself, or the skill that hit in the same packet, named.
            if (by.Count == 0 && Watched(subjectKey + "|" + h.Name) is { } hit)
            {
                string[] parts = hit.Caster.Split(':');
                if (parts.Length == 2 && long.TryParse(parts[1], out long id))
                {
                    AuraCaster sniffed = Describe(parts[0], id, 0, myId);
                    sniffed.Via = hit.Via;
                    by.Add(sniffed);
                }
            }
            by.Sort((x, y) => y.Timestamp.CompareTo(x.Timestamp));

            snap.Auras.Add(new AuraTrackerRecord
            {
                Name = h.Name,
                Stacks = Math.Max(1, h.Stacks > 0 ? h.Stacks : hasCast ? (int)last.Val : 1),
                Duration = duration,
                Remaining = remaining,
                // No timer from either source and no duration: it lasts until removed.
                Persist = h.Persistent || (!hudTimed && !castTimed && duration <= 0),
                Icon = h.Icon ?? string.Empty,
                Description = h.Description ?? string.Empty,
                Sequence = i,
                Casters = by
            });
        }
        return snap;
    }

    private sealed record CastRecord(string Name, string? CasterType, long? CasterId, double Timestamp, double Duration, double Value);

    // dataLeaf.auras, one field at a time: a whole record can't be serialized (its cLeaf points back at
    // the leaf). The columns come from separate calls, so the names are read again at the end: if the
    // array changed in between (other names, another order or length), the read is dropped (null) and
    // the next poll reads it whole.
    private List<CastRecord>? ReadRecords(string leaf)
    {
        List<CastRecord> records = new();
        JArray?[] columns = new JArray?[RecordFields.Length];
        string? names = null;
        for (int f = 0; f < RecordFields.Length; f++)
        {
            string? raw = _flash.Call("selectArrayObjects", leaf + ".auras", RecordFields[f]);
            if (f == 0)
                names = raw;
            columns[f] = Array(raw);
            // No array at all (the leaf has none yet) is a valid empty read.
            if (columns[f] is null)
                return f == 0 ? records : null;
            if (columns[f]!.Count != columns[0]!.Count)
                return null;
        }
        if (_flash.Call("selectArrayObjects", leaf + ".auras", RecordFields[0]) != names)
            return null;
        for (int i = 0; i < columns[0]!.Count; i++)
        {
            string name = columns[0]![i].Type == JTokenType.String ? (string)columns[0]![i]! : string.Empty;
            if (name.Length == 0 || Number(columns[6]![i]) == 1)
                continue;
            string? type = columns[1]![i].Type == JTokenType.String ? (string)columns[1]![i]! : null;
            double id = Number(columns[2]![i], double.NaN);
            records.Add(new CastRecord(name, type, double.IsNaN(id) ? null : (long)id,
                Number(columns[3]![i]), Number(columns[4]![i]), Number(columns[5]![i], 1)));
        }
        return records;
    }

    // When this caster last applied the aura: the record's ts, the last aura packet that showed the
    // caster applying it, or the last time its dur or val changed.
    private double CastTime(string subjectKey, CastRecord rec, double wall)
    {
        string key = subjectKey + "|" + rec.Name + "|" + rec.CasterType + "|" + rec.CasterId;
        lock (_gate)
        {
            if (_recasts.Count > 2000)
                _recasts.Clear();
            if (!_recasts.TryGetValue(key, out var seen))
            {
                _recasts[key] = (rec.Duration, rec.Value, rec.Timestamp);
                return _applied.TryGetValue(key, out double first) ? Math.Max(rec.Timestamp, first) : rec.Timestamp;
            }
            // An older ts than the one kept means a new record under the same name and caster.
            if (rec.Timestamp > seen.At)
                seen = (rec.Duration, rec.Value, rec.Timestamp);
            else if (seen.Dur != rec.Duration || seen.Val != rec.Value)
                seen = (rec.Duration, rec.Value, wall);
            _recasts[key] = seen;
            double at = Math.Max(rec.Timestamp, seen.At);
            return _applied.TryGetValue(key, out double packet) ? Math.Max(at, packet) : at;
        }
    }

    private AuraCaster Describe(string type, long id, double ts, long? myId)
    {
        AuraCaster caster = new() { Type = type, Id = id, Timestamp = ts };
        long now = Environment.TickCount64;
        if (type == "p")
        {
            caster.IsMe = myId == id;
            (string Name, string Class, long ReadAt) known;
            bool cached;
            lock (_gate)
                cached = _players.TryGetValue(id, out known) && now - known.ReadAt < NameCacheMs;
            if (!cached)
            {
                // World.avatars is keyed by entID; pnm is the lower-case name every avatar has.
                string name = Text($"world.avatars.{id}.objData.strUsername");
                if (name.Length == 0)
                    name = Text($"world.avatars.{id}.pnm");
                known = (name, Text($"world.avatars.{id}.objData.strClassName"), now);
                lock (_gate)
                {
                    if (_players.Count > 500)
                        _players.Clear();
                    _players[id] = known;
                }
            }
            caster.Name = known.Name;
            caster.ClassName = known.Class;
        }
        else
        {
            Dictionary<int, string> monsters;
            bool fresh;
            int room;
            lock (_gate)
            {
                monsters = _monsters;
                fresh = now - _monstersReadAt <= NameCacheMs && monsters.ContainsKey((int)id);
                room = _room;
            }
            if (!fresh)
            {
                try
                {
                    monsters = new Dictionary<int, string>();
                    foreach (Monster m in _bot.Monsters.MapMonsters)
                        monsters[m.MapID] = m.Name ?? string.Empty;
                }
                catch (Exception)
                {
                    monsters = new Dictionary<int, string>();
                }
                // A room change while this list was being read: it is the old room's, use it for nothing.
                lock (_gate)
                {
                    if (room == _room)
                    {
                        _monsters = monsters;
                        _monstersReadAt = now;
                    }
                    else
                        monsters = new Dictionary<int, string>();
                }
            }
            caster.Name = monsters.TryGetValue((int)id, out string? monster) ? monster : string.Empty;
        }
        return caster;
    }

    private (string Caster, string Via)? Watched(string key)
    {
        lock (_gate)
            return _watched.TryGetValue(key, out var hit) ? hit : null;
    }

    // Every server packet comes through here on Flash's thread: only aura and room packets are parsed.
    private void OnFlashCall(string function, params object[] args)
    {
        if (function != "pext" || args.Length == 0 || args[0] is not string text)
            return;
        if (!text.Contains("\"aura", StringComparison.Ordinal) && !text.Contains("moveToArea", StringComparison.Ordinal))
            return;
        try
        {
            if (JObject.Parse(text)["params"]?["dataObj"] is not JObject data || data["cmd"]?.Type != JTokenType.String)
                return;
            string cmd = (string)data["cmd"]!;
            // A new room reuses the monsters' map ids: nothing kept from the last one applies.
            if (cmd == "moveToArea")
            {
                lock (_gate)
                {
                    _watched.Clear();
                    _recasts.Clear();
                    _applied.Clear();
                    _monsters = new Dictionary<int, string>();
                    _monstersReadAt = 0;
                    _room++;
                }
                return;
            }
            IEnumerable<JToken> entries;
            if (cmd == "ct" && data["a"] is JArray list)
                entries = list;
            else if (cmd.StartsWith("aura", StringComparison.Ordinal))
                entries = new JToken[] { data };
            else
                return;

            Dictionary<string, string> byAnim = new(StringComparer.Ordinal);
            if (data["anims"] is JArray anims)
            {
                foreach (JToken anim in anims)
                {
                    string caster = Plain(anim["cInf"]), targets = Plain(anim["tInf"]);
                    if (caster.Length == 0 || targets.Length == 0)
                        continue;
                    // Two casters hitting one target in the same packet: which of them applied a
                    // caster-less aura can't be told, so it stays unnamed.
                    foreach (string target in targets.Split(','))
                        byAnim[target] = byAnim.TryGetValue(target, out string? other) && other != caster ? string.Empty : caster;
                }
            }

            double wall = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (_gate)
            {
                if (_applied.Count > 2000)
                    _applied.Clear();
                foreach (JToken entry in entries)
                {
                    string target = Plain(entry["tInf"]), entryCmd = Plain(entry["cmd"]);
                    if (target.Length == 0 || entry["auras"] is not JArray auras)
                        continue;
                    string caster = Plain(entry["cInf"]);
                    string via = caster.Length > 0 ? "packet" : "skill";
                    if (caster.Length == 0)
                        byAnim.TryGetValue(target, out caster!);
                    caster ??= string.Empty;
                    foreach (JToken aura in auras)
                    {
                        string name = Plain(aura["nam"]);
                        if (name.Length == 0)
                            continue;
                        // A new application with no caster, or the aura ending, drops what was kept: an
                        // old caster must not be shown for a later application.
                        if (entryCmd.StartsWith("aura+", StringComparison.Ordinal) && caster.Length > 0)
                        {
                            _watched[target + "|" + name] = (caster, via);
                            // Only a caster the aura packet itself names counts as an application time.
                            if (via == "packet")
                                _applied[target + "|" + name + "|" + caster.Replace(':', '|')] = wall;
                        }
                        else if (entryCmd.StartsWith("aura+", StringComparison.Ordinal) || entryCmd.StartsWith("aura-", StringComparison.Ordinal))
                            _watched.Remove(target + "|" + name);
                    }
                }
            }
        }
        catch (Exception)
        {
            // A packet shaped differently than expected names no caster.
        }
    }

    private static string Plain(JToken? token) =>
        token is null || token.Type is JTokenType.Null or JTokenType.Undefined or JTokenType.Object or JTokenType.Array
            ? string.Empty
            : token.ToString();

    private static double Number(JToken token, double fallback = 0) =>
        token.Type is JTokenType.Integer or JTokenType.Float ? (double)token
        : token.Type == JTokenType.String && double.TryParse((string)token!, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed) ? parsed
        : fallback;

    private static JArray? Array(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JToken.Parse(json) as JArray;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private JToken? Token(string path)
    {
        string? json = _flash.GetGameObject(path);
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JToken.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // False when the game gave no answer; true with a null value when it answered null.
    private bool TryLong(string path, out long? value)
    {
        value = null;
        JToken? token = Token(path);
        if (token is null)
            return false;
        double number = Number(token, double.NaN);
        if (!double.IsNaN(number))
            value = (long)number;
        return true;
    }

    // Who the leaf belongs to: "m:<MonMapID>" or "p:<entID>", null when there is none (no target).
    private bool TrySubject(string leaf, out long? mapId, out string? key)
    {
        key = null;
        if (!TryLong(leaf + ".MonMapID", out mapId))
            return false;
        if (mapId is not null)
        {
            key = "m:" + mapId;
            return true;
        }
        if (!TryLong(leaf + ".entID", out long? entId))
            return false;
        if (entId is not null)
            key = "p:" + entId;
        return true;
    }

    private string Text(string path) => Plain(Token(path));
}
