using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Newtonsoft.Json;
using Skua.Core.Flash;
using Skua.Core.Interfaces;
using Skua.Core.Messaging;
using Skua.Core.Models.Servers;
using Skua.Core.Utils;
using System.Diagnostics;

namespace Skua.Core.Scripts;

public partial class ScriptServers : ObservableRecipient, IScriptServers
{
    public ScriptServers(
        Lazy<IFlashUtil> flash,
        Lazy<IScriptPlayer> player,
        Lazy<IScriptWait> wait,
        Lazy<IScriptOption> options,
        Lazy<IScriptBotStats> stats,
        Lazy<IScriptManager> manager,
        Lazy<ILogService> logger)
    {
        _lazyFlash = flash;
        _lazyPlayer = player;
        _lazyWait = wait;
        _lazyOptions = options;
        _lazyStats = stats;
        _lazyManager = manager;
        _lazyLogger = logger;
    }

    private readonly Lazy<IFlashUtil> _lazyFlash;
    private readonly Lazy<IScriptPlayer> _lazyPlayer;
    private readonly Lazy<IScriptWait> _lazyWait;
    private readonly Lazy<IScriptOption> _lazyOptions;
    private readonly Lazy<IScriptBotStats> _lazyStats;
    private readonly Lazy<IScriptManager> _lazyManager;
    private readonly Lazy<ILogService> _lazyLogger;

    private IFlashUtil Flash => _lazyFlash.Value;
    private IScriptPlayer Player => _lazyPlayer.Value;
    private IScriptWait Wait => _lazyWait.Value;
    private IScriptOption Options => _lazyOptions.Value;
    private IScriptBotStats Stats => _lazyStats.Value;
    private IScriptManager Manager => _lazyManager.Value;
    private ILogService Logger => _lazyLogger.Value;

    private bool _loginInfoSetted = false;
    private volatile bool _accountLockoutDetected;
    private string _username;
    private string _password;

