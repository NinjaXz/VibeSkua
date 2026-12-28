using System.Collections.Concurrent;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.Messaging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Skua.Core.Interfaces;
using Skua.Core.Messaging;
using Skua.Core.Scripts;

namespace Skua.Tests;

// The maintainers' re-review of #86: the equipped class under packet order, switches, disconnects and reloads.
// Packets go through the same messenger the game's packets use; the client's own flag is the game's bEquip.
[Collection(nameof(ClassStateTests))] // the packets go to every inventory registered on the messenger
public class ClassStateTests : IDisposable
{
    private const int Me = 7, Other = 8;
    private const int Alpha = 101, Beta = 102, Gamma = 103;

    private sealed class ClassFlash : IFlashUtil
    {
        public volatile int FlaggedId = Alpha; // the client's own flag
        public readonly ConcurrentQueue<int> Requests = new(); // what the scripts asked the game to equip
        public int ArmorNamedBeta; // an armor that shares a class's name, when not 0

        public event FlashCallHandler? FlashCall { add { } remove { } }
        public void InitializeFlash() { }
        public string? Call(string function, params object[] args) => (string?)Call(function, typeof(string), args);
        public T? Call<T>(string function, params object[] args) => (T?)Call(function, typeof(T), args);

        public object? Call(string function, Type type, params object[] args)
        {
            if (function == "getGameObject" && args.Length > 0 && (string)args[0] == "world.myAvatar.items")
            {
                List<object> items = new()
                {
                    Item(Alpha, "Alpha"), Item(Beta, "Beta"), Item(Gamma, "Gamma"),
                };
                if (ArmorNamedBeta != 0)
                    items.Insert(0, new { ItemID = ArmorNamedBeta, sName = "Beta", sType = "Armor", sES = "co", bEquip = 0, CharItemID = 99, iQty = 1 });
                return JsonConvert.SerializeObject(items);
            }
            if (function == "callGameFunction" && args.Length > 1 && (string)args[0] == "world.sendEquipItemRequest")
                Requests.Enqueue((int)((IDictionary<string, object?>)args[1])["ItemID"]!);
            return type == typeof(bool) ? false : null;
        }

        private object Item(int id, string name) =>
            new { ItemID = id, sName = name, sType = "Class", sES = "ar", bEquip = FlaggedId == id ? 1 : 0, CharItemID = id * 10, iQty = 1 };

        public object FromFlashXml(XElement el) => el;
        public IFlashObject<T> CreateFlashObject<T>(string path) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private readonly ClassFlash _flash = new();
    private int _uid = Me;
    private readonly ConcurrentQueue<string> _log = new();
    private readonly ConcurrentQueue<string> _packets = new();
    private readonly ScriptInventory _inventory;

    public ClassStateTests()
    {
        IScriptPlayer player = Stub.Of<IScriptPlayer>(s => s.Set("Playing", _ => true).Set("LoggedIn", _ => true).Set("ID", _ => _uid));
        ILogService logger = Stub.Of<ILogService>(s => s.Set("ScriptLog", args => { _log.Enqueue((string)args![0]!); return null; }));
        IScriptSend send = Stub.Of<IScriptSend>(s => s.Set("Packet", args => { _packets.Enqueue((string)args![0]!); OnPacket?.Invoke(); return null; }));
        IScriptWait wait = Stub.Of<IScriptWait>(s => s.Set("ForTrue", args => ((Func<bool>)args![0]!)()));
        _inventory = new(new(() => _flash), new(() => send), new(() => Stub.Of<IScriptOption>()), new(() => wait),
            new(() => Stub.Of<IScriptMap>(s => s.Set("RoomID", _ => 42))), new(() => Stub.Of<IScriptManager>()), new(() => player), logger);
    }

    public void Dispose() => StrongReferenceMessenger.Default.UnregisterAll(_inventory);

    private Action? OnPacket { get; set; }

    private int? Equipped => _inventory.EquippedClass?.ID;

    private static void Json(object data)
    {
        JObject packet = new() { ["params"] = new JObject { ["type"] = "json", ["dataObj"] = JObject.FromObject(data) } };
        StrongReferenceMessenger.Default.Send<ExtensionPacketMessage, int>(new(packet), (int)MessageChannels.GameEvents);
    }

    private static void EquipPacket(int uid, int itemId, string slot = "ar") =>
        Json(new { cmd = "equipItem", uid, ItemID = itemId, strES = slot, sType = slot == "ar" ? "Class" : "Armor" });

    private static void UpdateClass(int uid, string name) => Json(new { cmd = "updateClass", uid, sClassName = name });

    private static void InventoryLoad(params int[] flagged) =>
        Json(new { cmd = "loadInventoryBig", items = new[] { Alpha, Beta, Gamma }.Select(id => new { ItemID = id, sES = "ar", bEquip = flagged.Contains(id) ? 1 : 0 }) });

    private static void Send<T>(T message) where T : class =>
        StrongReferenceMessenger.Default.Send<T, int>(message, (int)MessageChannels.GameEvents);

    [Fact]
    public void Without_a_server_statement_the_clients_flag_is_used()
    {
        Assert.Equal(Alpha, Equipped);
    }

    [Fact]
    public void Rapid_switching_ends_on_the_last_class_the_server_equipped()
    {
        Assert.Equal(Alpha, Equipped); // learns the uid
        EquipPacket(Me, Beta);
        EquipPacket(Me, Gamma);
        EquipPacket(Me, Beta);
        Assert.Equal(Beta, Equipped);
        Assert.True(_inventory.IsEquipped(Beta));
        Assert.False(_inventory.IsEquipped(Alpha));
    }

