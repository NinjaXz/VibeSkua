using System.Collections.Concurrent;
using System.Diagnostics;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.Messaging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Skua.Core.Interfaces;
using Skua.Core.Messaging;
using Skua.Core.Scripts;

namespace Skua.Tests;

// Found in the logs of 2026-12-17: equips refused mid-fight at stop, a trace flooded by one repeated warning, and
// state dumps of thousands of characters.
public class EquipTests
{
    private const int CapeId = 5;

    // A game that refuses the first equip as "too soon after combat" and applies every later one.
    private sealed class GameFlash : IFlashUtil
    {
        public volatile bool Equipped;
        public int Sends;
        public Func<int, bool> ApplyEquip = _ => true;
        public Action<int>? OnSend;
        public readonly ConcurrentQueue<long> SendTimes = new();
        // Replaces the single cape when set.
        public object[]? Items;

        public event FlashCallHandler? FlashCall { add { } remove { } }
        public void InitializeFlash() { }
        public string? Call(string function, params object[] args) => (string?)Call(function, typeof(string), args);
        public T? Call<T>(string function, params object[] args) => (T?)Call(function, typeof(T), args);

        public object? Call(string function, Type type, params object[] args)
        {
            if (function == "getGameObject" && args.Length > 0 && (string)args[0] == "world.myAvatar.items" && Items is not null)
                return JsonConvert.SerializeObject(Items);
            if (function == "getGameObject" && args.Length > 0 && (string)args[0] == "world.myAvatar.items")
                return JsonConvert.SerializeObject(new[] { new { ItemID = CapeId, sName = "Cape", sType = "Cape", sES = "ba", bEquip = Equipped ? 1 : 0, CharItemID = 9, iQty = 1 } });
            if (function == "callGameFunction" && args.Length > 0 && (string)args[0] is "world.sendEquipItemRequest" or "world.equipUseableItem")
            {
                int send = Interlocked.Increment(ref Sends);
                SendTimes.Enqueue(Stopwatch.GetTimestamp());
                OnSend?.Invoke(send);
                if (ApplyEquip(send))
                    Equipped = true;
                return null;
            }
            return type == typeof(bool) ? false : null;
        }

        public object FromFlashXml(XElement el) => el;
        public IFlashObject<T> CreateFlashObject<T>(string path) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private static void SendWarning(string text)
    {
        JObject packet = new() { ["params"] = new JObject { ["dataObj"] = new JArray("warning", "-1", text) } };
        StrongReferenceMessenger.Default.Send<ExtensionPacketMessage, int>(new(packet), (int)MessageChannels.GameEvents);
    }

    private static (ScriptInventory Inventory, ConcurrentQueue<string> Log) Inventory(GameFlash flash, Func<bool> inCombat, bool stopping = false)
    {
        ConcurrentQueue<string> log = new();
        IScriptWait wait = Stub.Of<IScriptWait>(s => s
            .Set("ForActionCooldown", _ => true)
            .Set("ForTrue", args =>
            {
                Func<bool> predicate = (Func<bool>)args![0]!;
                int timeout = args[1] is int t ? t : (int)args[2]!;
                for (int i = 0; i < timeout; i++)
                {
                    if (predicate() || stopping) // the real wait looks once while the script is stopping
                        return true;
                    Thread.Sleep(100);
                }
                return predicate();
            }));
        IScriptPlayer player = Stub.Of<IScriptPlayer>(s => s
            .Set("Playing", _ => true)
            .Set("ID", _ => 1)
            .Set("InCombat", _ => inCombat())
            .Set("State", _ => inCombat() ? 2 : 1));
        ILogService logger = Stub.Of<ILogService>(s => s.Set("ScriptLog", args => { log.Enqueue((string)args![0]!); return null; }));
        ScriptInventory inventory = new(new(() => flash), new(() => Stub.Of<IScriptSend>()), new(() => Stub.Of<IScriptOption>()), new(() => wait),
            new(() => Stub.Of<IScriptMap>()), new(() => Stub.Of<IScriptManager>(s => s.Set("ShouldExit", _ => stopping))), new(() => player), logger);
        return (inventory, log);
    }

