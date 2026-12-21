using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using Material.Icons;
using Newtonsoft.Json.Linq;
using Material.Icons.Avalonia;
using Skua.App.Avalonia.Services;
using Skua.App.Avalonia.ViewModels;
using Skua.App.Avalonia.ViewModels.MainMenu;
using Skua.Core.Interfaces;
using Skua.Core.Models.Servers;
using Skua.Core.Messaging;
using System;
using System.Collections.Specialized;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Linq;
using Skua.Core.Interfaces.ViewModels;
using System.Threading.Tasks;
using System.Text.Json;
using Skua.Core.AppStartup;

#if IS_WINDOWS
using Avalonia.Input;
using AxShockwaveFlashObjects;
using System.Runtime.Versioning;
#endif

namespace Skua.App.Avalonia.Views;

public partial class MainWindow : Window
{
#if IS_WINDOWS
    public delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, IntPtr dwRefData);
    
    [DllImport("comctl32.dll", SetLastError = true)]
    public static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    public static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    public static extern bool SetWindowText(IntPtr hWnd, string lpString);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    private const int WM_NCACTIVATE = 0x0086;
    private const int WM_NCHITTEST = 0x0084;
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;
    private const int WM_WINDOWPOSCHANGED = 0x0047;
    private const int WM_DPICHANGED = 0x02E0;
    private const int WM_GETDPISCALEDSIZE = 0x02E4;
    private const int WM_SKUA_CHILD_DPICHANGED = 0x0400 + 441;

    private SubclassProc? _subclassProc;
    private bool _scalingCheckQueued;