    [Fact]
    public void The_server_wins_over_a_client_flag_that_fell_behind()
    {
        Assert.Equal(Alpha, Equipped);
        EquipPacket(Me, Gamma);
        Assert.Equal(Alpha, _flash.FlaggedId); // the client still flags Alpha
        Assert.Equal(Gamma, Equipped);
    }

    [Fact]
    public void A_later_unambiguous_inventory_load_wins_and_an_ambiguous_one_changes_nothing()
    {
        Assert.Equal(Alpha, Equipped);
        EquipPacket(Me, Beta);
        Thread.Sleep(5);
        InventoryLoad(Alpha, Gamma); // two classes flagged: says nothing
        Assert.Equal(Beta, Equipped);
        Thread.Sleep(5);
        InventoryLoad(Gamma);
        Assert.Equal(Gamma, Equipped);
    }

    [Fact]
    public void A_class_equip_that_arrives_before_the_uid_is_known_is_kept()
    {
        _uid = 0; // logging in: Player.ID not known yet
        EquipPacket(Me, Gamma);
        UpdateClass(Me, "Gamma"); // dropped while the uid is unknown; the equipItem above carries the same class
        Assert.Equal(Alpha, Equipped); // nothing known about this player yet: the client's flag
        _uid = Me;
        Assert.Equal(Gamma, Equipped);
    }

    [Fact]
    public void Other_players_equips_before_the_uid_is_known_never_count_as_this_players()
    {
        _uid = 0;
        EquipPacket(Other, Beta);
        EquipPacket(Me, Gamma);
        EquipPacket(Other, Alpha);
        _uid = Me;
        Assert.Equal(Gamma, Equipped);
        EquipPacket(Other, Beta); // once the uid is known, other players are ignored
        Assert.Equal(Gamma, Equipped);
    }

    [Fact]
    public void A_crowd_of_other_players_before_the_uid_is_known_keeps_this_players_recent_statement()
    {
        _uid = 0;
        for (int uid = 1000; uid < 1150; uid++)
            EquipPacket(uid, Alpha);
        EquipPacket(Me, Gamma);
        for (int uid = 2000; uid < 2150; uid++) // past the 200 bound: the oldest go first
            EquipPacket(uid, Beta);
        _uid = Me;
        Assert.Equal(Gamma, Equipped);
    }

    [Fact]
    public void Before_the_uid_is_known_only_class_equips_reach_the_trace()
    {
        _uid = 0;
        for (int i = 0; i < 100; i++)
            EquipPacket(Other + i, 500 + i, slot: "he"); // other players' helms
        EquipPacket(Me, Gamma);
        _uid = Me;
        _flash.FlaggedId = Gamma;
        _inventory.EquipItem(Beta); // not confirmed (nothing applies it): the trace goes to the script log
        Assert.Contains(_log, line => line.Contains($"uid={Me} ItemID={Gamma}"));
        Assert.DoesNotContain(_log, line => line.Contains("strES=he"));
    }

    [Fact]
    public void A_disconnect_forgets_the_old_session_and_the_new_inventory_load_decides()
    {
        Assert.Equal(Alpha, Equipped);
        EquipPacket(Me, Beta);
        Assert.Equal(Beta, Equipped);

        Send(new LogoutMessage());
        Assert.Equal(Alpha, Equipped); // nothing from the server this session: the client's flag

        Send(new LoginMessage("account"));
        InventoryLoad(Gamma);
        Assert.Equal(Gamma, Equipped);
    }

    [Fact]
    public void Update_class_counts_only_when_it_names_one_class()
    {
        _flash.ArmorNamedBeta = 555; // an armor named like the class
        Assert.Equal(Alpha, Equipped);
        UpdateClass(Me, "Beta");
        Assert.Equal(Beta, Equipped); // the armor is not a class: one class named Beta
        UpdateClass(Me, "Nobody");
        Assert.Equal(Beta, Equipped); // a name no class has does not replace the last clear statement
    }

    // Review of #86: the game sends no request for a class its own flag says is on, so the packet goes out directly.
    [Fact]
    public void A_class_only_the_outdated_client_flag_says_is_on_is_requested_with_a_packet()
    {
        Assert.Equal(Alpha, Equipped);
        EquipPacket(Me, Beta); // the server has Beta on, the client still flags Alpha
        OnPacket = () => EquipPacket(Me, Alpha);

        _inventory.EquipItem(Alpha);

        Assert.Equal([$"%xt%zm%equipItem%42%{Alpha}%"], _packets);
        Assert.Empty(_flash.Requests);
        Assert.Equal(Alpha, Equipped);
    }

    [Fact]
    public void A_class_the_client_does_not_flag_is_requested_through_the_game()
    {
        _inventory.EquipItem(Beta);
        Assert.Equal([Beta], _flash.Requests);
        Assert.Empty(_packets);
    }

    [Fact]
    public void Equipping_by_a_name_an_armor_shares_equips_the_class()
    {
        _flash.ArmorNamedBeta = 555; // listed first
        IScriptInventory scripts = _inventory;
        scripts.EquipItem("Beta");
        scripts.EquipItems("Beta");
        Assert.Equal([Beta, Beta], _flash.Requests);
    }

    [Fact]
    public void Class_checks_for_scripts_and_the_player_use_the_server_state()
    {
        Assert.Equal(Alpha, Equipped);
        EquipPacket(Me, Gamma);
        IScriptInventory scripts = _inventory;
        Assert.Equal(Gamma, scripts.EquippedClass?.ID);
        Assert.True(scripts.IsEquipped("Gamma"));
        Assert.False(scripts.IsEquipped("Alpha"));
    }
}
