using System.Xml.Linq;
using Newtonsoft.Json;
using Skua.Core.Interfaces;
using Skua.Core.Models.Items;
using Skua.Core.Scripts;
using CommunityToolkit.Mvvm.Messaging;
using Xunit;

namespace Skua.Tests;

// Found on 2026-12-20: every read of the bank made the game write the whole bank as JSON on its only thread, and with 18
// clients the game fell to a few fps. Now the game sends the list only when it changed; reads must stay as current.
public class FlashListReaderTests
{
    private sealed class GameFlash : IFlashUtil
    {
        public string Path = "world.bankinfo.items";
        public string? Json;
        public int Version = 1;
        public bool StampFails;
        public int FullReads;
        public int DirectReads;
        public readonly List<string> Calls = new();
        public Dictionary<string, string?> Values = new();
        public bool LoggedIn;

        public event FlashCallHandler? FlashCall { add { } remove { } }
        public void InitializeFlash() { }
        public string? Call(string function, params object[] args) => (string?)Call(function, typeof(string), args);
        public T? Call<T>(string function, params object[] args) => (T?)Call(function, typeof(T), args);

        // Runs after the game worked out an answer to getListIfChanged and before the caller gets it.
        public Action? Hold;

        // Changes the list and its stamp together, as the game does.
        public void Change(string json)
        {
            lock (Calls)
            {
                Json = json;
                Version++;
            }
        }

        public object? Call(string function, Type type, params object[] args)
        {
            string path = args.Length > 0 ? (string)args[0] : string.Empty;
            if (function == "getListIfChanged" && path == Path)
            {
                string answer;
                lock (Calls)
                {
                    Calls.Add($"{function}({string.Join(",", args)})");
                    if (StampFails || Json is null)
                        answer = string.Empty;
                    else if ((string)args[2] == Version.ToString())
                        answer = "=";
                    else
                    {
                        FullReads++;
                        answer = $"{Version}|{Json}";
                    }
                }
                Hold?.Invoke();
                return answer;
            }
            lock (Calls)
                Calls.Add($"{function}({string.Join(",", args)})");
            if (function == "getGameObject")
            {
                if (path == Path)
                {
                    DirectReads++;
                    return Json;
                }
                return Values.GetValueOrDefault(path);
            }
            if (function == "isLoggedIn")
                return LoggedIn;
            if (function == "isNull" && path == "world.myAvatar")
                return !LoggedIn; // no avatar without a login
            return type == typeof(bool) ? false : null;
        }

        public object FromFlashXml(XElement el) => el;
        public IFlashObject<T> CreateFlashObject<T>(string path) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private static string Items(params (int Id, int Quantity)[] items) => JsonConvert.SerializeObject(
        items.Select(i => new { ItemID = i.Id, sName = $"Item | {i.Id}", iQty = i.Quantity, sType = "Item", CharItemID = i.Id * 10 }));

    private static void WithBank(GameFlash flash, Action<ScriptBank> test)
    {
        ScriptBank bank = new(new(() => flash), new(() => Stub.Of<IScriptSend>()), new(() => Stub.Of<IScriptMap>()),
            new(() => Stub.Of<IScriptWait>()), new(() => Stub.Of<IScriptInventory>()), new(() => Stub.Of<IScriptOption>()),
            new(() => Stub.Of<IScriptManager>()), new(() => Stub.Of<IScriptPlayer>()), Stub.Of<ILogService>(), new(() => Stub.Of<IScriptHouseInv>()));
        try { test(bank); }
        finally { StrongReferenceMessenger.Default.UnregisterAll(bank); }
    }

    // Review of PR #81: two reads can race, and the older answer can land last. It may replace the kept copy only if no
    // other read replaced it first, and either way a later read must see the game as it is.
    [Fact]
    public void An_older_answer_that_lands_last_never_makes_a_later_read_stale()
    {
        GameFlash flash = new() { Json = Items((1, 5)) };
        WithBank(flash, bank =>
        {
            using ManualResetEventSlim slowHasAnswer = new(), release = new();
            int answers = 0;
            flash.Hold = () =>
            {
                if (Interlocked.Increment(ref answers) == 1)
                {
                    slowHasAnswer.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                }
            };

            // The slow read gets the game's first answer, then stalls before keeping it.
            Task<int> slow = Task.Run(() => bank.Items.Single().Quantity);
            Assert.True(slowHasAnswer.Wait(TimeSpan.FromSeconds(10)));

            // The game changes and a second read gets and keeps the new list.
            flash.Change(Items((1, 9)));
            Assert.Equal(9, bank.Items.Single().Quantity);

            // The slow read lands last, with what the game said when it asked.
            release.Set();
            Assert.Equal(5, slow.Result);

            // Later reads see the game as it is now, and the kept copy is still the newer one.
            int fullReads = flash.FullReads;
            for (int i = 0; i < 5; i++)
                Assert.Equal(9, bank.Items.Single().Quantity);
            Assert.Equal(fullReads, flash.FullReads);
        });
    }

