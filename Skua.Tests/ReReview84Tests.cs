using System.Xml.Linq;
using Newtonsoft.Json;
using Skua.Core.Interfaces;
using Skua.Core.Models;
using Skua.Core.Scripts;
using Skua.Core.Utils;

namespace Skua.Tests;

// Regression tests for the maintainers' re-review of #84.
public class ReReview84Tests
{
    /// <summary>A game whose values are kept in a dictionary; writes can be made to fail silently or to throw.</summary>
    private sealed class GameValues : IFlashUtil
    {
        public readonly Dictionary<string, string?> Values = new();
        public readonly HashSet<string> SilentlyIgnoredWrites = new();
        public bool ThrowOnWrite;
        /// <summary>Off on the login screen: the game drops its world, and every path through it, at a logout.</summary>
        public bool HasWorld = true;
        public readonly List<string> Reads = new(), Writes = new();

        public event FlashCallHandler? FlashCall { add { } remove { } }
        public void InitializeFlash() { }
        public string? Call(string function, params object[] args) => (string?)Call(function, typeof(string), args);
        public T? Call<T>(string function, params object[] args) => (T?)Call(function, typeof(T), args);

        public object? Call(string function, Type type, params object[] args)
        {
            string path = (string)args[0];
            if (path.StartsWith("world.") && !HasWorld)
                throw new InvalidOperationException("There is no world.");
            if (path.StartsWith("world.rootClass.")) // the root itself
                path = path["world.rootClass.".Length..];
            switch (function)
            {
                case "getGameObject":
                    Reads.Add(path);
                    return Values.GetValueOrDefault(path);
                case "setGameObject":
                    Writes.Add(path);
                    if (ThrowOnWrite)
                        throw new InvalidOperationException("No Flash bridge yet.");
                    if (!SilentlyIgnoredWrites.Contains(path))
                        Values[path] = JsonConvert.SerializeObject(args[1]);
                    return null;
            }
            return null;
        }

        public object FromFlashXml(XElement el) => el;
        public IFlashObject<T> CreateFlashObject<T>(string path) => throw new NotSupportedException();
        public void Dispose() { }

        public T? Get<T>(string path) => JsonConvert.DeserializeObject<T>(Values[path]!);
    }

    private const string Fps = "stage.frameRate", Quality = "stage.quality", Volume = "mixer.stf.volume";

    private static GameValues Game() => new()
    {
        Values = { [Fps] = "24", [Quality] = "\"HIGH\"", [Volume] = "0.6" }
    };