#endif
    private const int WM_SKUA_JUMP_MAP = 0x0400 + 449;
    private const int WM_SKUA_SET_OPTION = 0x0400 + 450;
    private const int WM_SKUA_LOAD_SCRIPT = 0x0400 + 453;
    private const int WM_SKUA_START_SCRIPT = 0x0400 + 445;
    private const int WM_SKUA_STOP_SCRIPT = 0x0400 + 446;
    private const int WM_SKUA_ARMY_SCHEDULER = 0x0400 + 454;
    private const int WM_SKUA_ARMY_SCHEDULER_STOP = 0x0400 + 455;
    private const int WM_SKUA_CHECK_LOGIN = 0x0400 + 456;
    private const int WM_SKUA_JUMP_PLAYER = 0x0400 + 457;
    private const int WM_SKUA_JUMP_HOUSE = 0x0400 + 464;
    private const int WM_SKUA_LOGIN = 0x0400 + 447;
    private const int WM_SKUA_GRIDVIEW = 0x0400 + 444;
    private const int WM_SKUA_AUTO_ATTACK = 0x0400 + 459;
    private const int WM_SKUA_OPEN_BANK = 0x0400 + 460;
    private const int WM_SKUA_CHANGE_SERVER = 0x0400 + 465;
    private const int WM_SKUA_CHILD_OPTION = 0x0400 + 466;
    private const int WM_SKUA_SAVE_LOGS = 0x0400 + 467;
    // Set while applying an option the host sent, so it isn't echoed back (host and tabs would ping-pong).
    private bool _applyingHostOption;

    private static readonly TimeSpan MetricRefreshInterval = TimeSpan.FromSeconds(1);

    private readonly IFlashUtil _flash;
    private readonly IScriptOption _options;
    private readonly SkuaStartupHandler _startup;
    private readonly MainMenuViewModel _mainMenuVm;
    private readonly MainViewModel _mainViewModel;
    private MenuItem? _pluginsMenuItem;
    private DispatcherTimer? _tabTitleSyncTimer;
    private bool _isFlashLoaded;
    private bool _isTitleBarPermanentlyHidden = false;
    private const int LimitedFps = 2;
    private bool _isHiddenTab;
    // What the game was set to before it was limited (hidden tab or headless mode); null when it wasn't changed.
    private int? _ownFps;
    private string? _ownQuality;

    private bool IsGraphicsLimited => _isHiddenTab || _options.HeadlessMode;

    private void SetHiddenTab(bool hidden)
    {
        if (hidden == _isHiddenTab)
            return;

        _isHiddenTab = hidden;
        UpdateGraphicsLimit();
        if (hidden)
            Skua.Core.Utils.MemoryUtils.TrimWorkingSet();
    }

    /// <summary>
    /// Applies or lifts the graphics limit after the tab was hidden or shown, or headless mode was switched. Both
    /// share one limit, so the account's own frame rate and quality are saved once and given back when neither applies.
    /// </summary>
    private void UpdateGraphicsLimit()
    {
        if (IsGraphicsLimited)
        {
            LimitGraphics();
            return;
        }

        try
        {
            if (_ownFps is { } fps)
                _flash.SetGameObject("stage.frameRate", fps);
            if (_ownQuality is { } quality)
                _flash.SetGameObject("stage.quality", quality);
        }
        catch { }
        _ownFps = null;
        _ownQuality = null;
    }

    /// <summary>
    /// Limits how much a client behind another tab, or in headless mode, draws. A client the user can see always keeps
    /// the account's own graphics settings. Also runs every second: the game goes back to its own frame rate and
    /// quality on a login and when its settings change, and that newer setting is the one given back later.
    /// </summary>
    private void LimitGraphics()
    {
        if (!IsGraphicsLimited)
            return;

        try
        {
            int fps = _flash.GetGameObject<int>("stage.frameRate");
            if (fps > LimitedFps)
            {
                _ownFps = fps;
                _flash.SetGameObject("stage.frameRate", LimitedFps);
            }

            if (_flash.GetGameObject<string>("stage.quality") is { Length: > 0 } quality
                && !quality.Equals("LOW", StringComparison.OrdinalIgnoreCase))
            {
                _ownQuality = quality;
                _flash.SetGameObject("stage.quality", "LOW");
            }
        }
        catch { }
    }

    public void HideTitleBar()
    {
        _isTitleBarPermanentlyHidden = true;
        var titleBar = this.FindControl<global::Avalonia.Controls.Control>("TitleBar");
        if (titleBar != null)
        {
            titleBar.IsVisible = false;
        }
        
        this.ExtendClientAreaToDecorationsHint = false;
    }

    public MainWindow()
    {
        InitializeComponent();
        ResizeGripOverlay.IsVisible = HotKeys.HostHwnd == IntPtr.Zero;
        // The resize gutter around the game only serves a standalone window; in a tab it is dead space.
        if (HotKeys.HostHwnd != IntPtr.Zero)
            FlashHost.Margin = new global::Avalonia.Thickness(0);
        _mainViewModel = Ioc.Default.GetRequiredService<MainViewModel>();
        _mainMenuVm = Ioc.Default.GetRequiredService<MainMenuViewModel>();
        _flash = Ioc.Default.GetRequiredService<IFlashUtil>();
        _options = Ioc.Default.GetRequiredService<IScriptOption>();
        _startup = Ioc.Default.GetRequiredService<SkuaStartupHandler>();
        _options.PropertyChanged += (s, e) =>
        {
            // The tab host keeps Army Control's Show FPS checkbox; tell it when this tab changes ShowFPS itself.
            if (e.PropertyName == nameof(IScriptOption.ShowFPS) && !_applyingHostOption && HotKeys.HostHwnd != IntPtr.Zero)
                PostMessage(HotKeys.HostHwnd, WM_SKUA_CHILD_OPTION, new IntPtr(11), new IntPtr(_options.ShowFPS ? 1 : 0));
        };
        
        DataContext = _mainViewModel;
        Skua.Shared.Avalonia.Controls.Shell.WindowTitleBar.SetArtworkPath(Ioc.Default.GetRequiredService<ISettingsService>().GetShared().TitleBarArtworkPath);
        MainMenuBar.DataContext = _mainMenuVm;
        ConfigureMainMenu();
        RegisterLifecycleHandlers();
        
        #if IS_WINDOWS
        RegisterMessages();
        #endif
    }

    private void ConfigureMainMenu()
    {
        BuildMainMenu();
        _mainMenuVm.MainMenuItems.CollectionChanged += MainMenuItemsChanged;
        if (_mainMenuVm.Plugins is System.Collections.Specialized.INotifyCollectionChanged notifyPlugins)
        {
            notifyPlugins.CollectionChanged += (s, e) => Dispatcher.UIThread.Post(BuildMainMenu);
        }
    }

    private void MainMenuItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(BuildMainMenu);
    }

    private void BuildMainMenu()
    {
        MainMenuControl.Items.Clear();
        foreach (MainMenuItemViewModel item in _mainMenuVm.MainMenuItems)
            MainMenuControl.Items.Add(CreateMainMenuItem(item, isTopLevel: true));
    }

    private global::Avalonia.Controls.MenuItem CreateMainMenuItem(IMainMenuItemViewModel viewModel, bool isTopLevel = false)
    {
        global::Avalonia.Controls.MenuItem menuItem = new()
        {
            Command = viewModel.Command
        };

        if (isTopLevel)
        {
            menuItem.Classes.Add("top-nav-item");
            MaterialIconKind? iconKind = viewModel.Header switch
            {
                "Scripts" => MaterialIconKind.ScriptTextOutline,
                "Options" => MaterialIconKind.CogOutline,
                "Tools & Helpers" => MaterialIconKind.WrenchOutline,
                "Combat" => MaterialIconKind.SwordCross,
                "Bank" => MaterialIconKind.BankOutline,
                "Diagnostics" => MaterialIconKind.BugOutline,
                "Plugins" => MaterialIconKind.PuzzleOutline,
                _ => null
            };

            if (iconKind.HasValue)
            {
                var icon = new MaterialIcon
                {
                    Kind = iconKind.Value,
                    Width = 14,
                    Height = 14,
                    VerticalAlignment = VerticalAlignment.Center
                };
                icon[!MaterialIcon.ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaTextBrush");

                var text = new TextBlock
                {
                    Text = viewModel.Header,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontWeight = FontWeight.SemiBold,
                    FontSize = 12
                };
                menuItem.Header = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { icon, text }
                };
            }
            else
            {
                menuItem.Header = viewModel.Header;
            }
        }
        else
        {
            MaterialIconKind? subIconKind = viewModel.Header switch
            {
                "Script Loader" => MaterialIconKind.ScriptOutline,
                "Scheduler" => MaterialIconKind.CalendarClock,
                "Game" => MaterialIconKind.GamepadVariantOutline,
                "Application" => MaterialIconKind.ApplicationCogOutline,
                "CoreBots" => MaterialIconKind.RobotOutline,
                "Application Themes" => MaterialIconKind.PaletteOutline,
                "HotKeys" => MaterialIconKind.KeyboardOutline,
                "Loadouts Manager" => MaterialIconKind.AccountSwitchOutline,
                "Fast Travel" => MaterialIconKind.CompassOutline,
                "Loader" => MaterialIconKind.DownloadOutline,
                "Grabber" => MaterialIconKind.HandBackRightOutline,
                "Current Drops" => MaterialIconKind.GiftOutline,
                "Junk Items" => MaterialIconKind.DeleteSweepOutline,
                "Calendar" => MaterialIconKind.CalendarMonth,
                "Skills" => MaterialIconKind.LightningBoltOutline,
                "Stats" => MaterialIconKind.ChartLine,
                "Notification Center" => MaterialIconKind.BellOutline,
                "Runtime" => MaterialIconKind.PlayNetworkOutline,
                "Logs" => MaterialIconKind.FileDocumentOutline,
                "Console" => MaterialIconKind.Console,
                "Spammer" => MaterialIconKind.SendClockOutline,
                "Logger" => MaterialIconKind.TextSearch,
                "Interceptor" => MaterialIconKind.ShieldBugOutline,
                _ => null
            };

            if (subIconKind.HasValue)
            {
                var subIcon = new MaterialIcon
                {
                    Kind = subIconKind.Value,
                    Width = 14,
                    Height = 14,
                    VerticalAlignment = VerticalAlignment.Center
                };
                subIcon[!MaterialIcon.ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaMutedTextBrush");
                menuItem.Icon = subIcon;
            }
            menuItem.Header = viewModel.Header;
        }

        if (viewModel.Header == "Plugins")
        {
            foreach (IMainMenuItemViewModel subItem in _mainMenuVm.Plugins)
                menuItem.Items.Add(CreateMainMenuItem(subItem, isTopLevel: false));
        }
        else if (viewModel.SubItems != null && viewModel.SubItems.Any())
        {
            foreach (IMainMenuItemViewModel subItem in viewModel.SubItems)
                menuItem.Items.Add(CreateMainMenuItem(subItem, isTopLevel: false));
        }

        return menuItem;
    }

    #if IS_WINDOWS
    private void RegisterMessages()
    {
        WeakReferenceMessenger.Default.Register<MainWindow, FlashChangedMessage<AxShockwaveFlash>>(this, static (r, m) => r.OnFlashControlChanged(m.Flash));
    }
    #endif

    private void RegisterLifecycleHandlers()
    {
        Opened += MainWindow_Opened;
        Closing += (s, e) => App.DisposeTrayIcon();
        Closed += MainWindow_Closed;

        if (_options is System.ComponentModel.INotifyPropertyChanged notifyOptions)
        {
            notifyOptions.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(IScriptOption.HeadlessMode))
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        bool isHeadless = _options.HeadlessMode;
                        if (HeadlessOverlay != null) HeadlessOverlay.IsVisible = isHeadless;
                        if (FlashHost != null) FlashHost.IsVisible = !isHeadless && _isFlashLoaded;
                        UpdateGraphicsLimit();
                    });
                }
            };
        }
    }

    private void MainWindow_Opened(object? sender, EventArgs e)
    {
        _startup.Execute();
        _flash.FlashCall += OnFlashCall;

        try
        {
            var themeService = Ioc.Default.GetService<IThemeService>();
            bool isDark = themeService?.IsDarkTheme ?? true;
            Skua.Shared.Avalonia.Services.ThemeResourceApplicator.ApplyTitleBarTheme(this, isDark);
        }
        catch { }
        
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) 
        {
            _flash.InitializeFlash();

#if IS_WINDOWS
            if (this.TryGetPlatformHandle()?.Handle is IntPtr hwnd && hwnd != IntPtr.Zero)
            {
                SetWindowText(hwnd, _mainViewModel.Title ?? "Skua");
                _subclassProc = WindowSubclassProc;
                SetWindowSubclass(hwnd, _subclassProc, 1, IntPtr.Zero);
            }
#endif
        }

        _tabTitleSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        string lastWrittenUsername = "";
        string? shownGameClass = null;
        string shownClassName = "None";
        DateTime shownClassRead = DateTime.MinValue;
        _tabTitleSyncTimer.Tick += (s, ev) =>
        {
            LimitGraphics();
            try
            {
                var bot = Ioc.Default.GetRequiredService<IScriptInterface>();
                if (!bot.Player.LoggedIn || string.IsNullOrWhiteSpace(bot.Player.Username))
                    return;

                string username = bot.Player.Username;
                string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "VibeSkuaTabs");
                System.IO.Directory.CreateDirectory(dir);

                if (username != lastWrittenUsername)
                {
                    lastWrittenUsername = username;
                    string usernameFile = System.IO.Path.Combine(dir, $"{Environment.ProcessId}.txt");
                    System.IO.File.WriteAllText(usernameFile, username);
                }

                IScriptMap map = Ioc.Default.GetRequiredService<IScriptMap>();
                IScriptPlayer player = Ioc.Default.GetRequiredService<IScriptPlayer>();

                // One call for all of it; these were some 25 calls a second on the thread the game draws on.
                if (bot.Flash.GetGameObjects(StatusPaths) is not { } game)
                    return;
                string gameMap = Status<string>(game, 0) ?? string.Empty;
                bool mapLoaded = !Status<bool>(game, 1) && game[2].Type == JTokenType.Null;
                string mapName = mapLoaded && !string.IsNullOrWhiteSpace(gameMap) ? gameMap : "Enter";
                string cell = Status<string>(game, 3) is { } gameCell && !string.IsNullOrWhiteSpace(gameCell) ? gameCell : "Enter";
                string pad = Status<string>(game, 4) is { } gamePad && !string.IsNullOrWhiteSpace(gamePad) ? gamePad : "Spawn";

                // Like the player's own properties: the live value, or the character's when there is none.
                int Live(int index) => Status<int>(game, index) is > 0 and int live ? live : Math.Max(0, Status<int>(game, index + 1));
                int hp = Live(5);
                int maxHp = Live(7);
                int mp = Live(9);
                int maxMp = Live(11);
                int level = Live(13);
                int gold = Status<int>(game, 15);
                int coins = Status<int>(game, 16);
                // CurrentClass reads the whole inventory: only do it when the game names another class, and now and then.
                string? gameClass = Status<string>(game, 17);
                if (gameClass != shownGameClass || shownClassName == "None" || DateTime.UtcNow - shownClassRead > TimeSpan.FromSeconds(10))
                {
                    shownClassName = player.CurrentClass?.Name ?? "None";
                    shownGameClass = gameClass;
                    shownClassRead = DateTime.UtcNow;
                }
                string className = shownClassName;
                int classRank = Status<int>(game, 18);
                int state = Status<int>(game, 19);
                bool inCombat = state == 2;
                bool alive = state > 0;
                var target = player.Target;
                bool hasTarget = target?.Alive ?? false;
                string targetName = target?.Name ?? string.Empty;
                int targetHp = target?.HP ?? 0;
                int targetMaxHp = target?.MaxHP ?? 0;

                // Report the server-assigned room number rather than the internal area ID or requested private-room number.
                int roomNumber = map.RoomNumber;
                string room = roomNumber > 0 ? roomNumber.ToString() : string.Empty;
                var scriptManager = Ioc.Default.GetService<IScriptManager>();
                string serverName = bot.Servers?.LastName ?? string.Empty;
                bool isScriptRunning = scriptManager?.ScriptRunning ?? false;
                string scriptName = System.IO.Path.GetFileName(scriptManager?.LoadedScript ?? string.Empty);

                string locationFile = System.IO.Path.Combine(dir, $"{Environment.ProcessId}.location.json");
                string temporaryFile = locationFile + ".tmp";
                string locationJson = JsonSerializer.Serialize(new
                {
                    Map = mapName,
                    Room = room,
                    Cell = cell,
                    Pad = pad,
                    Server = serverName,
                    Username = username,
                    Level = level,
                    HP = hp,
                    MaxHP = maxHp > 0 ? maxHp : (hp > 0 ? hp : 100),
                    MP = mp,
                    MaxMP = maxMp > 0 ? maxMp : 100,
                    Gold = gold,
                    Coins = coins,
                    CurrentClass = className,
                    ClassRank = classRank,
                    InCombat = inCombat,
                    Alive = alive,
                    HasTarget = hasTarget,
                    TargetName = targetName,
                    TargetHP = targetHp,
                    TargetMaxHP = targetMaxHp,
                    LoggedIn = true,
                    Playing = true,
                    ScriptRunning = isScriptRunning,
                    ScriptName = scriptName,
                    UpdatedUtc = DateTime.UtcNow
                });
                // Not on this thread: a slow disk or a virus scan would freeze the game. A write still going skips this one.
                if (_locationWrite is null or { IsCompleted: true })
                {
                    _locationWrite = Task.Run(() =>
                    {
                        try
                        {
                            System.IO.File.WriteAllText(temporaryFile, locationJson);
                            System.IO.File.Move(temporaryFile, locationFile, true);
                        }
                        catch { }
                    });
                }
            }
            catch { }
        };
        _tabTitleSyncTimer.Start();
    }

    private Task? _locationWrite;

    // What the once-a-second status file needs. The pairs are the live value and the character's own one.
    private static readonly string[] StatusPaths =
    {
        "world.strMapName", "world.mapLoadInProgress",
        "mcConnDetail.stage.frameRate", // null unless the loading screen is on the stage
        "world.strFrame", "world.strPad",
        "world.myAvatar.dataLeaf.intHP", "world.myAvatar.objData.intHP",
        "world.myAvatar.dataLeaf.intHPMax", "world.myAvatar.objData.intHPMax",
        "world.myAvatar.dataLeaf.intMP", "world.myAvatar.objData.intMP",
        "world.myAvatar.dataLeaf.intMPMax", "world.myAvatar.objData.intMPMax",
        "world.myAvatar.dataLeaf.intLevel", "world.myAvatar.objData.intLevel",
        "world.myAvatar.objData.intGold", "world.myAvatar.objData.intCoins",
        "world.myAvatar.objData.strClassName", "world.myAvatar.objData.iRank",
        "world.myAvatar.dataLeaf.intState",
    };

    private static T? Status<T>(JArray values, int index)
    {
        try { return values[index].Type == JTokenType.Null ? default : values[index].ToObject<T>(); }
        catch { return default; }
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        App.DisposeTrayIcon();
        _tabTitleSyncTimer?.Stop();
        _locationWrite?.Wait(500); // or it could bring the file deleted below back
        try
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "VibeSkuaTabs");
            string file = System.IO.Path.Combine(dir, $"{Environment.ProcessId}.txt");
            string locationFile = System.IO.Path.Combine(dir, $"{Environment.ProcessId}.location.json");
            string temporaryFile = locationFile + ".tmp";
            string remoteFile = System.IO.Path.Combine(dir, $"{Environment.ProcessId}.remote.txt");
            if (System.IO.File.Exists(file))
                System.IO.File.Delete(file);
            if (System.IO.File.Exists(locationFile))
                System.IO.File.Delete(locationFile);
            if (System.IO.File.Exists(temporaryFile))
                System.IO.File.Delete(temporaryFile);
            if (System.IO.File.Exists(remoteFile))
                System.IO.File.Delete(remoteFile);
            try { Ioc.Default.GetService<IRemoteControlService>()?.Stop(); } catch { }
        }
        catch { }

        _flash.FlashCall -= OnFlashCall;
        _startup.Dispose();
        StrongReferenceMessenger.Default.UnregisterAll(this);
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }
    
    #if IS_WINDOWS
    private void OnFlashControlChanged(AxShockwaveFlash flash)
    {
        FlashHost.SetChild(flash);
    }
    #endif

    private void OnFlashCall(string function, params object[] args)
    {

        if (function == "loaded" && !_isFlashLoaded)
        {
            _isFlashLoaded = true;
            Dispatcher.UIThread.Post(() =>
            {
                // Hiding alone leaves the indeterminate animation running at the monitor's refresh rate.
                LoadingBar.IsIndeterminate = false;
                LoadingBar.IsVisible = false;
                FlashHost.IsVisible = !_options.HeadlessMode;
                HeadlessOverlay.IsVisible = _options.HeadlessMode;
                try
                {
                    FlashHost?.SetScaleMode(false);
                    _flash.Call("setGameObject", "stage.scaleMode", "showAll");
                }
                catch { }
            });
        }
    }