    public string LastIP { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public bool IsIntentionalLogout { get; set; }

    // One EnsureLogin loop at a time: two loops (e.g. the startup login and auto relogin) fight over the login screen
    // and each one's "reset login UI" kicks the other's freshly logged-in session.
    private readonly SemaphoreSlim _loginGate = new(1, 1);
    private int _loginLoops;
    private string _loginStatus = string.Empty;
    public bool IsReloginInProgress => Volatile.Read(ref _loginLoops) > 0;

    public string? CachedUsername => _loginInfoSetted && !string.IsNullOrWhiteSpace(_username) ? _username : (!string.IsNullOrWhiteSpace(Player.Username) && Player.Username != "loginInfo.strUsername" ? Player.Username : null);

    // Flash Objects Binding

    [ObjectBinding("serialCmd.servers")]
    private List<Server> _serverList = new();

    [ObservableProperty]
    [NotifyPropertyChangedRecipients]
    private List<Server> _cachedServers = new();

    // Flash Methods Binding

    [MethodCallBinding("login", RunMethodPre = true, GameFunction = true)]
    private void _login(string username, string password)
    {
        IsIntentionalLogout = false;
    }

    // The script timer clears IsIntentionalLogout whenever it sees the player in game, which it still can for a moment
    // after Logout() starts; it leaves the flag alone for this long after the call.
    private const int LogoutSettleMs = 5000;
    private long _logoutStartedAt = long.MinValue / 2;
    // Cancelled by Logout() while a relogin runs. Never disposed: a logout may cancel it just as the relogin ends.
    private CancellationTokenSource? _reloginStop;
    // Counts the calls to Logout(): one that comes after a relogin was asked for, but before it published _reloginStop,
    // had nothing to cancel, and the relogin finds it here.
    private int _logouts;
    public bool IsLogoutInProgress => Environment.TickCount64 - Interlocked.Read(ref _logoutStartedAt) < LogoutSettleMs;

    public void Logout()
    {
        Interlocked.Exchange(ref _logoutStartedAt, Environment.TickCount64);
        // Flag first: the game's logout() sends our own "%xt%zm%cmd%1%logout%", which the packet handler sees mid-call.
        // Unflagged it reads as a kick and starts auto relogin, whose first step stops the running script.
        IsIntentionalLogout = true;
        // A running Relogin clears that flag at each attempt, so it is stopped by its token. Async: the relogin must not
        // go on inside this call. Counted before the token is read; RunRelogin does the two in the opposite order.
        Interlocked.Increment(ref _logouts);
        _ = Volatile.Read(ref _reloginStop)?.CancelAsync();
        Flash.CallGameFunction("logout");
        StrongReferenceMessenger.Default.Send<LogoutRequestedMessage, int>(new(), (int)MessageChannels.GameEvents);
        DisconnectToLogin();
    }

    public void DisconnectForRelogin()
    {
        IsIntentionalLogout = false;
        DisconnectToLogin();
    }

    private void DisconnectToLogin()
    {
        try
        {
            Flash.Call("resetConnectionState");
        }
        catch { }

        try
        {
            if (IsConnected)
                Flash.CallGameFunction("sfc.disconnect");
        }
        catch { }

        try
        {
            Flash.Call("killLoginModals");
        }
        catch { }

        try
        {
            Flash.CallGameFunction("gotoAndPlay", "Login");
        }
        catch { }
    }

    [MethodCallBinding("connectTo", RunMethodPost = true, GameFunction = true)]
    private bool _connectIP(string ip)
    {
        IsIntentionalLogout = false;
        Wait.ForTrue(() => !Manager.ShouldExit && Player.Playing && Flash.IsWorldLoaded, Options.LoginTimeout / 100);
        return Player.Playing;
    }

    [MethodCallBinding("connectTo", RunMethodPost = true, GameFunction = true)]
    private bool _connectIP(string ip, int port)
    {
        IsIntentionalLogout = false;
        Wait.ForTrue(() => !Manager.ShouldExit && Player.Playing && Flash.IsWorldLoaded, Options.LoginTimeout / 100);
        return Player.Playing;
    }

    [MethodCallBinding("connectToServer", RunMethodPost = true)]
    private bool _connectToServer(string server)
    {
        IsIntentionalLogout = false;
        Wait.ForTrue(() => !Manager.ShouldExit && Player.Playing && Flash.IsWorldLoaded, Options.LoginTimeout / 100);
        return Player.Playing;
    }

    [ObjectBinding("sfc.isConnected", RequireNotNull = "sfc", Default = "false")]
    private bool _isConnected;

    public void Login()
    {
        IsIntentionalLogout = false;
        Login(Player.Username, Player.Password);
    }

    public async ValueTask<List<Server>> GetServers(bool forceUpdate = false)
    {
        if (CachedServers.Count > 0 && !forceUpdate)
            return CachedServers;

        try
        {
            string response = await ValidatedHttpExtensions.GetStringAsync(HttpClients.GetGHClient()
, $"http://content.aq.com/game/api/data/servers")
                .ConfigureAwait(false);

            List<Server>? servers = JsonConvert.DeserializeObject<List<Server>>(response);
            if (servers == null || servers.Count == 0)
                return new();

            CachedServers = servers;
            return CachedServers;
        }
        catch
        {
            return new();
        }
    }

    public void SetLoginInfo(string username, string password)
    {
        _username = username;
        _password = password;
        _loginInfoSetted = true;
    }

    public bool Reconnect(string serverName, int loginDelay = 2000)
    {
        Login(Player.Username, Player.Password);
        Thread.Sleep(loginDelay);
        return ((IScriptServers)this).Connect(serverName);
    }

    public bool Reconnect(Server server, int loginDelay = 2000)
    {
        Login(Player.Username, Player.Password);
        Thread.Sleep(loginDelay);
        return ((IScriptServers)this).Connect(server);
    }

    private void ReloginLog(string message)
    {
        Logger.ScriptLog($"[Relogin] {message}");
    }
    private static bool IsValidReloginServerData(Server server)
    {
        return !string.IsNullOrWhiteSpace(server.Name) && !string.IsNullOrWhiteSpace(server.IP);
    }

    private static bool IsServerFull(Server server)
    {
        return server.MaxPlayers > 0 && server.PlayerCount >= server.MaxPlayers;
    }

    private bool IsNonMemberAccount()
    {
        int loginUpgradeDays = Flash.GetGameObjectStatic<int>("objLogin.iUpgDays", int.MinValue);
        if (loginUpgradeDays != int.MinValue)
            return loginUpgradeDays < 0;

        int worldUpgradeDays = Flash.GetGameObject<int>("world.myAvatar.objData.iUpgDays", int.MinValue);
        if (worldUpgradeDays != int.MinValue)
            return worldUpgradeDays < 0;

        return false;
    }

    private static bool IsServerBlacklistedForRelogin(Server server, bool isNonMemberAccount)
    {
        if (!IsValidReloginServerData(server))
            return true;
        string serverName = server.Name ?? string.Empty;
        bool memberOnly = server.Upgrade && isNonMemberAccount;
        return !server.Online
            || serverName.Contains("Test", StringComparison.OrdinalIgnoreCase)
            || IsServerFull(server)
            || memberOnly;
    }

    private string? GetBlacklistReason(Server server)
    {
        if (!IsValidReloginServerData(server))
            return "invalid";
        if (!server.Online)
            return "offline";
        if ((server.Name ?? string.Empty).Contains("Test", StringComparison.OrdinalIgnoreCase))
            return "test server";
        if (IsServerFull(server))
            return "full";
        if (server.Upgrade && IsNonMemberAccount())
            return "member-only";
        return null;
    }

    private List<Server> BuildReloginCandidates()
    {
        List<Server> candidates = new();
        bool isNonMemberAccount = IsNonMemberAccount();
        AddReloginCandidates(candidates, CachedServers, isNonMemberAccount);
        AddReloginCandidates(candidates, ServerList, isNonMemberAccount);
        return candidates;
    }

    private void RefreshServersSync()
    {
        try
        {
            if (CachedServers.Count == 0)
            {
                GetServers(true).AsTask().GetAwaiter().GetResult();
                ReloginLog($"Refreshed server list ({CachedServers.Count} servers from API).");
            }
        }
        catch
        {
            ReloginLog("Failed to refresh server list; using existing cache.");
        }
    }

    private void AddReloginCandidates(List<Server> candidates, List<Server> source, bool isNonMemberAccount)
    {
        foreach (Server server in source)
        {
            if (IsServerBlacklistedForRelogin(server, isNonMemberAccount))
                continue;

            if (candidates.Exists(x => string.Equals(x.Name, server.Name, StringComparison.OrdinalIgnoreCase)))
                continue;

            candidates.Add(server);
        }
    }

    private static Server? FindByName(List<Server> candidates, string? serverName, bool exactMatch, HashSet<string>? attemptedServers = null)
    {
        if (string.IsNullOrWhiteSpace(serverName))
            return null;

        if (exactMatch)
        {
            return candidates.Find(x =>
                string.Equals(x.Name, serverName, StringComparison.OrdinalIgnoreCase)
                && (attemptedServers is null || !attemptedServers.Contains(x.Name ?? string.Empty)));
        }

        return candidates.Find(x =>
            (x.Name ?? string.Empty).Contains(serverName, StringComparison.OrdinalIgnoreCase)
            && (attemptedServers is null || !attemptedServers.Contains(x.Name ?? string.Empty)));
    }

    // Not on IScriptOption, so anything that isn't the concrete ScriptOption counts as off
    private bool ReloginFallbackEnabled => Options is ScriptOption { ReloginFallback: true };

    private Server? SelectReloginServer(string? preferredName = null, HashSet<string>? attemptedServers = null)
    {
        List<Server> candidates = BuildReloginCandidates();
        if (candidates.Count == 0)
            return null;

        HashSet<string> triedServers = attemptedServers ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!ReloginFallbackEnabled)
        {
            // Without the Relogin Fallback option there is no hop to whichever server is free: the preferred and
            // Relogin Server picks are retried even after a failed attempt, and null makes the caller wait and retry
            Server? preferredServer = FindByName(candidates, preferredName, true);
            if (preferredServer is null && Options.AutoReloginAny)
                preferredServer = candidates.Find(x => x.IP != LastIP && !triedServers.Contains(x.Name ?? string.Empty));
            return preferredServer ?? FindByName(candidates, Options.ReloginServer, true);
        }

        Server? selectedServer = FindByName(candidates, preferredName, true, triedServers);
        if (selectedServer is not null)
            return selectedServer;

        if (Options.AutoReloginAny)
        {
            selectedServer = candidates.Find(x => x.IP != LastIP && !triedServers.Contains(x.Name ?? string.Empty));
            if (selectedServer is not null)
                return selectedServer;
        }

        selectedServer = FindByName(candidates, Options.ReloginServer, true, triedServers);
        if (selectedServer is not null)
            return selectedServer;

        selectedServer = candidates.Find(x => !triedServers.Contains(x.Name ?? string.Empty));
        if (selectedServer is not null)
            return selectedServer;

        if (attemptedServers is not null)
            attemptedServers.Clear();

        selectedServer = FindByName(candidates, preferredName, true);
        if (selectedServer is not null)
            return selectedServer;

        if (Options.AutoReloginAny)
        {
            selectedServer = candidates.Find(x => x.IP != LastIP);
            if (selectedServer is not null)
                return selectedServer;
        }

        selectedServer = FindByName(candidates, Options.ReloginServer, true);
        if (selectedServer is not null)
            return selectedServer;

        return candidates[0];
    }