    [Fact]
    public void Tests_never_use_the_users_own_data_folder()
    {
        string user = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VibeSkua"));
        Assert.StartsWith(TestEnvironment.Root, Path.GetFullPath(ClientFileSources.SkuaDIR), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(TestEnvironment.Root, Path.GetFullPath(ClientFileSources.SkuaQuestsFile), StringComparison.OrdinalIgnoreCase);
        Assert.False(Path.GetFullPath(ClientFileSources.SkuaDIR).StartsWith(user, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(120, 300)]
    [InlineData(0, 300)]   // dead: falls back to the character's value, as Player.Health always did
    [InlineData(0, 0)]
    [InlineData(-5, 40)]
    [InlineData(0, -1)]
    [InlineData(55, 0)]
    public void The_status_file_reads_hp_and_mana_the_same_way_as_the_player(int live, int character)
    {
        GameValues game = new()
        {
            Values =
            {
                ["world.myAvatar.dataLeaf.intHP"] = live.ToString(), ["world.myAvatar.objData.intHP"] = character.ToString(),
                ["world.myAvatar.dataLeaf.intMP"] = live.ToString(), ["world.myAvatar.objData.intMP"] = character.ToString(),
            }
        };
        ScriptPlayer player = new(new(() => game), new(() => Stub.Of<IScriptOption>()), new(() => Stub.Of<IScriptWait>()), new(() => Stub.Of<IScriptInventory>()));

        Assert.Equal(player.Health, PlayerValues.LiveOrCharacter(live, character));
        Assert.Equal(player.Mana, PlayerValues.LiveOrCharacter(live, character));
    }

    [Fact]
    public void Limits_are_applied_and_the_accounts_own_settings_are_given_back()
    {
        GameValues game = Game();
        ClientLimits limits = new(game);

        limits.Update(limitGraphics: true, mute: true);
        Assert.Equal(ClientLimits.LimitedFps, game.Get<int>(Fps));
        Assert.Equal("LOW", game.Get<string>(Quality));
        Assert.Equal(0, game.Get<double>(Volume));

        limits.Update(limitGraphics: false, mute: false);
        Assert.Equal(24, game.Get<int>(Fps));
        Assert.Equal("HIGH", game.Get<string>(Quality));
        Assert.Equal(0.6, game.Get<double>(Volume));
        Assert.False(limits.HasSavedSettings);
    }

    [Fact]
    public void A_restore_the_game_ignored_is_kept_and_tried_again()
    {
        GameValues game = Game();
        ClientLimits limits = new(game);
        limits.Update(limitGraphics: true, mute: true);

        // The Flash write answers nothing but does not take.
        game.SilentlyIgnoredWrites.UnionWith([Fps, Volume]);
        limits.Update(limitGraphics: false, mute: false);
        Assert.True(limits.HasSavedSettings);
        Assert.Equal("HIGH", game.Get<string>(Quality)); // a failed frame rate did not keep the quality back

        game.SilentlyIgnoredWrites.Clear();
        limits.Update(limitGraphics: false, mute: false); // the next second's tick
        Assert.Equal(24, game.Get<int>(Fps));
        Assert.Equal(0.6, game.Get<double>(Volume));
        Assert.False(limits.HasSavedSettings);
    }

    [Fact]
    public void A_restore_that_throws_is_kept_and_tried_again()
    {
        GameValues game = Game();
        ClientLimits limits = new(game);
        limits.Update(limitGraphics: true, mute: true);

        game.ThrowOnWrite = true;
        limits.Update(limitGraphics: false, mute: false);
        Assert.True(limits.HasSavedSettings);

        game.ThrowOnWrite = false;
        limits.Update(limitGraphics: false, mute: false);
        Assert.Equal(24, game.Get<int>(Fps));
        Assert.Equal("HIGH", game.Get<string>(Quality));
        Assert.Equal(0.6, game.Get<double>(Volume));
    }

    [Fact]
    public void A_volume_that_cannot_be_read_is_never_written_and_seldom_read()
    {
        GameValues game = Game();
        game.Values[Volume] = null;
        ClientLimits limits = new(game);

        for (int second = 0; second < 30; second++)
            limits.Update(limitGraphics: false, mute: true);
        Assert.Equal(3, game.Reads.Count(path => path == Volume));
        Assert.False(limits.HasSavedSettings);

        for (int second = 0; second < 30; second++)
            limits.Update(limitGraphics: false, mute: false);
        Assert.Equal(3, game.Reads.Count(path => path == Volume));
        Assert.DoesNotContain(Volume, game.Writes);
    }

    [Fact]
    public void A_volume_that_becomes_readable_while_headless_is_muted_and_given_back()
    {
        GameValues game = Game();
        game.Values[Volume] = null; // the login screen
        ClientLimits limits = new(game);
        limits.Update(limitGraphics: false, mute: true);

        game.Values[Volume] = "0.6";
        for (int second = 0; second < 10; second++)
            limits.Update(limitGraphics: false, mute: true);
        Assert.Equal(0, game.Get<double>(Volume));
        limits.Update(limitGraphics: false, mute: false);
        Assert.Equal(0.6, game.Get<double>(Volume));
    }

    [Fact]
    public void The_volume_is_given_back_when_headless_ends_on_the_login_screen()
    {
        GameValues game = Game();
        ClientLimits limits = new(game);
        limits.Update(limitGraphics: false, mute: true);
        Assert.Equal(0, game.Get<double>(Volume));

        game.HasWorld = false; // logged out
        for (int second = 0; second < 30; second++)
            limits.Update(limitGraphics: false, mute: false);
        game.HasWorld = true; // the next login keeps the mixer as it is
        Assert.Equal(0.6, game.Get<double>(Volume));
        Assert.False(limits.HasSavedSettings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_volume_the_game_never_takes_back_is_given_up_after_a_few_tries(bool writeThrows)
    {
        GameValues game = Game();
        ClientLimits limits = new(game);
        limits.Update(limitGraphics: false, mute: true);
        game.Writes.Clear();
        game.SilentlyIgnoredWrites.Add(Volume);
        game.ThrowOnWrite = writeThrows;

        for (int second = 0; second < 30; second++)
            limits.Update(limitGraphics: false, mute: false);
        Assert.Equal(5, game.Writes.Count(path => path == Volume));
        Assert.False(limits.HasSavedSettings);
    }

    // Found in the game: a volume given back as "0,6" became NaN on a Windows with a decimal comma.
    [Fact]
    public void Numbers_go_to_flash_with_a_decimal_point_in_every_language()
    {
        System.Globalization.CultureInfo before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("pt-BR");
            Assert.Equal("<number>0.6</number>", Skua.App.Avalonia.Flash.FlashUtil.ToFlashXml(0.6));
            Assert.Equal("<number>-3</number>", Skua.App.Avalonia.Flash.FlashUtil.ToFlashXml(-3));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void A_hidden_tab_limits_graphics_but_keeps_the_sound()
    {
        GameValues game = Game();
        new ClientLimits(game).Update(limitGraphics: true, mute: false);
        Assert.Equal(0.6, game.Get<double>(Volume));
    }

    [Fact]
    public async Task A_status_file_write_that_ends_after_the_window_closed_does_not_bring_the_file_back()
    {
        string folder = Path.Combine(TestEnvironment.Root, "status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "1.location.json");
        using ManualResetEventSlim slowDisk = new(false);
        StatusFileWriter writer = new(file, (path, text) => { slowDisk.Wait(); File.WriteAllText(path, text); });

        writer.Write("{\"Map\":\"battleon\"}");
        Task write = writer.PendingWrite!;
        writer.Close(TimeSpan.FromMilliseconds(50)); // gives up waiting: the disk is slow
        slowDisk.Set();
        await write.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(File.Exists(file));
        Assert.False(File.Exists(file + ".tmp"));
        writer.Write("{\"Map\":\"yulgar\"}"); // a tick after closing writes nothing
        Assert.Null(writer.PendingWrite is { IsCompleted: false } ? writer.PendingWrite : null);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task A_status_file_is_written_whole_and_removed_on_close()
    {
        string folder = Path.Combine(TestEnvironment.Root, "status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "1.location.json");
        StatusFileWriter writer = new(file);

        writer.Write("{\"Map\":\"battleon\"}");
        await writer.PendingWrite!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("{\"Map\":\"battleon\"}", File.ReadAllText(file));
        Assert.False(File.Exists(file + ".tmp"));

        writer.Close(TimeSpan.FromSeconds(2));
        Assert.False(File.Exists(file));
    }
}