#if IS_WINDOWS
    /// <summary>
    /// Starts a native resize operation from one of the transparent Avalonia resize grips.
    /// </summary>
    /// <param name="edge">The edge or corner to resize from.</param>
    /// <param name="e">The pointer event that initiated the resize.</param>
    private void BeginGripResize(WindowEdge edge, PointerPressedEventArgs e)
    {
        if (HotKeys.HostHwnd != IntPtr.Zero || !CanResize || WindowState != WindowState.Normal ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        e.Handled = true;
        BeginResizeDrag(edge, e);
    }

    /// <summary>Starts resizing from the left edge.</summary>
    private void ResizeWestGrip_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginGripResize(WindowEdge.West, e);

    /// <summary>Starts resizing from the right edge.</summary>
    private void ResizeEastGrip_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginGripResize(WindowEdge.East, e);

    /// <summary>Starts resizing from the bottom edge.</summary>
    private void ResizeSouthGrip_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginGripResize(WindowEdge.South, e);

    /// <summary>Starts resizing from the bottom-left corner.</summary>
    private void ResizeSouthWestGrip_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginGripResize(WindowEdge.SouthWest, e);

    /// <summary>Starts resizing from the bottom-right corner.</summary>
    private void ResizeSouthEastGrip_PointerPressed(object? sender, PointerPressedEventArgs e) => BeginGripResize(WindowEdge.SouthEast, e);

    /// <summary>
    /// Returns the Windows non-client resize code for all eight edges and corners of the top-level window.
    /// </summary>
    /// <param name="hWnd">The VibeSkua top-level window handle.</param>
    /// <param name="lParam">The screen-space pointer coordinates from WM_NCHITTEST.</param>
    /// <param name="hitTest">The native resize hit-test code for the pointer location.</param>
    /// <returns><see langword="true"/> when the point should start a window resize.</returns>
    private static bool TryGetResizeHitTest(IntPtr hWnd, IntPtr lParam, out IntPtr hitTest)
    {
        hitTest = IntPtr.Zero;
        if (!GetWindowRect(hWnd, out RECT bounds))
            return false;

        long packedPoint = lParam.ToInt64();
        int x = unchecked((short)(packedPoint & 0xFFFF));
        int y = unchecked((short)((packedPoint >> 16) & 0xFFFF));
        uint dpi = GetDpiForWindow(hWnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;
        int resizeBand = Math.Max(8, (int)Math.Ceiling(12 * scale));

        if (x < bounds.Left || x >= bounds.Right || y < bounds.Top || y >= bounds.Bottom)
            return false;

        bool left = x < bounds.Left + resizeBand;
        bool right = x >= bounds.Right - resizeBand;
        bool top = y < bounds.Top + resizeBand;
        bool bottom = y >= bounds.Bottom - resizeBand;

        if (top && left)
            hitTest = (IntPtr)HTTOPLEFT;
        else if (top && right)
            hitTest = (IntPtr)HTTOPRIGHT;
        else if (bottom && left)
            hitTest = (IntPtr)HTBOTTOMLEFT;
        else if (bottom && right)
            hitTest = (IntPtr)HTBOTTOMRIGHT;
        else if (left)
            hitTest = (IntPtr)HTLEFT;
        else if (right)
            hitTest = (IntPtr)HTRIGHT;
        else if (top)
            hitTest = (IntPtr)HTTOP;
        else if (bottom)
            hitTest = (IntPtr)HTBOTTOM;
        else
            return false;

        return true;
    }

    private IntPtr WindowSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, IntPtr dwRefData)
    {
        if (uMsg == WM_NCACTIVATE)
        {
            if (wParam == IntPtr.Zero)
            {
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    GetWindowThreadProcessId(fg, out uint fgPid);
                    if (fgPid == (uint)Environment.ProcessId)
                    {
                        return DefSubclassProc(hWnd, uMsg, (IntPtr)1, lParam);
                    }
                }
            }
        }

        // The native Flash host can occupy the top-level resize border with its child HWNDs.
        // Pass those edge points through and return the correct native resize hit here.
        if (uMsg == WM_NCHITTEST &&
            CanResize &&
            WindowState == WindowState.Normal &&
            HotKeys.HostHwnd == IntPtr.Zero &&
            TryGetResizeHitTest(hWnd, lParam, out IntPtr resizeHit))
        {
            return resizeHit;
        }

        // The tab host sizes this window to its tab area. On a monitor with another scale, keep that size instead of
        // letting Windows scale it, and tell the host so it places the window again.
        if (uMsg == WM_GETDPISCALEDSIZE && HotKeys.HostHwnd != IntPtr.Zero && lParam != IntPtr.Zero && GetWindowRect(hWnd, out RECT current))
        {
            Marshal.WriteInt32(lParam, 0, current.Right - current.Left);
            Marshal.WriteInt32(lParam, 4, current.Bottom - current.Top);
            return (IntPtr)1;
        }
        else if (uMsg == WM_DPICHANGED)
        {
            // Avalonia updates its size in DIPs only on WM_SIZE, which doesn't come when the size in pixels stays
            // the same, so its next layout would resize the window to the old DIP size at the new scale. Give it
            // the new DIP size of the suggested rect first.
            uint newDpi = (uint)(wParam.ToInt64() & 0xFFFF);
            if (newDpi > 0 && lParam != IntPtr.Zero)
            {
                RECT suggested = Marshal.PtrToStructure<RECT>(lParam);
                Width = (suggested.Right - suggested.Left) * 96.0 / newDpi;
                Height = (suggested.Bottom - suggested.Top) * 96.0 / newDpi;
            }

            IntPtr result = DefSubclassProc(hWnd, uMsg, wParam, lParam);
            if (HotKeys.HostHwnd != IntPtr.Zero)
                PostMessage(HotKeys.HostHwnd, WM_SKUA_CHILD_DPICHANGED, hWnd, new IntPtr(Environment.ProcessId));
            return result;
        }
        else if (uMsg == WM_WINDOWPOSCHANGED)
        {
            IntPtr result = DefSubclassProc(hWnd, uMsg, wParam, lParam);
            if (!_scalingCheckQueued)
            {
                _scalingCheckQueued = true;
                Dispatcher.UIThread.Post(() => SyncScalingWithWindowDpi(hWnd), DispatcherPriority.Background);
            }
            return result;
        }

        if (uMsg == WM_SKUA_GRIDVIEW)
        {
            Dispatcher.UIThread.Post(() =>
            {
                bool isGrid = wParam.ToInt32() == 1;
                
                var topNav = this.FindControl<global::Avalonia.Controls.Control>("TopNavBorder");
                if (topNav != null)
                    topNav.IsVisible = !isGrid;
                
                var titleBar = this.FindControl<global::Avalonia.Controls.Control>("TitleBar");
                if (titleBar != null && !_isTitleBarPermanentlyHidden)
                    titleBar.IsVisible = !isGrid;
                
                this.MinWidth = 0;
                this.MinHeight = 0;

                if (FlashHost != null)
                    FlashHost.SetScaleMode(false);

                try
                {
                    _flash.Call("setGameObject", "stage.scaleMode", "showAll");
                }
                catch { }
            });
            return IntPtr.Zero;
        }
        else if (uMsg == WM_SKUA_LOGIN)
        {
            // wParam 1: log in again, also when already in the game
            bool again = wParam.ToInt32() == 1;
            Task.Run(() => 
            {
                var options = Ioc.Default.GetRequiredService<IScriptOption>();
                var servers = Ioc.Default.GetRequiredService<IScriptServers>();
                IScriptInterface bot = Ioc.Default.GetRequiredService<IScriptInterface>();
                if (servers.IsReloginInProgress)
                {
                    bot.Log("Login All: already logging in.");
                    return;
                }
                // Login All is for the accounts that are out: logging in again ends the session of one that plays, and
                // the server may refuse it for a while after that.
                if (!again && bot.Player.Playing)
                {
                    bot.Log("Login All: already in the game.");
                    return;
                }
                string targetServer = string.IsNullOrWhiteSpace(options.ReloginServer) ? "Twilly" : options.ReloginServer;
                servers.Relogin(targetServer);
            });
            return IntPtr.Zero;
        }
        else if (uMsg == 0x0400 + 448) // WM_SKUA_LOGOUT
        {
            Task.Run(() =>
            {
                try
                {
                    Ioc.Default.GetRequiredService<IScriptServers>().Logout();
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"Army Control logout failed: {ex.GetType().Name}: {ex.Message}");
                }
            });
            return IntPtr.Zero;
        }
        else if (uMsg == WM_SKUA_CHANGE_SERVER)
        {
            Task.Run(() =>
            {
                try
                {
                    string tempFile = Path.Combine(Path.GetTempPath(), "skua_global_change_server.txt");
                    if (!System.IO.File.Exists(tempFile))
                        return;

                    string targetServer = System.IO.File.ReadAllText(tempFile).Trim();
                    if (!string.IsNullOrWhiteSpace(targetServer))
                        Ioc.Default.GetRequiredService<IScriptServers>().Relogin(targetServer);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"Army Control server change failed: {ex.GetType().Name}: {ex.Message}");
                }
            });
            return IntPtr.Zero;
        }
        else if (uMsg == WM_SKUA_SAVE_LOGS)
        {
            // wParam: this tab's 1-based position in the host window; lParam: the export's token, which names the
            // request file holding the target folder (one file per export, so simultaneous exports don't collide).
            int position = wParam.ToInt32();
            int requestToken = lParam.ToInt32();
            Task.Run(() => SaveScriptLogForHost(position, requestToken));
            return IntPtr.Zero;
        }
        else if (uMsg == WM_SKUA_JUMP_MAP)
        {
            Task.Run(() => 
            {
                try 
                {
                    string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "skua_global_jump.txt");
                    if (System.IO.File.Exists(tempFile))
                    {
                        string[] lines = System.IO.File.ReadAllLines(tempFile);
                        string map = lines.Length > 0 ? lines[0].Trim() : "";
                        string cell = lines.Length > 1 && !string.IsNullOrWhiteSpace(lines[1]) ? lines[1].Trim() : "Enter";
                        string pad = lines.Length > 2 && !string.IsNullOrWhiteSpace(lines[2]) ? lines[2].Trim() : "Spawn";
                        
                        if (cell.Contains(','))
                        {
                            var cellParts = cell.Split(',');
                            cell = cellParts[0].Trim();
                            if (cellParts.Length > 1) pad = cellParts[1].Trim();
                        }
                        
                        var mapService = Ioc.Default.GetRequiredService<IScriptMap>();
                        if (string.IsNullOrWhiteSpace(map) || mapService.Name.Equals(map, StringComparison.OrdinalIgnoreCase))
                            mapService.Jump(cell, pad, false);
                        else
                            mapService.Join(map, cell, pad, true, false);
                    }
                } catch { }
            });
            return IntPtr.Zero;
        }
        else if (uMsg == WM_SKUA_JUMP_HOUSE)
        {
            Task.Run(() =>
            {
                try
                {
                    // Same packet CoreBots uses to join the player's own house.
                    var player = Ioc.Default.GetRequiredService<IScriptPlayer>();
                    if (player.LoggedIn && !string.IsNullOrWhiteSpace(player.Username))
                        Ioc.Default.GetRequiredService<IScriptSend>().Packet($"%xt%zm%house%1%{player.Username}%");
                }
                catch { }
            });
            return IntPtr.Zero;
        }
        else if (uMsg == WM_SKUA_JUMP_PLAYER)
        {
            Task.Run(() => 
            {
                try 
                {
                    string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "skua_global_jump_player.txt");
                    if (System.IO.File.Exists(tempFile))
                    {
                        string targetPlayer = System.IO.File.ReadAllText(tempFile)?.Trim() ?? "";
                        if (!string.IsNullOrWhiteSpace(targetPlayer))
                            Ioc.Default.GetRequiredService<IScriptPlayer>().Goto(targetPlayer);
                    }
                } catch { }
            });
            return IntPtr.Zero;
        }
        else if (uMsg == WM_SKUA_LOAD_SCRIPT)
        {
            Task.Run(() => 
            {
                try 
                {
                    string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "skua_global_script.txt");
                    if (System.IO.File.Exists(tempFile))
                    {
                        string targetScript = System.IO.File.ReadAllText(tempFile);
                        if (!string.IsNullOrWhiteSpace(targetScript) && System.IO.File.Exists(targetScript))
                        {
                            var sm = Ioc.Default.GetRequiredService<Skua.App.Avalonia.ViewModels.ScriptLoaderViewModel>();
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (sm.LoadScriptCommand.CanExecute(targetScript))
                                    sm.LoadScriptCommand.Execute(targetScript);
                            });
                        }
                    }
                } catch { }
            });
            return IntPtr.Zero;
        }
        else if (uMsg == WM_SKUA_SET_OPTION)
        {
            int optionId = wParam.ToInt32();
            bool value = lParam.ToInt32() == 1;
            var options = Ioc.Default.GetRequiredService<IScriptOption>();
            switch (optionId)
            {
                case 1: options.LagKiller = value; break;
                case 2: options.HeadlessMode = value; break;
                case 3: options.HidePlayers = value; break;
                case 4: options.DisableFX = value; break;
                case 5: options.InfiniteRange = value; break;
                case 6: options.Magnetise = value; break;
                case 7: options.SkipCutscenes = value; break;
                case 8: options.UseFunctionBasedSkills = value; break;
                case 9: options.StreamerMode = value; break;
                case 10: options.AggroMonsters = value; break;
                case 11:
                    _applyingHostOption = true;
                    try { options.ShowFPS = value; }
                    finally { _applyingHostOption = false; }
                    break;
                case 99:
                    var sm = Ioc.Default.GetRequiredService<Skua.App.Avalonia.ViewModels.ScriptLoaderViewModel>();
                    var scheduler = Ioc.Default.GetRequiredService<Skua.Shared.Avalonia.ViewModels.ScriptSchedulerViewModel>();
                    if (value)
                    {
                        if (!sm.ScriptManager.ScriptRunning)
                        {
                            if (sm.ToggleScriptCommand.CanExecute(null))
                                sm.ToggleScriptCommand.Execute(null);
                        }
                    }
                    else
                    {
                        if (scheduler.IsRunningQueue && scheduler.StopQueueCommand.CanExecute(null))
                            scheduler.StopQueueCommand.Execute(null);
                        else if (sm.ScriptManager.ScriptRunning && sm.ToggleScriptCommand.CanExecute(null))
                            sm.ToggleScriptCommand.Execute(null);
                    }
                    break;
            }
            return IntPtr.Zero;
        }
        else if (uMsg == WM_SKUA_START_SCRIPT)
        {
            Dispatcher.UIThread.Post(() =>
            {
                var sm = Ioc.Default.GetRequiredService<Skua.App.Avalonia.ViewModels.ScriptLoaderViewModel>();
                if (!sm.ScriptManager.ScriptRunning && sm.ToggleScriptCommand.CanExecute(null))
                    sm.ToggleScriptCommand.Execute(null);
            });
            return IntPtr.Zero;
        }
        else if (uMsg == WM_SKUA_STOP_SCRIPT)
        {
            Dispatcher.UIThread.Post(() =>
            {
                var sm = Ioc.Default.GetRequiredService<Skua.App.Avalonia.ViewModels.ScriptLoaderViewModel>();
                var scheduler = Ioc.Default.GetRequiredService<Skua.Shared.Avalonia.ViewModels.ScriptSchedulerViewModel>();
                if (scheduler.IsRunningQueue && scheduler.StopQueueCommand.CanExecute(null))
                    scheduler.StopQueueCommand.Execute(null);
                else if (sm.ScriptManager.ScriptRunning && sm.ToggleScriptCommand.CanExecute(null))
                    sm.ToggleScriptCommand.Execute(null);
            });
            return IntPtr.Zero;
        }
        else if (uMsg == WM_SKUA_ARMY_SCHEDULER)
        {
            Task.Run(() => 
            {
                try 
                {
                    string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "skua_global_playlist.json");
                    var scheduler = Ioc.Default.GetRequiredService<Skua.Shared.Avalonia.ViewModels.ScriptSchedulerViewModel>();
                    var resolvedItems = new System.Collections.Generic.List<(string path, string name, Guid id, string? profile)>();

                    if (System.IO.File.Exists(tempFile))
                    {
                        string content = System.IO.File.ReadAllText(tempFile).Trim();
                        if (content.StartsWith("["))
                        {
                            try
                            {
                                using var doc = System.Text.Json.JsonDocument.Parse(content);
                                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                                {
                                    foreach (var el in doc.RootElement.EnumerateArray())
                                    {
                                        string rawPath = string.Empty;
                                        string rawName = string.Empty;
                                        Guid id = Guid.NewGuid();
                                        string? profile = null;

                                        if (el.ValueKind == System.Text.Json.JsonValueKind.String)
                                        {
                                            rawPath = el.GetString() ?? string.Empty;
                                        }
                                        else if (el.ValueKind == System.Text.Json.JsonValueKind.Object)
                                        {
                                            if (el.TryGetProperty("Path", out var pProp) || el.TryGetProperty("path", out pProp))
                                                rawPath = pProp.GetString() ?? string.Empty;
                                            if (el.TryGetProperty("Name", out var nProp) || el.TryGetProperty("name", out nProp))
                                                rawName = nProp.GetString() ?? string.Empty;
                                            if (el.TryGetProperty("Id", out var idProp) && idProp.TryGetGuid(out var parsedGuid))
                                                id = parsedGuid;
                                            // The options profile the host chose for this queued script
                                            if ((el.TryGetProperty("OptionsProfile", out var opProp) || el.TryGetProperty("optionsProfile", out opProp)) && opProp.ValueKind == System.Text.Json.JsonValueKind.String)
                                                profile = opProp.GetString();
                                        }

                                        if (string.IsNullOrWhiteSpace(rawPath))
                                            continue;

                                        string resolved = rawPath;
                                        if (!System.IO.File.Exists(resolved))
                                        {
                                            string candidate = System.IO.Path.Combine(Skua.Core.Models.ClientFileSources.SkuaScriptsDIR, rawPath.Replace('/', System.IO.Path.DirectorySeparatorChar).TrimStart(System.IO.Path.DirectorySeparatorChar));
                                            if (System.IO.File.Exists(candidate))
                                                resolved = candidate;
                                            else
                                            {
                                                string fileName = System.IO.Path.GetFileName(rawPath);
                                                if (!string.IsNullOrEmpty(fileName) && System.IO.Directory.Exists(Skua.Core.Models.ClientFileSources.SkuaScriptsDIR))
                                                {
                                                    var found = System.IO.Directory.EnumerateFiles(Skua.Core.Models.ClientFileSources.SkuaScriptsDIR, fileName, System.IO.SearchOption.AllDirectories).FirstOrDefault();
                                                    if (!string.IsNullOrEmpty(found) && System.IO.File.Exists(found))
                                                        resolved = found;
                                                }
                                            }
                                        }

                                        if (System.IO.File.Exists(resolved))
                                        {
                                            string displayName = !string.IsNullOrWhiteSpace(rawName) ? rawName : System.IO.Path.GetFileNameWithoutExtension(resolved);
                                            resolvedItems.Add((resolved, displayName, id, profile));
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                    }

                    if (resolvedItems.Count > 0)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            try
                            {
                                scheduler.ScriptQueue.Clear();
                                foreach (var (p, n, id, profile) in resolvedItems)
                                {
                                    var vm = new Skua.Shared.Avalonia.ViewModels.ScriptItemViewModel(p) { Id = id, OptionsProfile = profile };
                                    if (!string.IsNullOrEmpty(n)) vm.Name = n;
                                    scheduler.ScriptQueue.Add(vm);
                                }

                                if (scheduler.ScriptQueue.Count > 0 && !scheduler.IsRunningQueue)
                                {
                                    if (scheduler.StartQueueCommand.CanExecute(null))
                                        scheduler.StartQueueCommand.Execute(null);
                                }
                            }
                            catch { }
                        });
                    }
                }
                catch { }
            });
            return IntPtr.Zero;
        }
        else if (uMsg == WM_SKUA_ARMY_SCHEDULER_STOP)
        {
            Dispatcher.UIThread.Post(() =>
            {
                var scheduler = Ioc.Default.GetRequiredService<Skua.Shared.Avalonia.ViewModels.ScriptSchedulerViewModel>();
                if (scheduler.StopQueueCommand.CanExecute(null))
                    scheduler.StopQueueCommand.Execute(null);
            });
            return IntPtr.Zero;
        }
        else if (uMsg == WM_SKUA_CHECK_LOGIN)
        {
            var bot = Ioc.Default.GetRequiredService<IScriptInterface>();
            return new IntPtr(bot.Player.LoggedIn ? 1 : 0);
        }
        else if (uMsg == 0x0400 + 458) // WM_SKUA_ACCEPT_QUEST
        {
            Task.Run(() => 
            {
                try 
                {
                    string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "skua_global_accept_quest.txt");
                    if (System.IO.File.Exists(tempFile))
                    {
                        string[] lines = System.IO.File.ReadAllLines(tempFile);
                        string questIdRaw = lines.Length > 0 ? lines[0].Trim() : "";
                        string rewardIdRaw = lines.Length > 1 ? lines[1].Trim() : "-1";
                        int rewardId = int.TryParse(rewardIdRaw, out int rId) ? rId : -1;
                        if (int.TryParse(questIdRaw, out int questId) && questId > 0)
                        {
                            var quest = Ioc.Default.GetRequiredService<IScriptQuest>();
                            quest.RegisterQuests((questId, rewardId));
                        }
                    }
                } catch { }
            });
            return IntPtr.Zero;
        }
        else if (uMsg == WM_SKUA_AUTO_ATTACK)
        {
            bool start = wParam.ToInt32() == 1;
            Dispatcher.UIThread.Post(() =>
            {
                var autoVm = Ioc.Default.GetRequiredService<AutoViewModel>();
                if (start)
                    StrongReferenceMessenger.Default.Send<StartAutoAttackMessage>();
                else
                    StrongReferenceMessenger.Default.Send<StopAutoMessage>();
            });
            return IntPtr.Zero;
        }
        else if (uMsg == 0x0400 + 452) // WM_SKUA_THROTTLE
        {
            SetHiddenTab(wParam.ToInt32() == 1);
            return IntPtr.Zero;
        }
        else if (uMsg == WM_SKUA_OPEN_BANK)
        {
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    Ioc.Default.GetRequiredService<IScriptBank>().Open();
                }
                catch { }
            });
            return IntPtr.Zero;
        }
        else if (uMsg == HotKeys.WM_SKUA_EXECUTE_HOTKEY)
        {
            int actionId = wParam.ToInt32();
            string? actionName = HotKeys.GetActionNameById(actionId);
            if (!string.IsNullOrEmpty(actionName))
            {
                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        if (actionName == "OpenBank")
                            Ioc.Default.GetRequiredService<IScriptBank>().Open();
                        else
                            HotKeys.ExecuteHotkeyActionDirect(actionName);
                    }
                    catch { }
                });
            }
            return IntPtr.Zero;
        }
        else if (uMsg == HotKeys.WM_SKUA_RELOAD_HOTKEYS)
        {
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    Ioc.Default.GetRequiredService<IHotKeyService>().Reload();
                }
                catch { }
            });
            return IntPtr.Zero;
        }
        else if (uMsg == 0x004A /* WM_COPYDATA */)
        {
            try
            {
                if (lParam != IntPtr.Zero)
                {
                    var cds = Marshal.PtrToStructure<HotKeys.COPYDATASTRUCT>(lParam);
                    if (cds.dwData == (IntPtr)0x484B && cds.lpData != IntPtr.Zero)
                    {
                        string? actionName = Marshal.PtrToStringUni(cds.lpData);
                        if (!string.IsNullOrEmpty(actionName))
                        {
                            Dispatcher.UIThread.Post(() =>
                            {
                                try
                                {
                                    if (actionName == "OpenBank")
                                        Ioc.Default.GetRequiredService<IScriptBank>().Open();
                                    else
                                        HotKeys.ExecuteHotkeyActionDirect(actionName);
                                }
                                catch { }
                            });
                            return (IntPtr)1;
                        }
                    }
                }
            }
            catch { }
        }
        
        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    // Writes this client's Script log as "<Script>-P<position>.txt" into the folder the host window asked for. The
    // account name is left out on purpose so the exported logs can be shared.
    // requestToken names the request file of this export (the host gives each export its own).
    private static void SaveScriptLogForHost(int position, int requestToken) =>
        Skua.Core.Services.ScriptLogExport.WriteLog(requestToken, position,
            Ioc.Default.GetService<IScriptManager>()?.LoadedScript,
            () => Ioc.Default.GetRequiredService<ILogService>().GetLogs(Skua.Core.Models.LogType.Script));

    // Avalonia's Position setter reads the new monitor's DPI into the window without raising ScalingChanged, so
    // the mouse can be mapped at one scale while layout and drawing use another (clicks land beside the buttons).
    // When either scale disagrees with the DPI Windows gives this window, replay WM_DPICHANGED with that DPI and
    // the current rect: Avalonia then updates both, and the window keeps its size.
    private void SyncScalingWithWindowDpi(IntPtr hWnd)
    {
        _scalingCheckQueued = false;
        uint dpi = GetDpiForWindow(hWnd);
        if (dpi == 0 || !GetWindowRect(hWnd, out RECT current))
            return;

        // On Windows, DesktopScaling is the scale Avalonia maps the mouse with; RenderScaling is the one layout uses.
        double windowScaling = dpi / 96.0;
        double inputScaling = DesktopScaling;
        if (Math.Abs(RenderScaling - windowScaling) < 0.001 && Math.Abs(inputScaling - windowScaling) < 0.001)
            return;

        Trace.WriteLine($"VibeSkua scaling resync: layout {RenderScaling}, input {inputScaling}, window DPI {dpi}");
        IntPtr rect = Marshal.AllocHGlobal(Marshal.SizeOf<RECT>());
        try
        {
            Marshal.StructureToPtr(current, rect, false);
            SendMessage(hWnd, WM_DPICHANGED, new IntPtr((int)((dpi << 16) | dpi)), rect);
        }
        finally
        {
            Marshal.FreeHGlobal(rect);
        }
    }
#endif
}