    private Server? SelectReloginServerByName(string serverName, bool exactMatch, HashSet<string>? attemptedServers = null)
    {
        List<Server> candidates = BuildReloginCandidates();
        Server? selectedServer = FindByName(candidates, serverName, exactMatch, attemptedServers);
        if (selectedServer is not null)
            return selectedServer;

        return SelectReloginServer(serverName, attemptedServers);
    }

    public bool Relogin(Server? server = null)
    {
        int logoutsBefore = Volatile.Read(ref _logouts);
        RefreshServersSync();
        Server? reloginServer = server;
        if (reloginServer is not null)
        {
            string? blacklistReason = GetBlacklistReason(reloginServer);
            if (blacklistReason is not null)
            {
                ReloginLog($"Skipping requested server {reloginServer.Name} ({blacklistReason}).");
                reloginServer = null;
            }
        }

        if (reloginServer is null)
            reloginServer = SelectReloginServer();
        if (reloginServer is null)
        {
            ReloginLog("No eligible relogin server found.");
            return false;
        }

        return ReloginIP(reloginServer.IP, logoutsBefore);
    }

    public bool ReloginIP(string ip) => ReloginIP(ip, Volatile.Read(ref _logouts));

    private bool ReloginIP(string ip, int logoutsBefore)
    {
        if (string.IsNullOrWhiteSpace(ip))
        {
            ReloginLog("Cannot relogin: empty server IP.");
            return false;
        }

        return RunRelogin(logoutsBefore, stop =>
        {
            ReloginLog($"Relogging using IP {ip}.");
            StrongReferenceMessenger.Default.Send<LogoutRequestedMessage, int>(new(), (int)MessageChannels.GameEvents);

            if (stop.WaitHandle.WaitOne(2000))
                stop.ThrowIfCancellationRequested();
            StrongReferenceMessenger.Default.Send<LogoutMessage, int>((int)MessageChannels.GameEvents);
            DisconnectForRelogin();

            Stats.Relogins++;
            if (_loginInfoSetted)
                Login(_username, _password);
            else
                Login(Player.Username, Player.Password);

            ReloginLog($"Waiting for server list screen before connecting to IP {ip}...");
            if (!WaitForServerListReady(stop).GetAwaiter().GetResult())
            {
                ReloginLog($"Authentication timed out or froze while connecting to IP {ip}.");
                return false;
            }

            Thread.Sleep(100);
            stop.ThrowIfCancellationRequested();
            try { Flash.Call("loadPolicyFile", ip, 5588); } catch { }
            try { Flash.Call("killLoginModals"); } catch { }
            ConnectIP(ip);

            Wait.ForTrue(() => stop.IsCancellationRequested || (Player.Playing && Flash.IsWorldLoaded), Options.LoginTimeout / 100);
            stop.ThrowIfCancellationRequested();
            bool connected = Player.Playing;
            ReloginLog(connected ? "Relogin by IP successful." : "Relogin by IP failed.");
            return connected;
        });
    }

