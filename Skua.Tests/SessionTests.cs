using System.Collections.Concurrent;
using System.Reflection;
using CommunityToolkit.Mvvm.Messaging;
using Skua.Core.Messaging;
using Skua.Core.Models;
using Skua.Core.Models.Servers;
using Skua.Core.Scripts;
using Skua.Core.Interfaces;
using Skua.Core.Utils;

namespace Skua.Tests;

// The maintainers' re-review of #87: logout/login ordering, server change during a logout, and Login All with
// accounts in every state.
public class SessionTests
{
    [Fact]
    public async Task A_logout_sent_just_before_a_login_finishes_first()
    {
        SessionCommands commands = new();
        bool loggedOut = false, loginSawLogout = false;
        _ = commands.RunLogout(() => { Thread.Sleep(300); loggedOut = true; });
        await commands.RunLogin(() => loginSawLogout = loggedOut);
        Assert.True(loginSawLogout);
    }

    [Fact]
    public async Task A_server_change_sent_during_a_logout_waits_for_it()
    {
        SessionCommands commands = new();
        ConcurrentQueue<string> order = new();
        _ = commands.RunLogout(() => { Thread.Sleep(200); order.Enqueue("logout"); });
        Task change = commands.RunLogin(() => order.Enqueue("change server"));
        _ = commands.RunLogout(() => order.Enqueue("second logout")); // sent after: runs at once, it may stop a hung login
        await change;
        await Task.Delay(50);
        Assert.Equal(["second logout", "logout", "change server"], order);
    }

    [Fact]
    public async Task A_logout_sent_after_a_login_does_not_wait_for_it()
    {
        SessionCommands commands = new();
        using ManualResetEventSlim loginRunning = new(false);
        Task login = commands.RunLogin(() => { loginRunning.Set(); Thread.Sleep(500); });
        loginRunning.Wait(2000);
        Task logout = commands.RunLogout(() => { });
        Assert.True(logout.Wait(200), "The logout waited for the login.");
        Assert.False(login.IsCompleted);
        await login;
    }