    [Fact]
    public void An_equip_refused_as_too_soon_after_combat_is_sent_again_and_lands()
    {
        GameFlash flash = new() { ApplyEquip = send => send > 1 };
        flash.OnSend = send => { if (send == 1) SendWarning("You cannot do that too soon after combat."); };
        (ScriptInventory inventory, ConcurrentQueue<string> log) = Inventory(flash, () => false);
        try
        {
            inventory.EquipItem(CapeId);
            Assert.Equal(2, flash.Sends);
            Assert.True(flash.Equipped);
            Assert.DoesNotContain(log, line => line.Contains("not confirmed"));
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    [Fact]
    public void An_equip_waits_for_the_fight_to_end_before_it_is_sent()
    {
        GameFlash flash = new();
        long fightStart = Stopwatch.GetTimestamp();
        (ScriptInventory inventory, _) = Inventory(flash, () => Stopwatch.GetElapsedTime(fightStart) < TimeSpan.FromMilliseconds(600));
        try
        {
            inventory.EquipItem(CapeId);
            Assert.Equal(1, flash.Sends);
            Assert.True(flash.SendTimes.TryPeek(out long sentAt));
            Assert.True(Stopwatch.GetElapsedTime(fightStart, sentAt) >= TimeSpan.FromMilliseconds(600));
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    [Fact]
    public void A_fight_that_never_ends_does_not_block_the_equip_for_long()
    {
        GameFlash flash = new();
        (ScriptInventory inventory, _) = Inventory(flash, () => true);
        Stopwatch watch = Stopwatch.StartNew();
        try
        {
            inventory.EquipItem(CapeId);
            Assert.Equal(1, flash.Sends);
            Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(4.5), TimeSpan.FromSeconds(9));
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    // Review of #86: potions can be equipped in a fight, and an item that is on needs no equip at all.
    [Fact]
    public void A_usable_item_is_equipped_in_a_fight_without_waiting()
    {
        GameFlash flash = new();
        (ScriptInventory inventory, _) = Inventory(flash, () => true);
        Stopwatch watch = Stopwatch.StartNew();
        try
        {
            ((IScriptInventory)inventory).EquipUsableItem(CapeId);
            Assert.Equal(1, flash.Sends);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"It took {watch.Elapsed}.");
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    [Fact]
    public void An_item_that_is_already_on_is_skipped_at_once_in_a_fight()
    {
        GameFlash flash = new() { Equipped = true };
        (ScriptInventory inventory, _) = Inventory(flash, () => true);
        Stopwatch watch = Stopwatch.StartNew();
        try
        {
            inventory.EquipItem(CapeId);
            Assert.Equal(0, flash.Sends);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"It took {watch.Elapsed}.");
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    // Sourcery on #86: the trace quotes server text, and script logs are shown on the remote dashboard as HTML.
    [Fact]
    public void Server_text_in_the_equip_trace_cannot_become_markup()
    {
        GameFlash flash = new() { ApplyEquip = _ => false };
        flash.OnSend = _ => SendWarning("<img src=x onerror=alert(1)>");
        (ScriptInventory inventory, ConcurrentQueue<string> log) = Inventory(flash, () => false);
        try
        {
            inventory.EquipItem(CapeId);
            Assert.Contains(log, line => line.Contains("img src=x"));
            Assert.DoesNotContain(log, line => line.Contains('<') || line.Contains('>'));
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    // Sourcery on #86: a name shared by a class and another item means the class, checked against the server.
    [Fact]
    public void A_name_shared_by_a_class_and_another_item_checks_the_class()
    {
        GameFlash flash = new()
        {
            Items = new object[]
            {
                new { ItemID = 10, sName = "Twin", sType = "Item", sES = "None", bEquip = 1, CharItemID = 100, iQty = 1 },
                new { ItemID = 11, sName = "Twin", sType = "Class", sES = "ar", bEquip = 0, CharItemID = 110, iQty = 1 },
                new { ItemID = 12, sName = "Other", sType = "Class", sES = "ar", bEquip = 1, CharItemID = 120, iQty = 1 },
            }
        };
        (ScriptInventory inventory, _) = Inventory(flash, () => false);
        try
        {
            Assert.False(inventory.IsEquipped("Twin"));
            Assert.Equal(12, inventory.EquippedClass?.ID);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    [Fact]
    public void Other_warnings_do_not_trigger_a_second_send()
    {
        GameFlash flash = new() { ApplyEquip = _ => false };
        flash.OnSend = _ => SendWarning("Item already in your Bank.");
        (ScriptInventory inventory, ConcurrentQueue<string> log) = Inventory(flash, () => false);
        try
        {
            inventory.EquipItem(CapeId);
            Assert.Equal(1, flash.Sends);
            Assert.Contains(log, line => line.Contains("not confirmed"));
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    // Re-review of #86: a combat warning has no request id, so only one that arrives after this equip was sent, while
    // the equip has not landed, may cause the one resend.
    [Fact]
    public void A_combat_warning_from_before_the_equip_was_sent_does_not_resend_it()
    {
        GameFlash flash = new() { ApplyEquip = _ => false };
        (ScriptInventory inventory, _) = Inventory(flash, () => false);
        try
        {
            SendWarning("You cannot do that too soon after combat."); // left over from an earlier action
            Thread.Sleep(20);
            inventory.EquipItem(CapeId);
            Assert.Equal(1, flash.Sends);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    [Fact]
    public void A_combat_warning_for_another_action_does_not_resend_an_equip_that_landed()
    {
        GameFlash flash = new();
        flash.OnSend = _ => SendWarning("You cannot do that too soon after combat."); // meant for something else
        (ScriptInventory inventory, _) = Inventory(flash, () => false);
        try
        {
            inventory.EquipItem(CapeId);
            Assert.Equal(1, flash.Sends);
            Assert.True(flash.Equipped);
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }

    [Theory]
    [InlineData("""["warning","-1","You cannot do that too soon after combat."]""", true)]
    [InlineData("""["warning","-1","Item already in your Bank."]""", false)]
    [InlineData(null, false)]
    public void Combat_refusals_are_told_apart_from_other_warnings(string? warning, bool expected)
        => Assert.Equal(expected, ScriptInventory.IsCombatRefusal(warning));

    [Fact]
    public void A_repeated_line_is_counted_instead_of_filling_the_trace()
    {
        EquipTrace trace = new(4);
        DateTime at = new(2026, 12, 17, 21, 23, 0);
        trace.Add(at, "send Cape");
        for (int i = 0; i < 229; i++)
            trace.Add(at.AddSeconds(1 + i), "pkt warning Item already in your Bank.");
        trace.Add(at.AddSeconds(300), "poll 1");

        string[] lines = trace.Lines();
        Assert.Equal(3, lines.Length);
        Assert.Equal("21:23:00.000 send Cape", lines[0]);
        Assert.Equal("21:23:01.000 pkt warning Item already in your Bank. (x229, last 21:26:49.000)", lines[1]);
        Assert.Equal("21:28:00.000 poll 1", lines[2]);
    }

    [Fact]
    public void The_trace_keeps_only_the_newest_entries()
    {
        EquipTrace trace = new(3);
        for (int i = 0; i < 10; i++)
            trace.Add(DateTime.Today.AddSeconds(i), $"line {i}");
        Assert.Equal(3, trace.Count);
        Assert.EndsWith("line 9", trace.Lines()[^1]);
        Assert.EndsWith("line 7", trace.Lines()[0]);
    }

    [Fact]
    public void The_equip_state_keeps_only_the_classes_on_and_the_target()
    {
        var classes = Enumerable.Range(1, 120).Select(i => new { id = i, bEquip = i == 7 ? 1 : 0, name = $"Class {i}", slot = "ar" });
        string state = JsonConvert.SerializeObject(new { invLoaded = true, eqp = new { ar = 7 }, classes });

        JObject compact = JObject.Parse(ScriptInventory.CompactEquipState(state, 42));
        Assert.Equal(new[] { 7, 42 }, compact["classes"]!.Select(c => (int)c["id"]!));
        Assert.Equal(118, (int)compact["classesOmitted"]!);
        Assert.True((bool)compact["invLoaded"]!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("(unavailable)")]
    public void An_equip_state_that_is_not_json_is_logged_as_it_came(string? state)
        => Assert.Equal(state ?? string.Empty, ScriptInventory.CompactEquipState(state, 1));

    [Fact]
    public void A_long_equip_state_is_cut()
        => Assert.True(ScriptInventory.CompactEquipState(new string('x', 5000), 1).Length <= 1203);

    // Review of #86: the stop routine's equips were logged as failed 0 ms after they were sent.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_equip_while_the_script_is_stopping_is_not_logged_as_failed(bool lands)
    {
        GameFlash flash = new() { ApplyEquip = _ => false };
        flash.OnSend = _ => { if (lands) Task.Delay(200).ContinueWith(_ => flash.Equipped = true); };
        (ScriptInventory inventory, ConcurrentQueue<string> log) = Inventory(flash, () => false, stopping: true);
        Stopwatch watch = Stopwatch.StartNew();
        try
        {
            inventory.EquipItem(CapeId);
            Assert.Equal(lands, flash.Equipped); // it waited for the server's answer
            Assert.Equal(1, flash.Sends);
            Assert.DoesNotContain(log, line => line.Contains("not confirmed"));
            Assert.True(watch.ElapsedMilliseconds < 4000, $"The stop was held up {watch.ElapsedMilliseconds} ms.");
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(inventory);
        }
    }
}