    public bool Relogin(string serverName)
    {
        int logoutsBefore = Volatile.Read(ref _logouts);
        RefreshServersSync();
        Server? requestedServer = CachedServers.Find(x => (x.Name ?? string.Empty).Contains(serverName, StringComparison.OrdinalIgnoreCase))
            ?? ServerList.Find(x => (x.Name ?? string.Empty).Contains(serverName, StringComparison.OrdinalIgnoreCase));
        if (requestedServer is not null)
        {
            string? blacklistReason = GetBlacklistReason(requestedServer);
            if (blacklistReason is not null)
                ReloginLog($"Server {requestedServer.Name} is excluded ({blacklistReason}), selecting fallback.");
        }

        Server? server = SelectReloginServerByName(serverName, false) ?? SelectReloginServer();
        if (server is null)
        {
            ReloginLog("No eligible relogin server found.");
            return false;
        }

        return RunRelogin(logoutsBefore, stop =>
        {
            ReloginLog($"Relogging on server {server.Name} [{server.PlayerCount}/{server.MaxPlayers}].");
            StrongReferenceMessenger.Default.Send<LogoutRequestedMessage, int>(new(), (int)MessageChannels.GameEvents);
            StrongReferenceMessenger.Default.Send<LogoutMessage, int>((int)MessageChannels.GameEvents);
            DisconnectForRelogin();
            Stats.Relogins++;

            if (_loginInfoSetted)
                Login(_username, _password);
            else
                Login(Player.Username, Player.Password);

            ReloginLog($"Waiting for server list screen before connecting to {server.Name}...");
            if (!WaitForServerListReady(stop).GetAwaiter().GetResult())
            {
                ReloginLog($"Authentication timed out or froze while connecting to {server.Name}.");
                return false;
            }

            Thread.Sleep(100);
            stop.ThrowIfCancellationRequested();
            int port = server.Port > 0 ? server.Port : 5588;
            try { Flash.Call("loadPolicyFile", server.IP, port); } catch { }
            try { Flash.Call("killLoginModals"); } catch { }
            ConnectToServer(JsonConvert.SerializeObject(server));

            bool connected = WaitForGameEntry(stop).GetAwaiter().GetResult();
            stop.ThrowIfCancellationRequested();
            if (!connected && !IsIntentionalLogout && !Manager.ShouldExit)
            {
                // The game server often refuses an account whose previous session just ended
                ReloginLog($"Could not enter {server.Name} yet; trying again.");
                DisconnectForRelogin();
                using CancellationTokenSource retryLimit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                retryLimit.CancelAfter(_reloginRetryLimit);
                connected = Task.Run(() => EnsureLogin(server.Name, retryLimit.Token)).GetAwaiter().GetResult();
                stop.ThrowIfCancellationRequested();
            }
            ReloginLog(connected ? $"Relogin successful on {server.Name}." : $"Relogin failed on {server.Name}.");
            return connected;
        });
    }