    [Fact]
    public void Reads_racing_with_changes_never_return_a_list_older_than_the_game_had_when_they_started()
    {
        GameFlash flash = new() { Json = Items((1, 1)) };
        WithBank(flash, bank =>
        {
            int current = 1; // the quantity follows the stamp: version n holds quantity n
            bool done = false;
            System.Collections.Concurrent.ConcurrentBag<string> stale = new();

            Task[] readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                while (!Volatile.Read(ref done))
                {
                    int before = Volatile.Read(ref current);
                    int got = bank.Items.Single().Quantity;
                    if (got < before)
                        stale.Add($"read {got} after the game had {before}");
                }
            })).ToArray();

            for (int quantity = 2; quantity <= 400; quantity++)
            {
                flash.Change(Items((1, quantity)));
                Volatile.Write(ref current, quantity);
                if (quantity % 20 == 0)
                    Thread.Sleep(1);
            }
            Volatile.Write(ref done, true);
            Task.WaitAll(readers, TimeSpan.FromSeconds(30));

            Assert.Empty(stale);
            Assert.Equal(400, bank.Items.Single().Quantity);
        });
    }

    // Sourcery on #85: a full answer that can't be parsed (cut short, say) must not stay kept with its stamp, or every
    // later read gets "=" and the same broken list.
    [Fact]
    public void A_list_that_could_not_be_parsed_is_sent_again_on_the_next_read()
    {
        GameFlash flash = new() { Json = "[{\"ItemID\":" };
        WithBank(flash, bank =>
        {
            Assert.Empty(bank.Items); // a failed read reads as empty (after any retries)

            flash.Json = Items((1, 5)); // same stamp: only the answer was broken
            int fullReads = flash.FullReads;
            Assert.Equal(5, bank.Items.Single().Quantity);
            Assert.Equal(fullReads + 1, flash.FullReads); // sent again, not answered with "="
        });
    }

    [Fact]
    public void An_unchanged_bank_is_sent_once_and_a_change_is_seen_on_the_next_read()
    {
        GameFlash flash = new() { Json = Items((1, 5), (2, 7)) };
        WithBank(flash, bank =>
        {
            for (int i = 0; i < 10; i++)
                Assert.Equal(7, bank.Items.Single(x => x.ID == 2).Quantity);
            Assert.Equal(1, flash.FullReads);

            flash.Json = Items((1, 5), (2, 8));
            flash.Version++;
            Assert.Equal(8, bank.Items.Single(x => x.ID == 2).Quantity);
            Assert.Equal(2, flash.FullReads);
            Assert.Equal(0, flash.DirectReads);
        });
    }

    [Fact]
    public void Changing_what_a_read_returned_does_not_change_the_next_read()
    {
        GameFlash flash = new() { Json = Items((1, 5)) };
        WithBank(flash, bank =>
        {
            List<InventoryItem> first = bank.Items;
            first[0].Quantity = 999;
            first.Clear();
            InventoryItem item = Assert.Single(bank.Items);
            Assert.Equal(5, item.Quantity);
            Assert.Equal("Item | 1", item.Name);
            Assert.Equal(10, item.CharItemID);
        });
    }

    [Fact]
    public void Without_a_stamp_the_list_is_read_directly_every_time()
    {
        GameFlash flash = new() { Json = Items((1, 5)), StampFails = true };
        WithBank(flash, bank =>
        {
            Assert.Single(bank.Items);
            flash.Json = Items((1, 5), (2, 1));
            Assert.Equal(2, bank.Items.Count);
            Assert.Equal(2, flash.DirectReads);
        });
    }

    [Fact]
    public void A_bank_that_goes_away_is_read_as_empty_not_from_the_old_copy()
    {
        GameFlash flash = new() { Json = Items((1, 5)) };
        WithBank(flash, bank =>
        {
            Assert.Single(bank.Items);
            flash.Json = null; // logged out
            Assert.Empty(bank.Items);
        });
    }

    // Playing keeps its contract (logged in and alive). Alive is read first, so a player who is not in the game costs one call.
    // "Alive but not logged in" is left out here: LoggedIn still falls back to this process's tab files, which other
    // tests running at the same time write. The login PR makes LoggedIn ask only the game and tests that case.
    [Theory]
    [InlineData("1", true, true)]
    [InlineData("2", true, true)]
    [InlineData("0", true, false)]
    [InlineData("null", true, false)]
    [InlineData(null, true, false)]
    public void Playing_needs_the_player_logged_in_and_alive(string? state, bool loggedIn, bool playing)
    {
        GameFlash flash = new() { LoggedIn = loggedIn };
        flash.Values["world.myAvatar.dataLeaf.intState"] = state;
        ScriptPlayer player = new(new(() => flash), new(() => Stub.Of<IScriptOption>()), new(() => Stub.Of<IScriptWait>()), new(() => Stub.Of<IScriptInventory>()));
        Assert.Equal(playing, player.Playing);
        if (state is not ("1" or "2"))
            Assert.Single(flash.Calls);
    }
}