    [Fact]
    public async Task Several_logins_after_one_logout_all_wait_for_it()
    {
        SessionCommands commands = new();
        int logouts = 0;
        ConcurrentBag<int> seen = new();
        _ = commands.RunLogout(() => { Thread.Sleep(200); Interlocked.Increment(ref logouts); });
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => commands.RunLogin(() => seen.Add(Volatile.Read(ref logouts)))));
        Assert.All(seen, value => Assert.Equal(1, value));
    }

    private sealed record Account(bool LoggedIn, bool Playing, bool ReloginInProgress, string? ReloginServer = null);

    private static (bool Started, List<string> Relogins, List<string> Log) LoginAll(Account account, bool again = false)
    {
        List<string> relogins = new(), log = new();
        IScriptServers servers = Stub.Of<IScriptServers>(s => s
            .Set("IsReloginInProgress", _ => account.ReloginInProgress)
            .Set("Relogin", args => { relogins.Add((string)args![0]!); return true; }));
        IScriptPlayer player = Stub.Of<IScriptPlayer>(s => s.Set("LoggedIn", _ => account.LoggedIn).Set("Playing", _ => account.Playing));
        IScriptOption options = Stub.Of<IScriptOption>(s => s.Set("ReloginServer", _ => account.ReloginServer));
        bool started = SessionCommands.LoginFromRequest(servers, player, options, log.Add, again);
        return (started, relogins, log);
    }

    [Fact]
    public void Login_all_skips_an_account_that_plays()
    {
        (bool started, List<string> relogins, _) = LoginAll(new(LoggedIn: true, Playing: true, ReloginInProgress: false));
        Assert.False(started);
        Assert.Empty(relogins);
    }

    [Fact]
    public void Login_all_skips_a_dead_character_or_one_still_entering_the_world()
    {
        // In the game but not Playing: dead, or the world still loading.
        (bool started, List<string> relogins, List<string> log) = LoginAll(new(LoggedIn: true, Playing: false, ReloginInProgress: false));
        Assert.False(started);
        Assert.Empty(relogins);
        Assert.Contains("Login All: already in the game.", log);
    }

    [Fact]
    public void Login_all_skips_an_account_that_is_already_logging_in()
    {
        (bool started, List<string> relogins, List<string> log) = LoginAll(new(LoggedIn: false, Playing: false, ReloginInProgress: true));
        Assert.False(started);
        Assert.Empty(relogins);
        Assert.Contains("Login All: already logging in.", log);
    }

    [Fact]
    public void Login_all_logs_in_an_account_that_is_out_on_its_relogin_server()
    {
        Assert.Equal(["Twilly"], LoginAll(new(LoggedIn: false, Playing: false, ReloginInProgress: false)).Relogins);
        Assert.Equal(["Espada"], LoginAll(new(LoggedIn: false, Playing: false, ReloginInProgress: false, "Espada")).Relogins);
    }

    [Fact]
    public void The_per_tab_login_logs_in_again_even_when_playing_but_never_over_a_running_login()
    {
        Assert.True(LoginAll(new(LoggedIn: true, Playing: true, ReloginInProgress: false), again: true).Started);
        Assert.False(LoginAll(new(LoggedIn: true, Playing: true, ReloginInProgress: true), again: true).Started);
    }

    public sealed class LogoutCounter : IRecipient<LogoutMessage>
    {
        public int Count;
        public void Receive(LogoutMessage message) => Interlocked.Increment(ref Count);
    }

    [Fact]
    public void A_relogin_while_another_login_runs_does_not_log_out_that_session()
    {
        List<string> log = new();
        IScriptOption options = Stub.Of<IScriptOption>(s => s.Set("ReloginServer", _ => "Twilly").Set("AutoRelogin", _ => true));
        // Flash answers every read with the caller's default, as when the game has nothing at that path.
        IFlashUtil flash = Stub.Of<IFlashUtil>(s => s
            .Set("GetGameObject", args => args![0] is "serialCmd.servers" ? new List<Server>() : args.Length > 1 ? args[1] : null)
            .Set("GetGameObjectStatic", args => args is { Length: > 1 } ? args[1] : null));
        ScriptServers servers = new(new(() => flash), new(() => Stub.Of<IScriptPlayer>()), new(() => Stub.Of<IScriptWait>()),
            new(() => options), new(() => Stub.Of<IScriptBotStats>()), new(() => Stub.Of<IScriptManager>()),
            new(() => Stub.Of<ILogService>(s => s.Set("ScriptLog", args => { lock (log) log.Add((string)args![0]!); return null; }))));
        typeof(ScriptServers).GetField("_cachedServers", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(servers, new List<Server> { new() { Name = "Twilly", IP = "127.0.0.1", Online = true, MaxPlayers = 100 } });
        FieldInfo loops = typeof(ScriptServers).GetField("_loginLoops", BindingFlags.Instance | BindingFlags.NonPublic)!;
        loops.SetValue(servers, 1); // another login (watchdog, Login All or a script) is running

        LogoutCounter logouts = new();
        StrongReferenceMessenger.Default.Register<LogoutMessage, int>(logouts, (int)MessageChannels.GameEvents);
        try
        {
            Assert.False(servers.Relogin("Twilly"));
        }
        finally
        {
            StrongReferenceMessenger.Default.UnregisterAll(logouts);
        }
        Assert.Equal(0, logouts.Count);
        Assert.Equal(1, (int)loops.GetValue(servers)!); // the running login keeps its claim
        Assert.Contains("[Relogin] Another login is already running; not starting a relogin.", log);
    }

    // Read live after a logout: every game check was false except sfc.myUserName, which SmartFox keeps, so Login All
    // took the logged-out account for one in the game and skipped it.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void After_a_logout_the_kept_smartfox_name_alone_does_not_count_as_logged_in(bool connected, bool loggedIn)
    {
        IFlashUtil flash = Stub.Of<IFlashUtil>(s => s
            .Set("IsNull", _ => true)
            .Set("GetGameObject", args => args![0] switch
            {
                "sfc.myUserName" => "account",
                "sfc.isConnected" => connected,
                _ => args.Length > 1 ? args[1] : null
            }));
        ScriptPlayer player = new(new(() => flash), new(() => Stub.Of<IScriptOption>()), new(() => Stub.Of<IScriptWait>()),
            new(() => Stub.Of<IScriptInventory>()));
        Assert.Equal(loggedIn, player.LoggedIn);
    }
}