    // Every relogin runs through here: one at a time, stopped by Logout(), with auto relogin off meanwhile.
    // logoutsBefore: _logouts when the relogin was asked for, before the server list was read.
    private bool RunRelogin(int logoutsBefore, Func<CancellationToken, bool> relogin)
    {
        // Claimed atomically: a second relogin, or one started while another login runs, would log out the first one's
        // session, and its AutoRelogin save and restore could leave auto relogin off.
        if (Interlocked.Increment(ref _loginLoops) > 1)
        {
            Interlocked.Decrement(ref _loginLoops);
            ReloginLog("Another login is already running; not starting a relogin.");
            return false;
        }
        CancellationTokenSource stop = new();
        bool? autoRelogSwitch = null;
        try
        {
            // A full fence: either Logout() sees this token, or its count is seen here.
            Interlocked.Exchange(ref _reloginStop, stop);
            if (Volatile.Read(ref _logouts) != logoutsBefore)
            {
                stop.Cancel();
                stop.Token.ThrowIfCancellationRequested();
            }
            autoRelogSwitch = Options.AutoRelogin;
            Options.AutoRelogin = false;
            return relogin(stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            ReloginLog("Logged out during the relogin; not logging in again.");
            return false;
        }
        finally
        {
            Volatile.Write(ref _reloginStop, null);
            // The attempts cleared the flag; without it auto relogin would undo the logout.
            if (stop.IsCancellationRequested)
                IsIntentionalLogout = true;
            Interlocked.Decrement(ref _loginLoops);
            if (autoRelogSwitch is { } autoRelogin)
                Options.AutoRelogin = autoRelogin;
        }
    }

    public bool EnsureRelogin(string serverName)
    {
        return Task.Run(() => EnsureRelogin(serverName, CancellationToken.None)).GetAwaiter().GetResult();
    }

    // Counted from the start: the server list is read before EnsureLogin counts the loop, and a Login All or a relogin
    // must not start in between.
    public Task<bool> EnsureRelogin(CancellationToken token) => CountLoginLoop(() => EnsureReloginCore(token));

    public Task<bool> EnsureRelogin(string serverName, CancellationToken token) => CountLoginLoop(() => EnsureReloginCore(serverName, token));

    private async Task<bool> CountLoginLoop(Func<Task<bool>> run)
    {
        Interlocked.Increment(ref _loginLoops);
        try
        {
            return await run();
        }
        finally
        {
            Interlocked.Decrement(ref _loginLoops);
        }
    }

    private async Task<bool> EnsureReloginCore(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IsIntentionalLogout = false;
        await GetServers(true);
        token.ThrowIfCancellationRequested();
        Server? server = SelectReloginServer();
        string? preferredName = server?.Name;
        if (server is null)
        {
            if (ReloginFallbackEnabled)
            {
                ReloginLog("No eligible servers available for auto relogin.");
                return false;
            }

            // Without the fallback the Relogin Server being full or offline is expected: keep trying for it
            preferredName = Options.ReloginServer;
            ReloginLog($"Relogin server {preferredName} is not eligible right now; retrying until it is or the tries run out.");
        }
        else
        {
            ReloginLog($"Auto relogin started. Preferred server: {server.Name}.");
        }

        return await EnsureLogin(preferredName, token);
    }

    private async Task<bool> EnsureReloginCore(string serverName, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IsIntentionalLogout = false;
        await GetServers(true);
        token.ThrowIfCancellationRequested();
        Server? server = SelectReloginServerByName(serverName, true) ?? SelectReloginServer();
        if (server is null && ReloginFallbackEnabled)
        {
            ReloginLog($"No eligible servers available for requested relogin target {serverName}.");
            return false;
        }

        // Without the fallback the requested server stays the target for every retry, eligible now or not
        string? preferredName = ReloginFallbackEnabled ? server?.Name : serverName;
        if (server is null)
            ReloginLog($"Requested relogin target {serverName} is not eligible right now; retrying until it is or the tries run out.");
        else
            ReloginLog($"Auto relogin started for target {serverName}. Preferred server: {server.Name}.");

        return await EnsureLogin(preferredName, token);
    }

    private async Task WaitReloginDelay(CancellationToken token)
    {
        if (Options.ReloginTryDelay <= 0)
            return;

        try
        {
            int jitter = Random.Shared.Next(400, 1000);
            await Task.Delay(Options.ReloginTryDelay + jitter, token);
        }
        catch { }
    }

    private async Task<bool> WaitForServerListReady(CancellationToken token)
    {
        // Enforce a hard watchdog limit (max 15 seconds) so client never hangs indefinitely on server list
        int timeoutMs = Math.Min(15000, Options.LoginTimeout > 0 ? Options.LoginTimeout : 15000);
        using CancellationTokenSource waitServerList = new(timeoutMs);
        try
        {
            while (!token.IsCancellationRequested && !Manager.ShouldExit && !waitServerList.IsCancellationRequested)
            {
                // Early modal check: detect error dialogs ("Account already logged in", "Invalid username", "Connection lost")
                string? modalText = Flash.Call<string>("getActiveModalMessage");
                if (!string.IsNullOrWhiteSpace(modalText) && modalText != "null")
                {
                    string trimmedModal = modalText.Trim();
                    if (trimmedModal.Contains("banned", StringComparison.OrdinalIgnoreCase) ||
                        trimmedModal.Contains("disabled", StringComparison.OrdinalIgnoreCase))
                    {
                        ReloginLog($"FATAL: Account lockout detected ('{trimmedModal}'). Halting auto re-login loop.");
                        IsIntentionalLogout = true;
                        _accountLockoutDetected = true;
                        throw new OperationCanceledException($"Account lockout: {trimmedModal}");
                    }

                    ReloginLog($"Login modal warning detected: '{trimmedModal}'. Clearing dialog.");
                    try { Flash.Call("killLoginModals"); } catch { }
                    return false;
                }

                bool loginVisible = Flash.GetGameObject<bool>("mcLogin.visible", false);
                bool serverListExists = !Flash.IsNull("mcLogin.sl.iList");
                int serverEntries = Flash.GetGameObject<int>("mcLogin.sl.iList.numChildren", 0);
                if (loginVisible && serverListExists && serverEntries > 0 && ServerList.Exists(IsValidReloginServerData))
                {
                    try { Flash.Call("loadPolicyFiles"); } catch { }
                    return true;
                }

                await Task.Delay(250, token);
            }
        }
        catch { }
        token.ThrowIfCancellationRequested();
        if (_accountLockoutDetected)
            return false;

        bool finalLoginVisible = Flash.GetGameObject<bool>("mcLogin.visible", false);
        bool finalServerListExists = !Flash.IsNull("mcLogin.sl.iList");
        int finalServerEntries = Flash.GetGameObject<int>("mcLogin.sl.iList.numChildren", 0);
        bool success = finalLoginVisible && finalServerListExists && finalServerEntries > 0 && ServerList.Exists(IsValidReloginServerData);
        if (success)
        {
            try { Flash.Call("loadPolicyFiles"); } catch { }
        }
        else if (Player.Playing)
        {
            // Already in game (another login got there first): resetting the login UI now would kick that session.
            ReloginLog("Server list screen not shown because the player is already in game.");
        }
        else if (!_accountLockoutDetected)
        {
            ReloginLog("Server list screen failed to load (authentication timeout or modal lock). Resetting login UI.");
            try
            {
                Flash.Call("killLoginModals");
                Flash.Call("resetConnectionState");
                Flash.CallGameFunction("gotoAndPlay", "Login");
            }
            catch { }
        }
        return success;
    }

    private async Task<bool> EnsureLogin(string? preferredName, CancellationToken token)
    {
        Interlocked.Increment(ref _loginLoops);
        try
        {
            bool waited = !_loginGate.Wait(0);
            if (waited)
            {
                ReloginLog("Another login is in progress; waiting for it to finish.");
                await _loginGate.WaitAsync(token);
            }

            try
            {
                // A fresh request clears an old lockout. One that queued behind a loop which found a lockout must not:
                // it would retry the locked account, or (reset before the wait) hide the lockout from the running loop.
                if (!waited)
                {
                    _accountLockoutDetected = false;
                }
                else if (_accountLockoutDetected)
                {
                    ReloginLog("The previous login found an account lockout; not retrying.");
                    return false;
                }

                if (Player.Playing)
                {
                    ReloginLog("Already in game; waiting for the world to load.");
                    return await WaitForWorldLoaded(token);
                }

                return await RunLoginAttempts(preferredName, token);
            }
            finally
            {
                _loginGate.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref _loginLoops);
        }
    }

    private async Task<bool> RunLoginAttempts(string? preferredName, CancellationToken token)
    {
        int tries = 0;
        int preferredFailures = 0;
        HashSet<string> attemptedServers = new(StringComparer.OrdinalIgnoreCase);
        string? preferredServerName = preferredName;
        try
        {
            while (!token.IsCancellationRequested && !Manager.ShouldExit && !_accountLockoutDetected && !Player.Playing && tries < Options.ReloginTries)
            {
                tries++;
                await GetServers(true);
                token.ThrowIfCancellationRequested();
                ReloginLog($"Attempt {tries}/{Options.ReloginTries}: refreshed server list ({CachedServers.Count} servers).");

                Server? targetServer = SelectReloginServer(preferredServerName, attemptedServers);
                if (targetServer is null)
                {
                    ReloginLog($"Attempt {tries}/{Options.ReloginTries}: no eligible servers available.");
                    if (tries < Options.ReloginTries)
                        await WaitReloginDelay(token);
                    continue;
                }
                attemptedServers.Add(targetServer.Name ?? string.Empty);

                ReloginLog($"Attempt {tries}/{Options.ReloginTries}: trying {targetServer.Name} [{targetServer.PlayerCount}/{targetServer.MaxPlayers}].");

                // Teardown previous session and enforce ghost session backoff on retries
                if (IsConnected || tries > 1)
                {
                    DisconnectForRelogin();
                    int backoffMs = Options.SafeRelogin
                        ? Math.Max(10000 + (tries - 2) * 3000, Options.ReloginTryDelay)
                        : Math.Max(4000, Options.ReloginTryDelay);
                    ReloginLog($"Waiting {backoffMs / 1000.0:F1}s ghost session backoff before attempt {tries}...");
                    await Task.Delay(backoffMs, token);
                }

                if (_loginInfoSetted)
                    Login(_username, _password);
                else
                    Login();

                ReloginLog($"Attempt {tries}/{Options.ReloginTries}: waiting for server list screen.");
                if (!await WaitForServerListReady(token))
                {
                    ReloginLog($"Attempt {tries}/{Options.ReloginTries}: server list screen not ready.");
                    // The login screen, not the server, failed: the preferred server stays the target.
                    LeavePreferredServer(serverFailed: false, connected: false);
                    if (tries < Options.ReloginTries)
                        await WaitReloginDelay(token);
                    continue;
                }

                token.ThrowIfCancellationRequested();

                // Pre-connection security policy & modal cleanup
                int port = targetServer.Port > 0 ? targetServer.Port : 5588;
                try { Flash.Call("loadPolicyFile", targetServer.IP, port); } catch { }
                try { Flash.Call("killLoginModals"); } catch { }

                bool clicked = Flash.Call<bool>("clickServer", targetServer.Name);
                if (!clicked)
                {
                    ReloginLog($"Server {targetServer.Name} button not clickable in UI, initiating direct bridge connection to {targetServer.IP}:{port}...");
                    bool connectedDirect = false;
                    try
                    {
                        Flash.Call("connectToServer", JsonConvert.SerializeObject(targetServer));
                        connectedDirect = true;
                    }
                    catch { }

                    if (!connectedDirect)
                    {
                        if (targetServer.Port > 0)
                            ConnectIP(targetServer.IP, targetServer.Port);
                        else
                            ConnectIP(targetServer.IP);
                    }
                }

                Stopwatch loginTime = Stopwatch.StartNew();
                if (await WaitForGameEntry(token))
                {
                    ReloginLog($"Connected successfully to {targetServer.Name}. World loaded.");
                    return true;
                }

                bool connectedAtFailure = IsConnected || _entryConnected;
                ReloginLog($"Attempt {tries}/{Options.ReloginTries} failed on {targetServer.Name} after {loginTime.Elapsed.TotalSeconds:F0}s ({(connectedAtFailure ? "connected, but the game did not finish loading" : "not connected")}; game says: {_loginStatus}). Watchdog aborting attempt.");
                LeavePreferredServer(serverFailed: true, connected: connectedAtFailure);
                DisconnectForRelogin();

                if (tries < Options.ReloginTries)
                    await WaitReloginDelay(token);

                // One failed login says little about the server, and another server separates the account from its
                // army: the preferred one gets more attempts first (see KeepPreferredServer).
                void LeavePreferredServer(bool serverFailed, bool connected)
                {
                    if (!ReloginFallbackEnabled)
                        return;

                    if (!string.Equals(targetServer.Name, preferredServerName, StringComparison.OrdinalIgnoreCase))
                    {
                        preferredServerName = null;
                        return;
                    }

                    if (serverFailed)
                        preferredFailures++;
                    if (KeepPreferredServer(preferredFailures, Options.ReloginTries, connected))
                        attemptedServers.Remove(targetServer.Name ?? string.Empty);
                    else
                    {
                        ReloginLog($"Leaving {targetServer.Name} after {preferredFailures} failed logins; trying another server.");
                        preferredServerName = null;
                    }
                }
            }
        }
        catch { }

        if (Player.Playing)
            return await WaitForWorldLoaded(token);

        if (!_accountLockoutDetected)
            ReloginLog("Unable to reconnect within configured retries.");
        return false;
    }

    // Whether the last WaitForGameEntry reached the game server, also when the connection dropped later.
    private bool _entryConnected;

    private static readonly TimeSpan _connectLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _worldLoadLimit = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan _reloginRetryLimit = TimeSpan.FromMinutes(2);

    // More tries on a server that is listed as online but dead would only keep the account out of the game.
    private const int MaxPreferredFailures = 4;

    /// <summary>
    /// Whether Relogin Fallback tries the preferred server again after <paramref name="failuresOnPreferred"/> failed
    /// logins on it. A connection that never came up ("Connecting to game server...") is usually the server being busy
    /// for a moment: it keeps the preferred server for up to four tries, but never for the last one. On 2026-12-17 three of seven Army accounts
    /// left Twilly for Twig after two such failures, and the Army could not reach them. A connection that came up but
    /// never loaded the game keeps the old limit of two tries.
    /// </summary>
    public static bool KeepPreferredServer(int failuresOnPreferred, int reloginTries, bool connected)
        => failuresOnPreferred < (connected ? 2 : Math.Clamp(reloginTries - 1, 2, MaxPreferredFailures));

    /// <summary>
    /// Whether a login that has taken <paramref name="elapsed"/> may go on. Without a connection to the game server
    /// another attempt is better. With one the game is loading, which takes long on a PC that runs many clients:
    /// aborting there throws the progress away, and the next attempt is no faster.
    /// </summary>
    public static bool IsLoginWaitAllowed(TimeSpan elapsed, bool isConnected, int loginTimeoutMs)
    {
        if (!isConnected)
            return elapsed < _connectLimit;

        TimeSpan chosen = TimeSpan.FromMilliseconds(loginTimeoutMs);
        return elapsed < (chosen > _worldLoadLimit ? chosen : _worldLoadLimit);
    }

    /// <summary>Waits for a login that was sent to a game server to end in the game, or to fail.</summary>
    private async Task<bool> WaitForGameEntry(CancellationToken token)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        _loginStatus = string.Empty;
        bool wasConnected = false;
        _entryConnected = false;
        TimeSpan? lostAt = null;
        try
        {
            while (!(Player.Playing && Flash.IsWorldLoaded) && !token.IsCancellationRequested && !Manager.ShouldExit)
            {
                bool connected = IsConnected;
                // Once connected the loading limit applies: a short drop gets the grace below, not the connect limit.
                if (!IsLoginWaitAllowed(elapsed.Elapsed, connected || wasConnected, Options.LoginTimeout))
                    break;

                if (connected)
                {
                    wasConnected = _entryConnected = true;
                    lostAt = null;
                }
                else if (wasConnected)
                {
                    lostAt ??= elapsed.Elapsed;
                    if (elapsed.Elapsed - lostAt > TimeSpan.FromSeconds(2))
                    {
                        ReloginLog("The server closed the connection during the login.");
                        break;
                    }
                }

                string connDetail = Flash.IsNull("mcConnDetail.stage") ? "null" : (Flash.GetGameObject("mcConnDetail.txtDetail.text", "null") ?? "null");
                _loginStatus = connDetail;
                if (connDetail.Contains("lost") || connDetail.Contains("banned") || connDetail.Contains("closed"))
                {
                    ReloginLog($"Connection dropped during world entry: {connDetail}");
                    break;
                }
                await Task.Delay(250, token);
            }
        }
        catch { }

        return Player.Playing && Flash.IsWorldLoaded;
    }

    // Playing turns true before the world is loaded; success means a script can start, so wait for both.
    private async Task<bool> WaitForWorldLoaded(CancellationToken token)
    {
        Stopwatch loadTime = Stopwatch.StartNew();
        try
        {
            while (Player.Playing && !Flash.IsWorldLoaded && IsLoginWaitAllowed(loadTime.Elapsed, IsConnected, Options.LoginTimeout) && !token.IsCancellationRequested)
                await Task.Delay(250, token);
        }
        catch { }

        bool loaded = Player.Playing && Flash.IsWorldLoaded;
        if (!loaded)
            ReloginLog("In game, but the world did not finish loading.");
        return loaded;
    }
}