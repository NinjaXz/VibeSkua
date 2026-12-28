using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using Material.Icons;
using Material.Icons.Avalonia;
using Skua.Core.Interfaces;
using Skua.Core.Messaging;
using Skua.Core.Models;
using Skua.Core.AppStartup;
using Skua.Core.Services;
using Skua.Shared.Avalonia.ViewModels;
using Skua.Shared.Avalonia.ViewModels.ScriptRepo;
using Skua.Shared.Avalonia.ViewModels.Dialogs;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Skua.App.Avalonia.Views;

public partial class TabbedHostWindow : Window
{
    private static readonly DataFormat<TabItem> TabItemDataFormat = DataFormat.CreateInProcessFormat<TabItem>("skua-tab-item");

    #region Win32 API

    public delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    public static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    public static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    private SubclassProc? _subclassProc;
    private const int WM_SKUA_CHILD_READY = 0x0400 + 440;
    private const int WM_SKUA_CHILD_DPICHANGED = 0x0400 + 441;
    private const int WM_SKUA_CHILD_OPTION = 0x0400 + 466;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
    public static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    public static IntPtr SetWindowLongAny(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
    {
        if (IntPtr.Size == 8) return SetWindowLongPtr(hWnd, nIndex, dwNewLong);
        return new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    public static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    private delegate void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint idEventThread, uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private WinEventProc? _foregroundHookProc;
    private IntPtr _foregroundHook = IntPtr.Zero;

    [DllImport("user32.dll")]
    public static extern IntPtr BeginDeferWindowPos(int nNumWindows);

    [DllImport("user32.dll")]
    public static extern IntPtr DeferWindowPos(IntPtr hWinPosInfo, IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool EndDeferWindowPos(IntPtr hWinPosInfo);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    private const uint SMTO_ABORTIFHUNG = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    public static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    private const int WM_NCACTIVATE = 0x0086;
    private static readonly IntPtr HWND_TOP = IntPtr.Zero;
    private static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
    private const uint WM_CLOSE = 0x0010;
    private const int GWL_HWNDPARENT = -8;
    private const int GWL_EXSTYLE = -20;
    private const uint GW_OWNER = 4;
    private const uint GW_HWNDPREV = 3;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int SW_SHOW = 5;
    private const int SW_HIDE = 0;
    private const uint SWP_NOMOVE = 0x0001;
    private const uint SWP_NOSIZE = 0x0002;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_ASYNCWINDOWPOS = 0x4000;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint WM_ENTERSIZEMOVE = 0x0231;
    private const uint WM_EXITSIZEMOVE = 0x0232;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int JobObjectInformationClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryLimit;
        public UIntPtr PeakJobMemoryLimit;
    }

    private static IntPtr _childJobHandle = IntPtr.Zero;

    private static void EnsureChildJobObject()
    {
        if (_childJobHandle != IntPtr.Zero) return;
        try
        {
            _childJobHandle = CreateJobObject(IntPtr.Zero, null);
            if (_childJobHandle != IntPtr.Zero)
            {
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                int length = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                IntPtr extendedInfoPtr = Marshal.AllocHGlobal(length);
                try
                {
                    Marshal.StructureToPtr(info, extendedInfoPtr, false);
                    SetInformationJobObject(_childJobHandle, 9 /* JobObjectExtendedLimitInformation */, extendedInfoPtr, (uint)length);
                }
                finally
                {
                    Marshal.FreeHGlobal(extendedInfoPtr);
                }
            }
        }
        catch { }
    }

    #endregion Win32 API

    #region Tab State

    private class TabInfo
    {
        public Process Process { get; set; } = null!;
        public IntPtr ChildHwnd { get; set; } = IntPtr.Zero;
        public string? Username { get; set; }
        public Action<bool>? LaunchCompletion { get; set; }
        public FileStream? AccountReservation { get; set; }
        public bool IsThrottled { get; set; }
        public bool IsCustomNamed { get; set; } = false;
        /// <summary>The 32-bit client of this tab did not start, and the tab started again as 64-bit.</summary>
        public bool RestartedAs64Bit { get; set; }
    }

    private static FileStream? TryAcquireAccountReservation(string username)
    {
        string directory = Path.Combine(Path.GetTempPath(), "VibeSkuaAccountReservations");
        string accountKey = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(username.Trim().ToUpperInvariant())));
        string reservationPath = Path.Combine(directory, $"{accountKey}.lock");

        try
        {
            Directory.CreateDirectory(directory);
            FileStream reservation = new(reservationPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            reservation.SetLength(0);
            using (StreamWriter writer = new(reservation, System.Text.Encoding.UTF8, 1024, leaveOpen: true))
            {
                writer.WriteLine($"{Environment.ProcessId}|{DateTime.UtcNow:O}");
                writer.Flush();
            }
            reservation.Position = 0;
            return reservation;
        }
        catch (IOException)
        {
            // Another VibeSkua host currently owns this account reservation.
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            Trace.WriteLine($"Could not reserve account '{username}': {ex.Message}");
            return null;
        }
    }

    public static TabbedHostWindow? Instance { get; private set; }

    private readonly string[] _initialArgs;
    private bool _initialInstanceStarted = false;
    private readonly Dictionary<TabItem, TabInfo> _tabs = new();
    private bool _needsReposition = false;
    private bool _isRepositioning = false;
    private bool _isTogglingGridView = false;
    private DateTime _lastGridViewToggleTime = DateTime.MinValue;
    private readonly TimeSpan _gridViewToggleCooldown = TimeSpan.FromMilliseconds(300);
    private bool _isClosing = false;
    private readonly CancellationTokenSource _pipeCts = new();
    private bool _isGridViewEnabled = false;
    private TabItem? _lastSelectedTab;
    private enum GridLayoutMode
    {
        Auto,
        Horizontal,
        Vertical
    }
    private IntPtr _hostHwnd = IntPtr.Zero;
    private int _lastX = -99999, _lastY = -99999, _lastW = -99999, _lastH = -99999;
    private IntPtr _lastActiveHwnd = IntPtr.Zero;
    private bool _lastGridViewState = false;
    private int _childOffsetX = 0;
    private int _childOffsetY = 0;
    private int _childWidth = 0;
    private int _childHeight = 0;
    private int _lastFastX = -99999;
    private int _lastFastY = -99999;
    private bool _isDraggingWindow = false;

    private struct GridTile
    {
        public IntPtr Hwnd;
        public int OffsetX;
        public int OffsetY;
        public int Width;
        public int Height;
    }

    private readonly List<GridTile> _gridTiles = new();

    private Queue<Action> _spawnQueue = new Queue<Action>();
    private bool _isSpawning = false;
    private readonly List<(string Username, string DisplayName)> _quickLaunchAccounts = new();
    private readonly List<GroupData> _quickLaunchGroups = new();
    private readonly HashSet<string> _quickLaunchSelection = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _quickLaunchPending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Action<bool>>> _quickLaunchPendingCallbacks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _quickLaunchFailed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Border Bubble, TextBlock Text)> _quickLaunchStatusBubbles = new(StringComparer.OrdinalIgnoreCase);
    private int _quickLaunchBatchId;
    private int _quickLaunchBatchTotal;
    private int _quickLaunchBatchCompleted;
    private int _quickLaunchBatchAlreadyOpen;
    private int _quickLaunchBatchFailed;

    private void EnqueueSpawn(Action spawnAction)
    {
        _spawnQueue.Enqueue(spawnAction);
        ProcessNextSpawn();
    }

    private void ProcessNextSpawn()
    {
        if (_isSpawning || _spawnQueue.Count == 0 || _isClosing) return;

        _isSpawning = true;
        Action next = _spawnQueue.Dequeue();
        try
        {
            next.Invoke();
        }
        catch (Exception ex)
        {
            _isSpawning = false;
            Trace.WriteLine($"VibeSkua child spawn failed: {ex}");
            Dispatcher.UIThread.Post(ProcessNextSpawn, DispatcherPriority.Background);
        }
    }

    private void RecordClientLocation(int pid, ArmyClientLocation location)
    {
        _latestClientLocations[pid] = location;
        string signature = $"{location.Map}|{location.Room}";
        if (_lastRecordedLocationByPid.TryGetValue(pid, out string? previousSignature)
            && previousSignature.Equals(signature, StringComparison.OrdinalIgnoreCase))
            return;

        _lastRecordedLocationByPid[pid] = signature;
        _jumpMapHistory.RemoveAll(item =>
            item.Map.Equals(location.Map, StringComparison.OrdinalIgnoreCase)
            && item.Room.Equals(location.Room, StringComparison.OrdinalIgnoreCase));

        _jumpMapHistory.Insert(0, new ArmyJumpDestination
        {
            Name = location.Username,
            Map = location.Map,
            Room = location.Room,
            Cell = string.IsNullOrWhiteSpace(location.Cell) ? "Enter" : location.Cell,
            Pad = string.IsNullOrWhiteSpace(location.Pad) ? "Spawn" : location.Pad
        });

        if (_jumpMapHistory.Count > 15)
            _jumpMapHistory.RemoveRange(15, _jumpMapHistory.Count - 15);

        SaveArmyJumpSettings();
    }

    #endregion Tab State

    public TabbedHostWindow() : this(Array.Empty<string>())
    {
    }

    public TabbedHostWindow(string rawInitialArgs) : this(ParseRawCommandLine(rawInitialArgs))
    {
    }

    public TabbedHostWindow(string[]? initialArgs)
    {
        _initialArgs = initialArgs ?? Array.Empty<string>();
        InitializeComponent();
        HotKeys.RegisterHotkey("OpenQuickLaunch", new CommunityToolkit.Mvvm.Input.RelayCommand(OpenQuickLaunch));
        AccountQuickLaunchSearch.KeyDown += AccountQuickLaunchSearch_KeyDown;
        LoadArmyJumpSettings();
        Title = $"VibeSkua V{Skua.Core.Models.ClientFileSources.DisplayVersion}";
        MainTitleBar.TitleText = Title;

        try
        {
            IThemeService? themeService = Ioc.Default.GetService<IThemeService>();
            Skua.Shared.Avalonia.Controls.Shell.WindowTitleBar.SetArtworkPath(
                Ioc.Default.GetRequiredService<ISettingsService>().GetShared().TitleBarArtworkPath);

            if (themeService is Skua.Shared.Avalonia.Services.AvaloniaThemeService avaloniaTheme)
            {
                MainTitleBar.UseAccentBackground = avaloniaTheme.UseAccentOnMainTitleBar;
                Skua.Shared.Avalonia.Services.ThemeResourceApplicator.ApplyTitleBarTheme(this, themeService.IsDarkTheme,
                    avaloniaTheme.UseAccentOnMainTitleBar ? avaloniaTheme.PrimaryColor : (Color?)null,
                    avaloniaTheme.UseAccentOnMainTitleBar ? avaloniaTheme.PrimaryForegroundColor : (Color?)null);
            }
            else
            {
                MainTitleBar.UseAccentBackground = false;
                Skua.Shared.Avalonia.Services.ThemeResourceApplicator.ApplyTitleBarTheme(this, themeService?.IsDarkTheme);
            }
        }
        catch { }

        var options = Ioc.Default.GetRequiredService<IScriptOption>();
        MiscOptionsMenu.DataContext = options;
        options.PropertyChanged += Options_PropertyChanged;
        // ShowFPS reads ui.mcFPS.visible from Flash, which the host doesn't have, so the host keeps this toggle's state itself.
        MenuShowFps.PropertyChanged += (s, e) =>
        {
            if (e.Property == MenuItem.IsCheckedProperty)
                BroadcastOption(11, MenuShowFps.IsChecked);
        };

        Opened += TabbedHostWindow_Opened;
        PositionChanged += (s, e) => OnWindowPositionChanged(e.Point);
        SizeChanged += (s, e) => { ScheduleReposition(); UpdateTabScrollButtons(); };
        ScalingChanged += (s, e) => Dispatcher.UIThread.Post(RepositionWithFreshCache, DispatcherPriority.Loaded);

        PropertyChanged += (s, e) => { if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty) ScheduleReposition(); };
        Activated += (s, e) => { ScheduleReposition(); UpdateTabScrollButtons(); };
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;

        Instance = this;
        try
        {
            var remote = Ioc.Default.GetService<IRemoteControlService>();
            if (remote != null)
            {
                remote.ActiveChildPidProvider = () => GetActiveChildPid();
                remote.SelectChildPidAction = pid => SelectTabByPid(pid);
                remote.FocusChildPidAction = pid => FocusTabByPid(pid);
                remote.CloseChildPidAction = pid => CloseTabByPid(pid);
                remote.LaunchAccountAction = (user, pass, srv) => LaunchAccount(user, pass, srv);
                remote.LaunchGroupAction = group => LaunchGroup(group);
                remote.StartAllScriptsAction = () => StartAllScripts();
                remote.StopAllScriptsAction = () => StopAllScripts();
                remote.LoadScriptAllAction = path => BroadcastScriptAction(path, WM_SKUA_LOAD_SCRIPT);
                remote.HeadlessAllAction = enabled => HeadlessAll(enabled);
                remote.ReloginAllAction = () => ReloginAll();
                remote.BroadcastArmySchedulerAction = playlistJson => BroadcastArmyScheduler(playlistJson);
                remote.StopArmySchedulerAction = () => StopArmyScheduler();
                remote.TabsInfoProvider = () => GetTabsInfoList();
            }
        }
        catch { }

        StrongReferenceMessenger.Default.Register<TabbedHostWindow, LoadScriptMessage, int>(this, (int)MessageChannels.ScriptStatus, (r, m) => r.BroadcastScriptAction(m.Path, WM_SKUA_LOAD_SCRIPT));
        StrongReferenceMessenger.Default.Register<TabbedHostWindow, ScriptSchedulerViewModel.ArmySchedulerMessage>(this, (r, m) => r.OnArmySchedulerStart(m));
        StrongReferenceMessenger.Default.Register<TabbedHostWindow, ScriptSchedulerViewModel.ArmySchedulerStopMessage>(this, (r, m) => r.OnArmySchedulerStop(m));

        StartPipeServer();

        TabScrollViewer.PointerWheelChanged += (s, e) =>
        {
            if (e.Delta.Y != 0)
            {
                var newOffset = TabScrollViewer.Offset.X - (e.Delta.Y * 80);
                TabScrollViewer.Offset = new Vector(Math.Max(0, newOffset), 0);
                UpdateTabScrollButtons();
                e.Handled = true;
            }
        };

        TabScrollViewer.PropertyChanged += (s, e) =>
        {
            if (e.Property == ScrollViewer.OffsetProperty ||
                e.Property == ScrollViewer.ExtentProperty ||
                e.Property == ScrollViewer.ViewportProperty)
            {
                UpdateTabScrollButtons();
            }
        };

        var titleSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        titleSyncTimer.Tick += (s, e) => SyncTabTitles();
        titleSyncTimer.Start();

        GridViewBorder.PointerEntered += GridViewBorder_PointerEntered;
        GridViewBorder.PointerExited += GridViewBorder_PointerExited;
        GlobeBorder.PointerEntered += GlobeBorder_PointerEntered;
        GlobeBorder.PointerExited += GlobeBorder_PointerExited;
    }

    private void SyncTabTitles()
    {
        if (_isClosing || _tabs.Count == 0) return;

        UpdateQuickLaunchStatuses();
        var entries = _tabs.Select(kvp => (Tab: kvp.Key, Pid: kvp.Value?.Process?.Id ?? 0)).ToList();

        Task.Run(() =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "VibeSkuaTabs");
            if (!Directory.Exists(dir)) return;

            var updates = new List<(TabItem Tab, string Username)>();
            var locations = new List<(int Pid, ArmyClientLocation Location)>();
            var loggedOutPids = new List<int>();

            foreach (var (tab, pid) in entries)
            {
                if (pid == 0) continue;
                try
                {
                    string file = Path.Combine(dir, $"{pid}.txt");
                    if (File.Exists(file))
                    {
                        using Process process = Process.GetProcessById(pid);
                        if (!process.HasExited
                            && string.Equals(process.ProcessName, Process.GetCurrentProcess().ProcessName, StringComparison.OrdinalIgnoreCase)
                            && File.GetLastWriteTimeUtc(file) >= process.StartTime.ToUniversalTime())
                        {
                            string username = File.ReadAllText(file).Trim();
                            if (!string.IsNullOrWhiteSpace(username))
                                updates.Add((tab, username));
                        }
                    }

                    string locationFile = Path.Combine(dir, $"{pid}.location.json");
                    if (File.Exists(locationFile))
                    {
                        string locationJson = File.ReadAllText(locationFile);
                        using JsonDocument locationDocument = JsonDocument.Parse(locationJson);
                        if (locationDocument.RootElement.TryGetProperty("LoggedIn", out JsonElement loggedIn)
                            && loggedIn.ValueKind == JsonValueKind.False)
                        {
                            loggedOutPids.Add(pid);
                            // Clear the shared identity record so every host stops treating this
                            // still-open but logged-out client as an active account.
                            File.WriteAllText(Path.Combine(dir, $"{pid}.txt"), string.Empty);
                        }

                        ArmyClientLocation? location = JsonSerializer.Deserialize<ArmyClientLocation>(locationJson);
                        if (location != null
                            && !string.IsNullOrWhiteSpace(location.Map)
                            && location.UpdatedUtc >= DateTime.UtcNow.AddSeconds(-5))
                            locations.Add((pid, location));
                    }
                }
                catch { }
            }

            if ((updates.Count > 0 || locations.Count > 0 || loggedOutPids.Count > 0) && !_isClosing)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isClosing) return;

                    foreach (int pid in loggedOutPids)
                    {
                        TabInfo? tabInfo = _tabs.Values.FirstOrDefault(info => info.Process?.Id == pid);
                        tabInfo?.AccountReservation?.Dispose();
                        if (tabInfo is not null)
                            tabInfo.AccountReservation = null;

                        updates.RemoveAll(update =>
                            _tabs.TryGetValue(update.Tab, out TabInfo? updateInfo)
                            && updateInfo.Process?.Id == pid);
                    }

                    foreach (var (pid, location) in locations)
                        RecordClientLocation(pid, location);
                    ThrottleBackgroundTabs(locations.Select(entry => entry.Pid).ToHashSet());

                    foreach (var (tab, username) in updates)
                    {
                        if (_tabs.TryGetValue(tab, out TabInfo? tInfo))
                        {
                            // Complete the request when the process reports its logged-in identity.
                            if (tInfo.LaunchCompletion != null)
                                CompleteTabLaunch(tInfo, string.Equals(tInfo.Username, username, StringComparison.OrdinalIgnoreCase));

                            // Keep the actual logged-in identity even when the tab has a custom display name.
                            tInfo.Username = username;
                            if (tInfo.AccountReservation is null)
                                tInfo.AccountReservation = TryAcquireAccountReservation(username);
                            if (tInfo.IsCustomNamed)
                                continue;
                        }

                        if (tab.Header is StackPanel headerPanel)
                        {
                            var titleBlock = headerPanel.Children.OfType<TextBlock>().FirstOrDefault(tb => tb.Text != "✕");
                            var editBox = headerPanel.Children.OfType<TextBox>().FirstOrDefault();
                            if (titleBlock != null && (titleBlock.Text.StartsWith("User ") || titleBlock.Text.StartsWith("Skua ") || titleBlock.Text != username))
                            {
                                titleBlock.Text = username;
                                if (editBox != null) editBox.Text = username;
                            }
                        }
                    }
                }, DispatcherPriority.Background);
            }
        });
    }

    #region Lifecycle

    private void TabbedHostWindow_Opened(object? sender, EventArgs e)
    {
        _hostHwnd = this.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (_hostHwnd != IntPtr.Zero)
        {
            HotKeys.HostHwnd = _hostHwnd;
            _subclassProc = HostWindowSubclassProc;
            SetWindowSubclass(_hostHwnd, _subclassProc, 1, IntPtr.Zero);

            // Clicking a tab's game window activates it, and Windows lifts it above an open host dialog.
            _foregroundHookProc = OnForegroundChanged;
            _foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero,
                _foregroundHookProc, 0, 0, WINEVENT_OUTOFCONTEXT);
        }

        HotKeys.RegisterSkuaPid((uint)Environment.ProcessId);
        HotKeys.GetChildHwndForPid = (pid) =>
        {
            var tab = _tabs.Values.FirstOrDefault(t => t.Process != null && (uint)t.Process.Id == pid);
            return tab?.ChildHwnd ?? IntPtr.Zero;
        };
        HotKeys.IsOwnTabPid = (pid) => _tabs.Values.Any(t => t.Process != null && (uint)t.Process.Id == pid);

        try
        {
            var themeService = Ioc.Default.GetService<IThemeService>();
            if (themeService != null)
            {
                void RefreshNativeTitleBar()
                {
                    if (themeService is Skua.Shared.Avalonia.Services.AvaloniaThemeService currentTheme)
                    {
                        MainTitleBar.UseAccentBackground = currentTheme.UseAccentOnMainTitleBar;
                        Skua.Shared.Avalonia.Services.ThemeResourceApplicator.ApplyTitleBarTheme(this, themeService.IsDarkTheme,
                            currentTheme.UseAccentOnMainTitleBar ? currentTheme.PrimaryColor : (Color?)null,
                            currentTheme.UseAccentOnMainTitleBar ? currentTheme.PrimaryForegroundColor : (Color?)null);
                    }
                    else
                    {
                        MainTitleBar.UseAccentBackground = false;
                        Skua.Shared.Avalonia.Services.ThemeResourceApplicator.ApplyTitleBarTheme(this, themeService.IsDarkTheme);
                    }
                }

                // Preset changes and single-scheme edits use separate events. Listen to both so
                // changing a custom primary/foreground color cannot leave the native caption stale.
                themeService.ThemeChanged += _ => Dispatcher.UIThread.Post(RefreshNativeTitleBar, DispatcherPriority.Background);
                themeService.SchemeChanged += (_, _) => Dispatcher.UIThread.Post(RefreshNativeTitleBar, DispatcherPriority.Background);
                if (themeService is Skua.Shared.Avalonia.Services.AvaloniaThemeService avaloniaTheme)
                    Skua.Shared.Avalonia.Services.ThemeResourceApplicator.ApplyTitleBarTheme(this, themeService.IsDarkTheme,
                            avaloniaTheme.UseAccentOnMainTitleBar ? avaloniaTheme.PrimaryColor : (Color?)null,
                            avaloniaTheme.UseAccentOnMainTitleBar ? avaloniaTheme.PrimaryForegroundColor : (Color?)null);
                else
                    Skua.Shared.Avalonia.Services.ThemeResourceApplicator.ApplyTitleBarTheme(this, themeService.IsDarkTheme);
            }
        }
        catch { }

        try
        {
            Ioc.Default.GetRequiredService<IHotKeyService>().Reload();
        }
        catch { }

        // Avalonia can raise Opened again after a hidden window is shown. Only launch
        // the startup instance once; subsequent tray restores must reuse existing tabs.
        if (!_initialInstanceStarted)
        {
            _initialInstanceStarted = true;
            AddNewInstance(_initialArgs);
        }
    }

    private IntPtr HostWindowSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, IntPtr dwRefData)
    {
        if (uMsg == HotKeys.WM_SKUA_RELOAD_HOTKEYS)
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

        if (uMsg == HotKeys.WM_SKUA_LOAD_SCRIPT_ALL)
        {
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    var windowService = Ioc.Default.GetRequiredService<IWindowService>();
                    windowService.RegisterManagedWindow("Script Repo", Ioc.Default.GetRequiredService<ScriptRepoViewModel>());
                    windowService.ShowManagedWindow("Script Repo");
                }
                catch { }
            });
            return IntPtr.Zero;
        }

        if (uMsg == 0x001A /* WM_SETTINGCHANGE */ || uMsg == 0x031A /* WM_THEMECHANGED */ || uMsg == 0x0320 /* WM_DWMCOLORIZATIONCOLORCHANGED */)
        {
            IntPtr res = DefSubclassProc(hWnd, uMsg, wParam, lParam);
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    var themeService = Ioc.Default.GetService<IThemeService>();
                    bool isDark = themeService?.IsDarkTheme ?? true;
                    if (themeService is Skua.Shared.Avalonia.Services.AvaloniaThemeService avaloniaTheme)
                        Skua.Shared.Avalonia.Services.ThemeResourceApplicator.ApplyTitleBarTheme(this, isDark,
                            avaloniaTheme.UseAccentOnMainTitleBar ? avaloniaTheme.PrimaryColor : (Color?)null,
                            avaloniaTheme.UseAccentOnMainTitleBar ? avaloniaTheme.PrimaryForegroundColor : (Color?)null);
                    else
                        Skua.Shared.Avalonia.Services.ThemeResourceApplicator.ApplyTitleBarTheme(this, isDark);
                }
                catch { }
            });
            return res;
        }

        if (uMsg == WM_NCACTIVATE)
        {
            if (wParam == IntPtr.Zero)
            {
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    GetWindowThreadProcessId(fg, out uint fgPid);
                    uint currentPid = (uint)Environment.ProcessId;
                    if (fgPid == currentPid || _tabs.Values.Any(t => t.Process != null && !t.Process.HasExited && (uint)t.Process.Id == fgPid))
                    {
                        return DefSubclassProc(hWnd, uMsg, (IntPtr)1, lParam);
                    }
                }
            }
        }

        if (uMsg == WM_SKUA_CHILD_READY)
        {
            IntPtr childHwnd = wParam;
            int pid = lParam.ToInt32();

            Dispatcher.UIThread.Post(() =>
            {
                if (_isClosing || childHwnd == IntPtr.Zero) return;

                TabInfo? targetInfo = _tabs.Values.FirstOrDefault(t => t.Process != null && t.Process.Id == pid);
                if (targetInfo != null)
                {
                    AttachChildWindow(targetInfo, childHwnd);
                }
            });
            return IntPtr.Zero;
        }

        // A tab changed ShowFPS itself (hotkey, its options window, a script): match the checkbox, which re-broadcasts
        // it to every tab.
        if (uMsg == WM_SKUA_CHILD_OPTION)
        {
            int optionId = wParam.ToInt32();
            bool value = lParam.ToInt32() == 1;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_isClosing && optionId == 11)
                    MenuShowFps.IsChecked = value;
            });
            return IntPtr.Zero;
        }

        // A child moved onto a monitor with another scale may have resized itself. Its new size is invisible to the
        // position cache, so place it again.
        if (uMsg == WM_SKUA_CHILD_DPICHANGED)
        {
            Dispatcher.UIThread.Post(RepositionWithFreshCache, DispatcherPriority.Loaded);
            return IntPtr.Zero;
        }

        if (uMsg == WM_ENTERSIZEMOVE)
        {
            IntPtr res = DefSubclassProc(hWnd, uMsg, wParam, lParam);
            _isDraggingWindow = false;
            _lastX = -99999;
            _lastY = -99999;
            DoReposition();
            _isDraggingWindow = true;
            return res;
        }

        if (uMsg == WM_EXITSIZEMOVE || uMsg == 0x0215 /* WM_CAPTURECHANGED */)
        {
            IntPtr res = DefSubclassProc(hWnd, uMsg, wParam, lParam);
            _isDraggingWindow = false;
            _lastX = -99999;
            _lastY = -99999;
            DoReposition();
            return res;
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void AttachChildWindow(TabInfo info, IntPtr childHwnd)
    {
        if (info.ChildHwnd != IntPtr.Zero) return;

        info.ChildHwnd = childHwnd;
        if (info.Process != null)
            HotKeys.RegisterSkuaPid((uint)info.Process.Id);
        if (HotKeys.ActiveChildHwnd == IntPtr.Zero)
            HotKeys.ActiveChildHwnd = childHwnd;

        int exStyle = GetWindowLong(childHwnd, GWL_EXSTYLE);
        exStyle |= WS_EX_TOOLWINDOW;
        SetWindowLong(childHwnd, GWL_EXSTYLE, exStyle);
        SetWindowLongAny(childHwnd, GWL_HWNDPARENT, _hostHwnd);

        if (_isGridViewEnabled)
        {
            PostMessage(childHwnd, WM_SKUA_GRIDVIEW, new IntPtr(1), IntPtr.Zero);
        }

        // The tab re-applies it after it logs in (ScriptOption), so sending it before login is enough.
        if (MenuShowFps.IsChecked)
            PostMessage(childHwnd, WM_SKUA_SET_OPTION, new IntPtr(11), new IntPtr(1));

        DoReposition();
        KeepGameWindowsBelowHostWindows();

        _isSpawning = false;
        ProcessNextSpawn();
    }

    /// <summary>
    /// Places the tabs' game windows directly below the host's own windows (message boxes and other dialogs).
    /// The game windows belong to the tab processes but are owned by the host, so they share a z-order band with the
    /// host's dialogs. A game window that attaches after a dialog opened, or a dialog opened while the client has no
    /// foreground rights, otherwise leaves the modal dialog hidden behind the game and the client looks frozen.
    /// </summary>
    /// <summary>A modal dialog disables its owner, so a disabled host means one of its dialogs is open.</summary>
    private bool IsHostModalOpen => _hostHwnd != IntPtr.Zero && !IsWindowEnabled(_hostHwnd);

    private void OnForegroundChanged(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint idEventThread, uint dwmsEventTime)
    {
        if (_isClosing || hwnd == IntPtr.Zero || !IsHostModalOpen)
            return;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (_tabs.Values.Any(t => t.Process != null && !t.Process.HasExited && (uint)t.Process.Id == pid))
            KeepGameWindowsBelowHostWindows();
    }

    public void KeepGameWindowsBelowHostWindows()
    {
        if (_hostHwnd == IntPtr.Zero
            || Application.Current?.ApplicationLifetime is not global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            return;

        HashSet<IntPtr> hostWindows = new();
        foreach (Window window in desktop.Windows)
        {
            if (window == this || !window.IsVisible)
                continue;
            IntPtr hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (hwnd != IntPtr.Zero)
                hostWindows.Add(hwnd);
        }
        if (hostWindows.Count == 0)
            return;

        // Owned windows sit above their owner, so the first host window found walking up from the host is the lowest.
        IntPtr lowest = IntPtr.Zero;
        IntPtr cursor = _hostHwnd;
        for (int i = 0; i < 256 && lowest == IntPtr.Zero; i++)
        {
            cursor = GetWindow(cursor, GW_HWNDPREV);
            if (cursor == IntPtr.Zero)
                break;
            if (hostWindows.Contains(cursor))
                lowest = cursor;
        }
        if (lowest == IntPtr.Zero)
            return;

        foreach (TabInfo info in _tabs.Values)
        {
            if (info.ChildHwnd != IntPtr.Zero)
                SetWindowPos(info.ChildHwnd, lowest, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        _isClosing = true;
        if (_foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }
        App.DisposeTrayIcon();
        try { _pipeCts.Cancel(); } catch { }

        var tabsToClose = _tabs.Values.ToList();
        _tabs.Clear();

        foreach (var info in tabsToClose)
        {
            try
            {
                if (info.ChildHwnd != IntPtr.Zero)
                    ShowWindow(info.ChildHwnd, SW_HIDE);
                if (!info.Process.HasExited)
                {
                    info.Process.Kill();
                    info.Process.WaitForExit(500);
                }
                try { File.Delete(Path.Combine(Path.GetTempPath(), "VibeSkuaTabs", $"{info.Process.Id}.txt")); } catch { }
                try { File.Delete(Path.Combine(Path.GetTempPath(), "VibeSkuaTabs", $"{info.Process.Id}.location.json")); } catch { }
                try { File.Delete(Path.Combine(Path.GetTempPath(), "VibeSkuaTabs", $"{info.Process.Id}.remote.txt")); } catch { }
                _latestClientLocations.Remove(info.Process.Id);
                _lastRecordedLocationByPid.Remove(info.Process.Id);
            }
            catch { }
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Instance = null;
        App.DisposeTrayIcon();
        try
        {
            App.AppMutex?.ReleaseMutex();
            App.AppMutex?.Dispose();
            App.AppMutex = null;
        }
        catch { }

        Task.Run(async () =>
        {
            await Task.Delay(300);
            Environment.Exit(0);
        });
    }

    #endregion Lifecycle

    #region Pipe Server

    private void StartPipeServer()
    {
        Task.Run(async () =>
        {
            while (!_isClosing && !_pipeCts.Token.IsCancellationRequested)
            {
                NamedPipeServerStream? pipeServer = null;
                try
                {
                    pipeServer = new NamedPipeServerStream(
                        App.HostPipeName,
                        PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    using var reg = _pipeCts.Token.Register(() =>
                    {
                        try { pipeServer?.Dispose(); } catch { }
                    });

                    await pipeServer.WaitForConnectionAsync(_pipeCts.Token);

                    using (pipeServer)
                    using (StreamReader sr = new(pipeServer))
                    {
                        string? line = await sr.ReadLineAsync();
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            if (line.StartsWith("ARTWORK|", StringComparison.Ordinal))
                            {
                                string encodedPath = line.Substring("ARTWORK|".Length);
                                Dispatcher.UIThread.Post(() =>
                                {
                                    try
                                    {
                                        string artworkPath = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encodedPath));
                                        Skua.Shared.Avalonia.Controls.Shell.WindowTitleBar.SetArtworkPath(
                                            string.IsNullOrWhiteSpace(artworkPath) ? null : artworkPath);
                                    }
                                    catch (Exception ex)
                                    {
                                        Trace.WriteLine($"VibeSkua artwork sync failed: {ex.GetType().Name}: {ex.Message}");
                                    }
                                });
                            }
                            else if (line.StartsWith("THEME|", StringComparison.Ordinal))
                            {
                                string themePayload = line.Substring("THEME|".Length);
                                bool useAccentOnMainTitleBar = false;
                                string themeCsv = themePayload;
                                int separatorIndex = themePayload.IndexOf('|');
                                if (separatorIndex >= 0 &&
                                    bool.TryParse(themePayload[..separatorIndex], out bool parsedAccentSetting))
                                {
                                    useAccentOnMainTitleBar = parsedAccentSetting;
                                    themeCsv = themePayload[(separatorIndex + 1)..];
                                }

                                Dispatcher.UIThread.Post(() =>
                                {
                                    try
                                    {
                                        Skua.Shared.Avalonia.Services.ThemeItem? themeItem =
                                            Skua.Shared.Avalonia.Services.ThemeItem.FromString(themeCsv);
                                        if (themeItem is not null &&
                                            Ioc.Default.GetService<IThemeService>() is Skua.Shared.Avalonia.Services.AvaloniaThemeService themeService)
                                        {
                                            themeService.ApplyExternalThemeSnapshot(themeItem, useAccentOnMainTitleBar);
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        Trace.WriteLine($"VibeSkua theme sync failed: {ex.GetType().Name}: {ex.Message}");
                                    }
                                });
                            }
                            else
                            {
                                bool launchRequest = line.StartsWith("LAUNCH|", StringComparison.Ordinal);
                                string requestPayload = launchRequest ? line["LAUNCH|".Length..] : line;
                                string[]? parsedArgs = null;
                                try
                                {
                                    if (launchRequest || requestPayload.TrimStart().StartsWith("["))
                                        parsedArgs = JsonSerializer.Deserialize<string[]>(requestPayload);
                                }
                                catch (JsonException) { }

                                if (launchRequest)
                                {
                                    bool queued = parsedArgs is not null
                                        && await Dispatcher.UIThread.InvokeAsync(() => AddNewInstance(parsedArgs));
                                    using StreamWriter writer = new(pipeServer, System.Text.Encoding.UTF8, 1024, leaveOpen: true);
                                    await writer.WriteLineAsync(queued ? "ACK" : "NACK");
                                    await writer.FlushAsync();
                                }
                                else
                                {
                                    parsedArgs ??= ParseRawCommandLine(line);
                                    Dispatcher.UIThread.Post(() => AddNewInstance(parsedArgs));
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    try { pipeServer?.Dispose(); } catch { }
                    break;
                }
                catch
                {
                    try { pipeServer?.Dispose(); } catch { }
                    if (_isClosing || _pipeCts.Token.IsCancellationRequested) break;
                    await Task.Delay(100);
                }
            }
        });
    }

    private static string[] ParseRawCommandLine(string? cmdLine)
    {
        if (string.IsNullOrWhiteSpace(cmdLine))
            return Array.Empty<string>();

        List<string> args = new();
        bool inQuotes = false;
        var current = new System.Text.StringBuilder();

        for (int i = 0; i < cmdLine.Length; i++)
        {
            char c = cmdLine[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    args.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
            args.Add(current.ToString());

        return args.ToArray();
    }

    #endregion Pipe Server

    #region Tab Switching & Positioning

    private const int WM_SKUA_GRIDVIEW = 0x0400 + 444;
    private const int WM_SKUA_START_SCRIPT = 0x0400 + 445;
    private const int WM_SKUA_STOP_SCRIPT = 0x0400 + 446;
    private const int WM_SKUA_LOGIN = 0x0400 + 447;
    private const int WM_SKUA_LOGOUT = 0x0400 + 448;
    private const int WM_SKUA_JUMP_MAP = 0x0400 + 449;
    private const int WM_SKUA_SET_OPTION = 0x0400 + 450;
    private const int WM_SKUA_THROTTLE = 0x0400 + 452;
    private const int WM_SKUA_LOAD_SCRIPT = 0x0400 + 453;
    private const int WM_SKUA_ARMY_SCHEDULER = 0x0400 + 454;
    private const int WM_SKUA_ARMY_SCHEDULER_STOP = 0x0400 + 455;
    private const int WM_SKUA_CHECK_LOGIN = 0x0400 + 456;
    private const int WM_SKUA_JUMP_PLAYER = 0x0400 + 457;
    private const int WM_SKUA_AUTO_ATTACK = 0x0400 + 459;

    private async void OnArmySchedulerStart(ScriptSchedulerViewModel.ArmySchedulerMessage m)
    {
        m.Handled = true;
        try
        {
            var dialogService = Ioc.Default.GetRequiredService<IDialogService>();

            // Asked off the window thread and all at once, each with a limit: clients that stopped answering cost one
            // limit in all, and the window stays responsive meanwhile.
            IntPtr[] children = _tabs.Values.Select(info => info.ChildHwnd).Where(hwnd => hwnd != IntPtr.Zero).ToArray();
            bool[] loggedIn = await Task.WhenAll(children.Select(hwnd => Task.Run(() => IsChildLoggedIn(hwnd))));
            int notLoggedInCount = loggedIn.Count(answer => !answer);

            if (notLoggedInCount > 0)
            {
                dialogService.ShowMessageBox($"Cannot start Army Scheduler! {notLoggedInCount} account(s) are not logged in or not responding. Please log them in first.", "Army Scheduler Error");
                return;
            }

            string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "skua_global_playlist.json");
            var data = m.Queue.Select(x => new ScriptSchedulerViewModel.SavedScriptItem { Path = x.Path, Id = x.Id, Name = x.Name, OptionsProfile = x.OptionsProfile }).ToList();
            System.IO.File.WriteAllText(tempFile, System.Text.Json.JsonSerializer.Serialize(data));

            foreach (var info in _tabs.Values)
                if (info.ChildHwnd != IntPtr.Zero)
                    PostMessage(info.ChildHwnd, WM_SKUA_ARMY_SCHEDULER, IntPtr.Zero, IntPtr.Zero);

            dialogService.ShowMessageBox("Army Scheduler payload has been broadcasted. All active accounts will now seamlessly rebuild their queues and begin executing the playlist.", "Army Scheduler Started");
        }
        catch { }
    }

    private static bool IsChildLoggedIn(IntPtr childHwnd)
    {
        IntPtr answered = SendMessageTimeout(childHwnd, (uint)WM_SKUA_CHECK_LOGIN, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 2000, out IntPtr loggedIn);
        return answered != IntPtr.Zero && loggedIn.ToInt32() != 0;
    }

    private void OnArmySchedulerStop(ScriptSchedulerViewModel.ArmySchedulerStopMessage m)
    {
        m.Handled = true;
        try
        {
            foreach (var info in _tabs.Values)
                if (info.ChildHwnd != IntPtr.Zero)
                    PostMessage(info.ChildHwnd, WM_SKUA_ARMY_SCHEDULER_STOP, IntPtr.Zero, IntPtr.Zero);

            var dialogService = Ioc.Default.GetRequiredService<IDialogService>();
            dialogService.ShowMessageBox("Stop signal has been successfully broadcasted. All accounts are now halting their schedulers.", "Army Scheduler Stopped");
        }
        catch { }
    }

    private void MenuItem_ArmyScheduler_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var windowService = Ioc.Default.GetRequiredService<IWindowService>();
            windowService.RegisterManagedWindow("Scheduler", Ioc.Default.GetRequiredService<ScriptSchedulerViewModel>());
            windowService.RegisterManagedWindow("Script Repo", Ioc.Default.GetRequiredService<ScriptRepoViewModel>());
            windowService.ShowManagedWindow("Scheduler");
        }
        catch (Exception ex)
        {
            Ioc.Default.GetRequiredService<IDialogService>().ShowMessageBox(ex.ToString(), "Error Opening Scheduler");
        }
    }

    private bool _ignoreSelectionChange = false;

    public void EnterGridView()
    {
        if (_tabs.Count <= 1 || _isTogglingGridView) return;

        _isTogglingGridView = true;
        try
        {
            _lastGridViewToggleTime = DateTime.UtcNow;
            _isGridViewEnabled = true;
            UpdateGridViewBorderColor();

            foreach (var info in _tabs.Values)
            {
                if (info.ChildHwnd != IntPtr.Zero)
                {
                    PostMessage(info.ChildHwnd, WM_SKUA_GRIDVIEW, new IntPtr(1), IntPtr.Zero);
                }
            }

            if (InstancesTabControl.SelectedItem is TabItem currentTab)
                _lastSelectedTab = currentTab;
            _lastSelectedTab ??= InstancesTabControl.Items.OfType<TabItem>().FirstOrDefault();

            _ignoreSelectionChange = true;
            InstancesTabControl.SelectedItem = null;
            _ignoreSelectionChange = false;

            DoReposition();
        }
        finally
        {
            _isTogglingGridView = false;
        }
    }

    public void ExitGridView()
    {
        if (_isTogglingGridView) return;

        _isTogglingGridView = true;
        try
        {
            _lastGridViewToggleTime = DateTime.UtcNow;
            _isGridViewEnabled = false;
            UpdateGridViewBorderColor();

            foreach (var info in _tabs.Values)
            {
                if (info.ChildHwnd != IntPtr.Zero)
                {
                    PostMessage(info.ChildHwnd, WM_SKUA_GRIDVIEW, IntPtr.Zero, IntPtr.Zero);
                }
            }

            _ignoreSelectionChange = true;
            if (_lastSelectedTab != null && InstancesTabControl.Items.Contains(_lastSelectedTab))
            {
                InstancesTabControl.SelectedItem = _lastSelectedTab;
            }
            else
            {
                var firstTab = InstancesTabControl.Items.OfType<TabItem>().FirstOrDefault();
                if (firstTab != null)
                    InstancesTabControl.SelectedItem = firstTab;
            }
            _ignoreSelectionChange = false;

            DoReposition();
        }
        finally
        {
            _isTogglingGridView = false;
        }
    }

    private void GridViewBorder_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;

        if (DateTime.UtcNow - _lastGridViewToggleTime < _gridViewToggleCooldown)
            return;

        if (_isGridViewEnabled)
        {
            ExitGridView();
        }
        else
        {
            if (_tabs.Count <= 1)
            {
                // If only 1 account, Grid View has nothing to tile; guarantee normal tab view
                ExitGridView();
                return;
            }
            EnterGridView();
        }
    }

    private void GridViewBorder_PointerEntered(object? sender, PointerEventArgs e)
    {
        if (!_isGridViewEnabled)
            GridViewBorder[!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaNavHoverBrush");
    }

    private void GridViewBorder_PointerExited(object? sender, PointerEventArgs e)
    {
        if (!_isGridViewEnabled)
            GridViewBorder[!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaSurfaceAltBrush");
    }

    private void AddTabButton_Click(object? sender, RoutedEventArgs e)
    {
        AddNewInstance();
    }

    private void AccountLaunchToggle_Click(object? sender, RoutedEventArgs e)
    {
        RefreshQuickLaunchAccounts();
    }

    private void AccountQuickLaunchSearch_TextChanged(object? sender, TextChangedEventArgs e)
    {
        FilterQuickLaunchAccounts();
    }

    private void AccountQuickLaunchSelectAll_Click(object? sender, RoutedEventArgs e)
    {
        string search = AccountQuickLaunchSearch.Text?.Trim() ?? string.Empty;
        foreach ((string Username, string DisplayName) account in _quickLaunchAccounts)
        {
            if (string.IsNullOrWhiteSpace(search)
                || account.Username.Contains(search, StringComparison.OrdinalIgnoreCase)
                || account.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase))
                _quickLaunchSelection.Add(account.Username);
        }

        FilterQuickLaunchAccounts();
    }

    private void AccountQuickLaunchClear_Click(object? sender, RoutedEventArgs e)
    {
        _quickLaunchSelection.Clear();
        FilterQuickLaunchAccounts();
    }

    private void AccountQuickLaunchLaunch_Click(object? sender, RoutedEventArgs e)
    {
        LaunchSelectedQuickAccounts();
    }

    private void LaunchSelectedQuickAccounts()
    {
        List<string> selectedUsernames = _quickLaunchAccounts
            .Where(account => _quickLaunchSelection.Contains(account.Username))
            .Select(account => account.Username)
            .ToList();
        if (selectedUsernames.Count == 0)
            return;

        LaunchAccountBatch(selectedUsernames);
        _quickLaunchSelection.Clear();
        FilterQuickLaunchAccounts();
    }

    private void AccountQuickLaunchNewWindow_Click(object? sender, RoutedEventArgs e)
    {
        LaunchSelectedQuickAccountsInNewWindow();
    }

    private void LaunchSelectedQuickAccountsInNewWindow()
    {
        List<string> selectedUsernames = _quickLaunchAccounts
            .Where(account => _quickLaunchSelection.Contains(account.Username))
            .Select(account => account.Username)
            .ToList();
        if (selectedUsernames.Count == 0)
            return;

        LaunchAccountsInNewWindow(selectedUsernames);
        _quickLaunchSelection.Clear();
        FilterQuickLaunchAccounts();
    }

    private void AccountQuickLaunchGroupLaunch_Click(object? sender, RoutedEventArgs e)
    {
        if (AccountQuickLaunchGroupCombo.SelectedItem is not ComboBoxItem selectedItem
            || selectedItem.Tag is not string groupName)
            return;

        GroupData? group = _quickLaunchGroups.FirstOrDefault(item =>
            string.Equals(item.Name, groupName, StringComparison.OrdinalIgnoreCase));
        if (group?.Accounts != null)
            LaunchAccountBatch(group.Accounts);
    }

    private void AccountQuickLaunchGroupNewWindow_Click(object? sender, RoutedEventArgs e)
    {
        if (AccountQuickLaunchGroupCombo.SelectedItem is not ComboBoxItem selectedItem
            || selectedItem.Tag is not string groupName)
            return;

        GroupData? group = _quickLaunchGroups.FirstOrDefault(item =>
            string.Equals(item.Name, groupName, StringComparison.OrdinalIgnoreCase));
        if (group?.Accounts != null)
            LaunchAccountsInNewWindow(group.Accounts);
    }

    private void LaunchAccountsInNewWindow(IEnumerable<string> usernames)
    {
        List<string> accounts = usernames
            .Where(username => !string.IsNullOrWhiteSpace(username))
            .Select(username => username.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (accounts.Count == 0)
            return;

        _quickLaunchFailed.Clear();

        try
        {
            ISettingsService settings = Ioc.Default.GetRequiredService<ISettingsService>();
            settings.ReloadSettings();
            Dictionary<string, AccountData>? savedAccounts = settings.Get<Dictionary<string, AccountData>>("ManagedAccounts");
            string defaultServer = settings.Get("LastServer", "Twilly") ?? "Twilly";

            List<string[]> launchArguments = [];
            int alreadyRunning = 0;
            int unavailable = 0;

            foreach (string username in accounts)
            {
                // Never duplicate an account that is already running in any VibeSkua host.
                if (FindExistingAccountTab(username) is not null
                    || IsExternalAccountRunning(username))
                {
                    alreadyRunning++;
                    continue;
                }

                if (savedAccounts is null || !savedAccounts.TryGetValue(username, out AccountData? account) || account is null)
                {
                    unavailable++;
                    continue;
                }

                string password = account.Password ?? string.Empty;
                if (password.StartsWith("enc:", StringComparison.Ordinal))
                {
                    try
                    {
                        password = Skua.Core.Utils.CryptoUtils.Decrypt(password);
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"Could not decrypt saved password for '{username}': {ex.Message}");
                        unavailable++;
                        continue;
                    }
                }

                launchArguments.Add(["-u", username, "-p", password, "-s", defaultServer]);
            }

            if (launchArguments.Count == 0)
            {
                AccountQuickLaunchProgressPanel.IsVisible = true;
                AccountQuickLaunchProgressBar.Value = 100;
                AccountQuickLaunchProgressText.Text = alreadyRunning > 0
                    ? $"No new window needed · {alreadyRunning} already running · {unavailable} unavailable"
                    : $"No accounts available to launch · {unavailable} unavailable";
                AccountQuickLaunchRetryButton.IsVisible = false;
                return;
            }

            string hostInstanceId = Guid.NewGuid().ToString("N");
            ProcessStartInfo startInfo = Skua.Core.ClientLauncher.CreateWindowStart();
            startInfo.ArgumentList.Add("--host-instance");
            startInfo.ArgumentList.Add(hostInstanceId);
            foreach (string argument in launchArguments[0])
                startInfo.ArgumentList.Add(argument);

            // Kept (not disposed here) so the background watcher below can tell when the new window closes.
            Process newHost = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Windows did not return a process for the new VibeSkua window.");

            AccountQuickLaunchProgressPanel.IsVisible = true;
            AccountQuickLaunchProgressBar.Value = 0;
            AccountQuickLaunchProgressText.Text = "Opening separate VibeSkua window...";
            AccountQuickLaunchRetryButton.IsVisible = false;

            _ = Task.Run(async () =>
            {
                using Process hostProcess = newHost;
                int queued = 1;
                for (int i = 1; i < launchArguments.Count; i++)
                {
                    // Stops retrying the pipe as soon as the new window exits.
                    if (!await SendClientArgsToHostInstanceAsync(hostInstanceId, launchArguments[i], hostProcess))
                        break;
                    queued++;
                }

                List<string> queuedUsernames = launchArguments
                    .Take(queued)
                    .Select(arguments => arguments[1])
                    .ToList();
                List<string> undeliveredUsernames = launchArguments
                    .Skip(queued)
                    .Select(arguments => arguments[1])
                    .ToList();
                // Provisional until the end: undelivered accounts only count as failed if the window is still open.
                int failed = unavailable + undeliveredUsernames.Count;

                Dispatcher.UIThread.Post(() =>
                {
                    foreach (string username in queuedUsernames)
                        _quickLaunchPending.Add(username);
                    UpdateQuickLaunchStatuses();
                });

                bool hostClosed = false;
                int loggedIn = 0;
                HashSet<string> runningAccounts = new(StringComparer.OrdinalIgnoreCase);
                for (int elapsedSeconds = 0; elapsedSeconds < 180 && loggedIn < queuedUsernames.Count; elapsedSeconds++)
                {
                    // Its accounts can't log in once the new window is gone, so stop waiting for them.
                    if (HasProcessExited(hostProcess))
                    {
                        hostClosed = true;
                        break;
                    }

                    runningAccounts = GetRunningAccountUsernames();
                    loggedIn = queuedUsernames.Count(runningAccounts.Contains);
                    int currentLoggedIn = loggedIn;
                    int currentStarting = queuedUsernames.Count - currentLoggedIn;

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_isClosing)
                            return;

                        UpdateQuickLaunchStatuses();
                        AccountQuickLaunchProgressBar.Value = queuedUsernames.Count == 0
                            ? 100
                            : currentLoggedIn * 100d / queuedUsernames.Count;
                        AccountQuickLaunchProgressText.Text = currentStarting == 0
                            ? $"New window ready · {currentLoggedIn} accounts running · {alreadyRunning} already running · {failed} unavailable/failed"
                            : $"New window opened · {queued} queued · {currentLoggedIn}/{queuedUsernames.Count} logged in · {currentStarting} still starting · {alreadyRunning} already running · {failed} unavailable/failed";
                    });

                    if (currentStarting > 0)
                        await Task.Delay(1000);
                }

                // The window can also exit after the last scan (e.g. right after every account logged in), so check
                // once more and report from a fresh scan rather than a snapshot taken while it was still open.
                if (hostClosed || HasProcessExited(hostProcess))
                {
                    hostClosed = true;
                    runningAccounts = GetRunningAccountUsernames();
                    loggedIn = queuedUsernames.Count(runningAccounts.Contains);
                    failed = unavailable;
                }

                List<string> timedOutUsernames = queuedUsernames
                    .Where(username => !runningAccounts.Contains(username))
                    .ToList();
                int notStarted = timedOutUsernames.Count + (hostClosed ? undeliveredUsernames.Count : 0);
                Dispatcher.UIThread.Post(() =>
                {
                    foreach (string username in queuedUsernames)
                        CompleteQuickLaunchPending(username, runningAccounts.Contains(username));
                    // Decided once, here: a closed window's accounts are "Not running", not failed.
                    foreach (string username in timedOutUsernames.Concat(undeliveredUsernames))
                    {
                        if (hostClosed)
                            _quickLaunchFailed.Remove(username);
                        else
                            _quickLaunchFailed.Add(username);
                    }

                    UpdateQuickLaunchStatuses();
                    AccountQuickLaunchProgressBar.Value = 100;
                    AccountQuickLaunchProgressText.Text = hostClosed
                        ? $"New window closed · {loggedIn} running · {notStarted} not started · {alreadyRunning} already running · {failed} unavailable/undelivered"
                        : timedOutUsernames.Count > 0
                        ? $"New window launch timed out · {loggedIn} running · {timedOutUsernames.Count} timed out · {alreadyRunning} already running · {failed} unavailable/undelivered"
                        : $"New window ready · {loggedIn} accounts running · {alreadyRunning} already running · {failed} unavailable/undelivered";
                    AccountQuickLaunchRetryButton.IsVisible = _quickLaunchFailed.Count > 0;
                });
            });
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to open a separate VibeSkua window: {ex}");
            foreach (string username in accounts)
                _quickLaunchFailed.Add(username);
            AccountQuickLaunchProgressPanel.IsVisible = true;
            AccountQuickLaunchProgressBar.Value = 100;
            AccountQuickLaunchProgressText.Text = "Could not open a separate VibeSkua window. All requested accounts failed.";
            AccountQuickLaunchRetryButton.IsVisible = _quickLaunchFailed.Count > 0;
        }
    }

    private static async Task<bool> SendClientArgsToHostInstanceAsync(string hostInstanceId, string[] clientArgs, Process? hostProcess = null)
    {
        string pipeName = $"VibeSkuaTabHostPipe-{hostInstanceId}";
        string payload = $"LAUNCH|{JsonSerializer.Serialize(clientArgs)}";

        for (int attempt = 0; attempt < 30; attempt++)
        {
            // No point retrying a pipe whose window has exited.
            if (hostProcess is not null && HasProcessExited(hostProcess))
                return false;

            try
            {
                using NamedPipeClientStream pipeClient = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipeClient.ConnectAsync(500);
                using StreamWriter writer = new(pipeClient, System.Text.Encoding.UTF8, 1024, leaveOpen: true);
                await writer.WriteLineAsync(payload);
                await writer.FlushAsync();

                using StreamReader reader = new(pipeClient, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
                string? acknowledgement = await reader.ReadLineAsync();
                return string.Equals(acknowledgement, "ACK", StringComparison.Ordinal);
            }
            catch (TimeoutException)
            {
                await Task.Delay(200);
            }
            catch (IOException)
            {
                await Task.Delay(200);
            }
        }

        return false;
    }

    private void AccountQuickLaunchRetry_Click(object? sender, RoutedEventArgs e)
    {
        if (_quickLaunchFailed.Count > 0)
            LaunchAccountBatch(_quickLaunchFailed.ToArray());
    }

    private void LaunchAccountBatch(IEnumerable<string> usernames)
    {
        List<string> accounts = usernames
            .Where(username => !string.IsNullOrWhiteSpace(username))
            .Select(username => username.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (accounts.Count == 0)
            return;

        try
        {
            ISettingsService settings = Ioc.Default.GetRequiredService<ISettingsService>();
            settings.ReloadSettings();
            Dictionary<string, AccountData>? savedAccounts = settings.Get<Dictionary<string, AccountData>>("ManagedAccounts");

            // Retry applies only to failures from this batch.
            _quickLaunchFailed.Clear();

            int batchId = ++_quickLaunchBatchId;
            _quickLaunchBatchTotal = accounts.Count;
            _quickLaunchBatchCompleted = 0;
            _quickLaunchBatchAlreadyOpen = 0;
            _quickLaunchBatchFailed = 0;

            foreach (string username in accounts)
            {
                Action<bool> batchCompletion = success =>
                {
                    if (batchId != _quickLaunchBatchId)
                    {
                        UpdateQuickLaunchStatuses();
                        return;
                    }

                    _quickLaunchBatchCompleted++;
                    if (success)
                        _quickLaunchFailed.Remove(username);
                    else
                    {
                        _quickLaunchFailed.Add(username);
                        _quickLaunchBatchFailed++;
                    }

                    UpdateQuickLaunchStatuses();
                    UpdateQuickLaunchBatchProgress();
                };

                // Join an in-flight request before checking running state. The original
                // launch owns completion, so this batch must wait for its final result.
                if (_quickLaunchPending.Contains(username))
                {
                    if (!_quickLaunchPendingCallbacks.TryGetValue(username, out List<Action<bool>>? callbacks))
                    {
                        callbacks = [];
                        _quickLaunchPendingCallbacks[username] = callbacks;
                    }
                    callbacks.Add(batchCompletion);
                    continue;
                }

                TabItem? existingTab = FindExistingAccountTab(username);
                if (existingTab != null)
                {
                    FocusAccountTab(existingTab);
                    _quickLaunchBatchAlreadyOpen++;
                    _quickLaunchBatchCompleted++;
                    continue;
                }

                if (savedAccounts == null || !savedAccounts.ContainsKey(username))
                {
                    _quickLaunchFailed.Add(username);
                    _quickLaunchBatchFailed++;
                    _quickLaunchBatchCompleted++;
                    continue;
                }

                if (IsExternalAccountRunning(username))
                {
                    _quickLaunchBatchAlreadyOpen++;
                    _quickLaunchBatchCompleted++;
                    continue;
                }

                _quickLaunchPending.Add(username);
                _quickLaunchPendingCallbacks[username] = [batchCompletion];
                LaunchAccount(username, onCompleted: success => CompleteQuickLaunchPending(username, success));
            }
            UpdateQuickLaunchStatuses();
            UpdateQuickLaunchBatchProgress();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Quick Account Launch batch failed: {ex}");
            foreach (string username in accounts)
                _quickLaunchFailed.Add(username);
            _quickLaunchBatchTotal = accounts.Count;
            _quickLaunchBatchCompleted = accounts.Count;
            _quickLaunchBatchAlreadyOpen = 0;
            _quickLaunchBatchFailed = accounts.Count;
            UpdateQuickLaunchBatchProgress();
        }
    }

    private static bool HasProcessExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private void CompleteQuickLaunchPending(string username, bool success)
    {
        _quickLaunchPending.Remove(username);
        if (_quickLaunchPendingCallbacks.Remove(username, out List<Action<bool>>? callbacks))
        {
            foreach (Action<bool> callback in callbacks)
                callback(success);
        }

        UpdateQuickLaunchStatuses();
    }

    private void UpdateQuickLaunchBatchProgress()
    {
        if (_quickLaunchBatchTotal <= 0)
        {
            AccountQuickLaunchProgressPanel.IsVisible = false;
            return;
        }

        AccountQuickLaunchProgressPanel.IsVisible = true;
        int completed = Math.Min(_quickLaunchBatchCompleted, _quickLaunchBatchTotal);
        AccountQuickLaunchProgressBar.Value = completed * 100d / _quickLaunchBatchTotal;
        AccountQuickLaunchProgressText.Text = completed >= _quickLaunchBatchTotal
            ? $"Finished: {_quickLaunchBatchTotal - _quickLaunchBatchAlreadyOpen - _quickLaunchBatchFailed} launched · {_quickLaunchBatchAlreadyOpen} already running · {_quickLaunchBatchFailed} failed"
            : $"Launching: {completed}/{_quickLaunchBatchTotal} complete · {_quickLaunchBatchAlreadyOpen} already running · {_quickLaunchBatchFailed} failed";
        AccountQuickLaunchRetryButton.IsVisible = _quickLaunchBatchFailed > 0;
    }

    private void OpenQuickLaunch()
    {
        if (_isClosing)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_isClosing)
                return;

            // A global hotkey can be triggered while an embedded game window owns
            // keyboard focus. Activate the host before opening and focusing the popup.
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;

            Show();
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();

            RefreshQuickLaunchAccounts();
            AccountLaunchToggle.IsChecked = true;

            // Popup content is created after IsOpen changes, so focus it on the
            // following dispatcher pass rather than leaving focus in the game client.
            Dispatcher.UIThread.Post(() =>
            {
                if (_isClosing || !AccountQuickLaunchPopup.IsOpen)
                    return;

                Activate();
                Topmost = true;
                Topmost = false;
                AccountQuickLaunchSearch.Focus();
            }, DispatcherPriority.Input);
        }, DispatcherPriority.Input);
    }

    private void AccountQuickLaunchSearch_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if (_quickLaunchSelection.Count > 0)
                LaunchSelectedQuickAccounts();

            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CloseQuickLaunchPopup();
            e.Handled = true;
        }
    }

    private void CloseQuickLaunchPopup()
    {
        AccountQuickLaunchPopup.IsOpen = false;
        AccountLaunchToggle.IsChecked = false;
        AccountLaunchToggle.Focus();
    }

    private void FocusAccountTab(TabItem tab)
    {
        InstancesTabControl.SelectedItem = tab;
        ScrollTabIntoView(tab);
    }

    private TabItem? FindExistingAccountTab(string username)
    {
        foreach (KeyValuePair<TabItem, TabInfo> tabEntry in _tabs)
        {
            TabInfo tabInfo = tabEntry.Value;
            if (tabInfo.Process == null || tabInfo.Process.HasExited)
                continue;

            // A tab title or launch argument is not proof of an authenticated account.
            string? loggedInUsername = GetProcessLoggedInUsername(tabInfo);
            if (string.Equals(loggedInUsername, username, StringComparison.OrdinalIgnoreCase))
            {
                tabInfo.Username = loggedInUsername.Trim();
                return tabEntry.Key;
            }
        }

        return null;
    }

    private string GetQuickLaunchAccountStatus(string username)
    {
        foreach (TabInfo tabInfo in _tabs.Values)
        {
            if (tabInfo.Process == null || tabInfo.Process.HasExited)
                continue;

            string? loggedInUsername = GetProcessLoggedInUsername(tabInfo);
            if (string.Equals(loggedInUsername, username, StringComparison.OrdinalIgnoreCase))
                return "Running";
            if (tabInfo.LaunchCompletion != null
                && string.Equals(tabInfo.Username, username, StringComparison.OrdinalIgnoreCase))
                return "Launching";
        }

        if (IsExternalAccountRunning(username))
            return "Running";

        if (_quickLaunchPending.Contains(username))
            return "Launching";
        if (_quickLaunchFailed.Contains(username))
            return "Failed";
        return "Not running";
    }

    /// <summary>
    /// Finds a logged-in account running in another VibeSkua host by checking
    /// the per-process username files shared through the temporary tabs directory.
    /// </summary>
    private static bool IsExternalAccountRunning(string username)
    {
        return GetRunningAccountUsernames().Contains(username);
    }

    /// <summary>
    /// Reads the shared per-process username records for every active game client.
    /// These records allow Quick Launch to detect accounts hosted by other windows.
    /// </summary>
    private static HashSet<string> GetRunningAccountUsernames()
    {
        HashSet<string> runningAccounts = new(StringComparer.OrdinalIgnoreCase);
        string directory = Path.Combine(Path.GetTempPath(), "VibeSkuaTabs");
        if (!Directory.Exists(directory))
            return runningAccounts;

        try
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*.txt"))
            {
                string fileName = Path.GetFileNameWithoutExtension(file);
                if (!int.TryParse(fileName, out int processId) || processId == Environment.ProcessId)
                    continue;

                try
                {
                    using Process process = Process.GetProcessById(processId);
                    if (process.HasExited
                        || !string.Equals(process.ProcessName, Process.GetCurrentProcess().ProcessName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // A stale username file can outlive its process and be mistaken for a
                    // new process after Windows reuses the PID.
                    DateTime processStartUtc = process.StartTime.ToUniversalTime();
                    if (File.GetLastWriteTimeUtc(file) < processStartUtc)
                        continue;

                    string locationFile = Path.Combine(directory, $"{processId}.location.json");
                    if (File.Exists(locationFile))
                    {
                        using JsonDocument location = JsonDocument.Parse(File.ReadAllText(locationFile));
                        if (location.RootElement.TryGetProperty("LoggedIn", out JsonElement loggedIn)
                            && loggedIn.ValueKind == JsonValueKind.False)
                            continue;
                    }

                    string loggedInUsername = File.ReadAllText(file).Trim();
                    if (!string.IsNullOrWhiteSpace(loggedInUsername))
                        runningAccounts.Add(loggedInUsername);
                }
                catch (ArgumentException)
                {
                    // The process exited after its username file was enumerated.
                }
                catch (IOException)
                {
                    // The game client may be updating its username file.
                }
                catch (UnauthorizedAccessException)
                {
                    // Ignore files that cannot be read.
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    // The process may exit or deny access while its identity is checked.
                }
                catch (JsonException)
                {
                    // Ignore malformed location records.
                }
            }
        }
        catch (DirectoryNotFoundException)
        {
            // The shared directory may be cleaned up while scanning it.
        }
        catch (IOException)
        {
            // Ignore transient directory access failures.
        }
        catch (UnauthorizedAccessException)
        {
            // The shared directory is not accessible.
        }

        return runningAccounts;
    }

    private void UpdateQuickLaunchStatuses()
    {
        foreach (KeyValuePair<string, (Border Bubble, TextBlock Text)> entry in _quickLaunchStatusBubbles)
            SetQuickLaunchStatusBubble(entry.Value.Bubble, entry.Value.Text, GetQuickLaunchAccountStatus(entry.Key));
    }

    private static void SetQuickLaunchStatusBubble(Border bubble, TextBlock text, string status)
    {
        (string Background, string Foreground) colors = status switch
        {
            "Running" => ("#174B35", "#8DE2B5"),
            "Launching" => ("#493A18", "#F5D58A"),
            "Failed" => ("#542A2A", "#FFAAAA"),
            _ => ("#343943", "#C4CAD4")
        };

        text.Text = status;
        text.Foreground = new SolidColorBrush(Color.Parse(colors.Foreground));
        bubble.Background = new SolidColorBrush(Color.Parse(colors.Background));
    }

    private void RefreshQuickLaunchAccounts()
    {
        try
        {
            ISettingsService settings = Ioc.Default.GetRequiredService<ISettingsService>();
            settings.ReloadSettings();
            Dictionary<string, AccountData>? savedAccounts = settings.Get<Dictionary<string, AccountData>>("ManagedAccounts");

            _quickLaunchAccounts.Clear();
            _quickLaunchGroups.Clear();
            AccountQuickLaunchGroupCombo.Items.Clear();

            List<GroupData> savedGroups = settings.Get<List<GroupData>>("AccountGroups") ?? new List<GroupData>();
            foreach (GroupData group in savedGroups)
            {
                if (string.IsNullOrWhiteSpace(group.Name) || group.Accounts == null)
                    continue;

                _quickLaunchGroups.Add(group);
                AccountQuickLaunchGroupCombo.Items.Add(new ComboBoxItem { Content = group.Name, Tag = group.Name });
            }

            AccountQuickLaunchGroupCombo.SelectedIndex = _quickLaunchGroups.Count > 0 ? 0 : -1;
            AccountQuickLaunchGroupButton.IsEnabled = _quickLaunchGroups.Count > 0;
            AccountQuickLaunchGroupNewWindowButton.IsEnabled = _quickLaunchGroups.Count > 0;

            if (savedAccounts != null)
            {
                foreach (KeyValuePair<string, AccountData> account in savedAccounts)
                {
                    if (string.IsNullOrWhiteSpace(account.Key))
                        continue;

                    string displayName = string.IsNullOrWhiteSpace(account.Value?.DisplayName)
                        ? account.Key
                        : account.Value.DisplayName;
                    _quickLaunchAccounts.Add((account.Key, displayName));
                }
            }

            _quickLaunchSelection.RemoveWhere(username =>
                !_quickLaunchAccounts.Any(account => string.Equals(account.Username, username, StringComparison.OrdinalIgnoreCase)));

            AccountQuickLaunchCountText.Text = _quickLaunchAccounts.Count == 1
                ? "1 saved Manager account"
                : $"{_quickLaunchAccounts.Count} saved Manager accounts";
            FilterQuickLaunchAccounts();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to load Manager accounts for Quick Account Launch: {ex}");
            _quickLaunchAccounts.Clear();
            _quickLaunchSelection.Clear();
            AccountQuickLaunchCountText.Text = "Manager accounts unavailable";
            AccountQuickLaunchRows.Children.Clear();
            AccountQuickLaunchRows.IsVisible = false;
            AccountQuickLaunchEmptyText.Text = "Could not load Manager accounts.";
            AccountQuickLaunchEmptyText.IsVisible = true;
            UpdateQuickLaunchSelectionSummary();
        }
    }

    private void FilterQuickLaunchAccounts()
    {
        string search = AccountQuickLaunchSearch.Text?.Trim() ?? string.Empty;
        List<(string Username, string DisplayName)> visibleAccounts = _quickLaunchAccounts
            .Where(account => string.IsNullOrWhiteSpace(search)
                || account.Username.Contains(search, StringComparison.OrdinalIgnoreCase)
                || account.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase))
            .ToList();

        AccountQuickLaunchRows.Children.Clear();
        _quickLaunchStatusBubbles.Clear();
        foreach ((string Username, string DisplayName) account in visibleAccounts)
        {
            StackPanel accountNameContent = new()
            {
                Orientation = Orientation.Vertical,
                Spacing = 1,
                VerticalAlignment = VerticalAlignment.Center
            };

            TextBlock displayName = new()
            {
                Text = account.DisplayName,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            displayName[!TextBlock.ForegroundProperty] =
                new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaTextBrush");
            accountNameContent.Children.Add(displayName);

            if (!string.Equals(account.DisplayName, account.Username, StringComparison.OrdinalIgnoreCase))
            {
                TextBlock username = new()
                {
                    Text = account.Username,
                    FontSize = 10,
                    VerticalAlignment = VerticalAlignment.Center
                };
                username[!TextBlock.ForegroundProperty] =
                    new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaMutedTextBrush");
                accountNameContent.Children.Add(username);
            }

            StackPanel accountContent = new()
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center
            };
            accountContent.Children.Add(accountNameContent);

            TextBlock statusText = new()
            {
                FontSize = 9,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            Border statusBubble = new()
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = statusText
            };
            SetQuickLaunchStatusBubble(statusBubble, statusText, GetQuickLaunchAccountStatus(account.Username));
            _quickLaunchStatusBubbles[account.Username] = (statusBubble, statusText);
            accountContent.Children.Add(statusBubble);

            CheckBox checkBox = new()
            {
                Content = accountContent,
                IsChecked = _quickLaunchSelection.Contains(account.Username),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(6, 3)
            };
            checkBox.Click += (sender, args) =>
            {
                if (checkBox.IsChecked == true)
                    _quickLaunchSelection.Add(account.Username);
                else
                    _quickLaunchSelection.Remove(account.Username);

                UpdateQuickLaunchSelectionSummary();
            };
            checkBox.KeyDown += (sender, args) =>
            {
                if (args.Key == Key.Enter)
                {
                    LaunchSelectedQuickAccounts();
                    args.Handled = true;
                }
                else if (args.Key == Key.Escape)
                {
                    CloseQuickLaunchPopup();
                    args.Handled = true;
                }
            };

            AccountQuickLaunchRows.Children.Add(checkBox);
        }

        AccountQuickLaunchRows.IsVisible = visibleAccounts.Count > 0;
        AccountQuickLaunchEmptyText.IsVisible = visibleAccounts.Count == 0;
        AccountQuickLaunchEmptyText.Text = _quickLaunchAccounts.Count == 0
            ? "No Manager accounts saved yet."
            : "No accounts match your search.";
        UpdateQuickLaunchSelectionSummary();
        UpdateQuickLaunchStatuses();
    }

    private void UpdateQuickLaunchSelectionSummary()
    {
        int selectedCount = _quickLaunchSelection.Count;
        AccountQuickLaunchSelectionText.Text = $"{selectedCount} selected";
        AccountQuickLaunchLaunchText.Text = selectedCount == 0
            ? "Launch Selected"
            : $"Launch {selectedCount} {(selectedCount == 1 ? "Account" : "Accounts")}";
        AccountQuickLaunchLaunchButton.IsEnabled = selectedCount > 0;
        AccountQuickLaunchNewWindowButton.IsEnabled = selectedCount > 0;
    }

    private void ScrollTabsLeftButton_Click(object? sender, RoutedEventArgs e)
    {
        if (TabScrollViewer == null) return;
        var newOffset = Math.Max(0, TabScrollViewer.Offset.X - 160);
        TabScrollViewer.Offset = new Vector(newOffset, 0);
        UpdateTabScrollButtons();
    }

    private void ScrollTabsRightButton_Click(object? sender, RoutedEventArgs e)
    {
        if (TabScrollViewer == null) return;
        double maxScroll = Math.Max(0, TabScrollViewer.Extent.Width - TabScrollViewer.Viewport.Width);
        var newOffset = Math.Min(maxScroll, TabScrollViewer.Offset.X + 160);
        TabScrollViewer.Offset = new Vector(newOffset, 0);
        UpdateTabScrollButtons();
    }

    private void UpdateTabScrollButtons()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (TabScrollViewer == null || ScrollTabsLeftButton == null || ScrollTabsRightButton == null)
                return;

            double maxScroll = Math.Max(0, TabScrollViewer.Extent.Width - TabScrollViewer.Viewport.Width);
            if (maxScroll > 2)
            {
                ScrollTabsLeftButton.IsVisible = TabScrollViewer.Offset.X > 1;
                ScrollTabsRightButton.IsVisible = TabScrollViewer.Offset.X < maxScroll - 1;
            }
            else
            {
                ScrollTabsLeftButton.IsVisible = false;
                ScrollTabsRightButton.IsVisible = false;
            }
        }, DispatcherPriority.Normal);
    }

    private void ScrollTabIntoView(TabItem? tab)
    {
        if (tab == null || TabScrollViewer == null) return;

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                var tabBounds = tab.Bounds;
                var currentOffset = TabScrollViewer.Offset.X;
                var viewportWidth = TabScrollViewer.Viewport.Width;

                if (viewportWidth <= 0 || tabBounds.Width <= 0) return;

                if (tabBounds.Left < currentOffset)
                {
                    TabScrollViewer.Offset = new Vector(Math.Max(0, tabBounds.Left), 0);
                }
                else if (tabBounds.Right > currentOffset + viewportWidth)
                {
                    var target = tabBounds.Right - viewportWidth;
                    TabScrollViewer.Offset = new Vector(Math.Max(0, target), 0);
                }
            }
            catch { }
        }, DispatcherPriority.Loaded);
    }

    private void InstancesTabControl_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.Source != InstancesTabControl || _ignoreSelectionChange) return;

        if (_isGridViewEnabled && InstancesTabControl.SelectedItem != null)
        {
            // ExitGridView restores _lastSelectedTab, so point it at the tab that was just clicked.
            if (InstancesTabControl.SelectedItem is TabItem clickedTab)
                _lastSelectedTab = clickedTab;
            ExitGridView();
            return;
        }

        DoReposition();
        UpdateTabScrollButtons();
        if (InstancesTabControl.SelectedItem is TabItem selTab)
        {
            ScrollTabIntoView(selTab);
        }
    }

    private void GlobeBorder_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        global::Avalonia.Controls.Primitives.FlyoutBase.ShowAttachedFlyout(GlobeBorder);
    }

    private void GlobeBorder_PointerEntered(object? sender, PointerEventArgs e)
    {
        GlobeBorder[!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaNavHoverBrush");
    }

    private void GlobeBorder_PointerExited(object? sender, PointerEventArgs e)
    {
        GlobeBorder[!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaSurfaceAltBrush");
    }

    private void Options_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var options = sender as IScriptOption;
        if (options == null) return;

        int optionId = -1;
        bool val = false;

        switch (e.PropertyName)
        {
            case "LagKiller": optionId = 1; val = options.LagKiller; break;
            case "HeadlessMode": optionId = 2; val = options.HeadlessMode; break;
            case "HidePlayers": optionId = 3; val = options.HidePlayers; break;
            case "DisableFX": optionId = 4; val = options.DisableFX; break;
            case "InfiniteRange": optionId = 5; val = options.InfiniteRange; break;
            case "StreamerMode": optionId = 9; val = options.StreamerMode; break;
            case "AggroMonsters": optionId = 10; val = options.AggroMonsters; break;
        }

        if (optionId != -1)
            BroadcastOption(optionId, val);
    }

    private void BroadcastOption(int optionId, bool val)
    {
        foreach (var info in _tabs.Values)
            if (info.ChildHwnd != IntPtr.Zero)
                PostMessage(info.ChildHwnd, WM_SKUA_SET_OPTION, new IntPtr(optionId), new IntPtr(val ? 1 : 0));
    }

    private async void MenuItem_StartAllScripts_Click(object? sender, RoutedEventArgs e)
    {
        if (MenuStartScripts != null) MenuStartScripts.IsEnabled = false;
        if (MenuStopScripts != null) MenuStopScripts.IsEnabled = false;

        foreach (var info in _tabs.Values)
            if (info.ChildHwnd != IntPtr.Zero)
                PostMessage(info.ChildHwnd, WM_SKUA_SET_OPTION, new IntPtr(99), new IntPtr(1));

        await Task.Delay(2000);

        if (MenuStartScripts != null) MenuStartScripts.IsEnabled = true;
        if (MenuStopScripts != null) MenuStopScripts.IsEnabled = true;
    }

    private async void MenuItem_StopAllScripts_Click(object? sender, RoutedEventArgs e)
    {
        if (MenuStartScripts != null) MenuStartScripts.IsEnabled = false;
        if (MenuStopScripts != null) MenuStopScripts.IsEnabled = false;

        foreach (var info in _tabs.Values)
            if (info.ChildHwnd != IntPtr.Zero)
                PostMessage(info.ChildHwnd, WM_SKUA_SET_OPTION, new IntPtr(99), new IntPtr(0));

        await Task.Delay(4000);

        if (MenuStartScripts != null) MenuStartScripts.IsEnabled = true;
        if (MenuStopScripts != null) MenuStopScripts.IsEnabled = true;
    }

    private async void MenuItem_StartAutoAttackAll_Click(object? sender, RoutedEventArgs e)
    {
        if (MenuStartAutoAttack != null) MenuStartAutoAttack.IsEnabled = false;
        if (MenuStopAutoAttack != null) MenuStopAutoAttack.IsEnabled = false;

        foreach (var info in _tabs.Values)
            if (info.ChildHwnd != IntPtr.Zero)
                PostMessage(info.ChildHwnd, WM_SKUA_AUTO_ATTACK, new IntPtr(1), IntPtr.Zero);

        await Task.Delay(2000);

        if (MenuStartAutoAttack != null) MenuStartAutoAttack.IsEnabled = true;
        if (MenuStopAutoAttack != null) MenuStopAutoAttack.IsEnabled = true;
    }

    private async void MenuItem_StopAutoAttackAll_Click(object? sender, RoutedEventArgs e)
    {
        if (MenuStartAutoAttack != null) MenuStartAutoAttack.IsEnabled = false;
        if (MenuStopAutoAttack != null) MenuStopAutoAttack.IsEnabled = false;

        foreach (var info in _tabs.Values)
            if (info.ChildHwnd != IntPtr.Zero)
                PostMessage(info.ChildHwnd, WM_SKUA_AUTO_ATTACK, new IntPtr(0), IntPtr.Zero);

        await Task.Delay(2000);

        if (MenuStartAutoAttack != null) MenuStartAutoAttack.IsEnabled = true;
        if (MenuStopAutoAttack != null) MenuStopAutoAttack.IsEnabled = true;
    }

    private void BroadcastScriptAction(string scriptPath, int msg)
    {
        try
        {
            string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "skua_global_script.txt");
            System.IO.File.WriteAllText(tempFile, scriptPath);

            foreach (var info in _tabs.Values)
            {
                if (info.ChildHwnd != IntPtr.Zero)
                {
                    PostMessage(info.ChildHwnd, (uint)msg, IntPtr.Zero, IntPtr.Zero);
                }
            }
        }
        catch { }
    }

    private void MenuItem_LoadScriptAll_Click(object? sender, RoutedEventArgs e)
    {
        var windowService = Ioc.Default.GetRequiredService<IWindowService>();
        windowService.RegisterManagedWindow("Script Repo", Ioc.Default.GetRequiredService<ScriptRepoViewModel>());
        windowService.ShowManagedWindow("Script Repo");
    }

    private async void MenuItem_LoginAll_Click(object? sender, RoutedEventArgs e)
    {
        var menuItem = sender as MenuItem;
        string originalHeader = menuItem?.Header?.ToString() ?? "Login All Clients";
        if (menuItem != null) menuItem.IsEnabled = false;

        int count = 1;
        int total = _tabs.Values.Count(i => i.ChildHwnd != IntPtr.Zero);

        foreach (var info in _tabs.Values)
        {
            if (info.ChildHwnd != IntPtr.Zero)
            {
                if (menuItem != null) menuItem.Header = $"Logging in... ({count}/{total})";
                PostMessage(info.ChildHwnd, WM_SKUA_LOGIN, IntPtr.Zero, IntPtr.Zero);
                await Task.Delay(2000);
                count++;
            }
        }

        if (menuItem != null)
        {
            menuItem.Header = originalHeader;
            menuItem.IsEnabled = true;
        }
    }

    private void MenuItem_LogoutAll_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var info in _tabs.Values)
            if (info.ChildHwnd != IntPtr.Zero)
                PostMessage(info.ChildHwnd, WM_SKUA_LOGOUT, IntPtr.Zero, IntPtr.Zero);
    }

    private string _lastJumpMap = "";
    private string _lastJumpCell = "";
    private string _lastJumpPlayer = "";
    private static string ArmyJumpSettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Skua", "army-control-jump.json");

    private sealed class ArmyJumpSettings
    {
        public string Map { get; set; } = "";
        public string Room { get; set; } = "";
        public string Cell { get; set; } = "Enter";
        public string Player { get; set; } = "";
        public List<ArmyJumpDestination> History { get; set; } = new();
        public List<ArmyJumpDestination> Presets { get; set; } = new();
    }

    private sealed class ArmyJumpDestination
    {
        public string Name { get; set; } = "";
        public string Map { get; set; } = "";
        public string Room { get; set; } = "";
        public string Cell { get; set; } = "Enter";
        public string Pad { get; set; } = "Spawn";

        public string DisplayName => $"{Map}{(string.IsNullOrWhiteSpace(Room) ? "" : $"-{Room}")} - {Cell}, {Pad}";
    }

    private sealed class ArmyClientLocation
    {
        public ArmyClientLocation() { }

        public string Map { get; set; } = "";
        public string Room { get; set; } = "";
        public string Cell { get; set; } = "Enter";
        public string Pad { get; set; } = "Spawn";
        public string Username { get; set; } = "";
        public DateTime UpdatedUtc { get; set; }
    }

    private readonly Dictionary<int, ArmyClientLocation> _latestClientLocations = new();
    private readonly Dictionary<int, string> _lastRecordedLocationByPid = new();

    private List<ArmyJumpDestination> _jumpMapHistory = new();
    private List<ArmyJumpDestination> _jumpMapPresets = new();
    private string _lastJumpRoom = "";

    private void LoadArmyJumpSettings()
    {
        try
        {
            string path = ArmyJumpSettingsPath;
            if (!File.Exists(path)) return;
            ArmyJumpSettings? settings = JsonSerializer.Deserialize<ArmyJumpSettings>(File.ReadAllText(path));
            if (settings == null) return;
            _lastJumpMap = settings.Map ?? "";
            _lastJumpCell = settings.Cell ?? "Enter";
            _lastJumpRoom = settings.Room ?? "";
            _lastJumpPlayer = settings.Player ?? "";
            _jumpMapHistory = settings.History ?? new List<ArmyJumpDestination>();
            _jumpMapPresets = settings.Presets ?? new List<ArmyJumpDestination>();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to load Army Control jump settings: {ex.Message}");
        }
    }

    private void SaveArmyJumpSettings()
    {
        try
        {
            string path = ArmyJumpSettingsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(new ArmyJumpSettings
            {
                Map = _lastJumpMap,
                Cell = _lastJumpCell,
                Room = _lastJumpRoom,
                Player = _lastJumpPlayer,
                History = _jumpMapHistory,
                Presets = _jumpMapPresets
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to save Army Control jump settings: {ex.Message}");
        }
    }

    private async void MenuItem_MapTravel_Click(object? sender, RoutedEventArgs e)
    {
        Window dialog = new Window
        {
            Title = "Map Travel",
            Width = 640,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Background = this.Background
        };

        StackPanel panel = new StackPanel { Spacing = 14, Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock
        {
            Text = "Choose a recent destination or a saved preset to jump all clients.",
            TextWrapping = TextWrapping.Wrap
        });

        TextBlock historyLabel = new TextBlock { Text = "Recent destinations" };
        ComboBox historyPicker = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 360
        };
        StackPanel historyButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8
        };
        Button jumpHistoryButton = new Button { Content = "Select / Jump", MinWidth = 110 };
        Button clearHistoryButton = new Button { Content = "Clear History", MinWidth = 100 };

        void RefreshHistory()
        {
            List<ArmyJumpDestination> history = _jumpMapHistory.ToList();
            historyPicker.ItemsSource = history.Select(item => item.DisplayName).ToList();
            historyPicker.SelectedIndex = history.Count > 0 ? 0 : -1;
            jumpHistoryButton.IsEnabled = history.Count > 0;
            clearHistoryButton.IsEnabled = history.Count > 0;
        }

        jumpHistoryButton.Click += (_, _) =>
        {
            List<ArmyJumpDestination> history = _jumpMapHistory.ToList();
            int index = historyPicker.SelectedIndex;
            if (index >= 0 && index < history.Count)
                JumpArmyToDestination(history[index]);
        };
        clearHistoryButton.Click += (_, _) =>
        {
            _jumpMapHistory.Clear();
            SaveArmyJumpSettings();
            RefreshHistory();
        };
        historyButtons.Children.Add(jumpHistoryButton);
        historyButtons.Children.Add(clearHistoryButton);
        panel.Children.Add(historyLabel);
        panel.Children.Add(historyPicker);
        panel.Children.Add(historyButtons);

        panel.Children.Add(new Separator());

        TextBlock presetLabel = new TextBlock { Text = "Saved presets" };
        ComboBox presetPicker = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 360
        };
        StackPanel presetButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8
        };
        Button jumpPresetButton = new Button { Content = "Select / Jump", MinWidth = 110 };
        Button createPresetButton = new Button { Content = "Create", MinWidth = 80 };
        Button editPresetButton = new Button { Content = "Edit", MinWidth = 70 };
        Button deletePresetButton = new Button { Content = "Delete", MinWidth = 80 };

        void RefreshPresets(int selectedIndex = 0)
        {
            presetPicker.ItemsSource = _jumpMapPresets.Select(item => $"{item.Name} — {item.DisplayName}").ToList();
            presetPicker.SelectedIndex = _jumpMapPresets.Count == 0 ? -1 : Math.Clamp(selectedIndex, 0, _jumpMapPresets.Count - 1);
            bool hasPresets = _jumpMapPresets.Count > 0;
            jumpPresetButton.IsEnabled = hasPresets;
            editPresetButton.IsEnabled = hasPresets;
            deletePresetButton.IsEnabled = hasPresets;
        }

        jumpPresetButton.Click += (_, _) =>
        {
            int index = presetPicker.SelectedIndex;
            if (index >= 0 && index < _jumpMapPresets.Count)
                JumpArmyToDestination(_jumpMapPresets[index]);
        };
        createPresetButton.Click += async (_, _) =>
        {
            dialog.Hide();
            await OpenJumpMapPresetEditor(null);
            RefreshPresets(_jumpMapPresets.Count - 1);
            dialog.Show();
        };
        editPresetButton.Click += async (_, _) =>
        {
            int index = presetPicker.SelectedIndex;
            if (index < 0 || index >= _jumpMapPresets.Count)
                return;

            ArmyJumpDestination selectedPreset = _jumpMapPresets[index];
            dialog.Hide();
            await OpenJumpMapPresetEditor(selectedPreset);
            RefreshPresets(index);
            dialog.Show();
        };
        deletePresetButton.Click += (_, _) =>
        {
            int index = presetPicker.SelectedIndex;
            if (index < 0 || index >= _jumpMapPresets.Count)
                return;

            _jumpMapPresets.RemoveAt(index);
            SaveArmyJumpSettings();
            RefreshPresets(index);
        };

        presetButtons.Children.Add(jumpPresetButton);
        presetButtons.Children.Add(createPresetButton);
        presetButtons.Children.Add(editPresetButton);
        presetButtons.Children.Add(deletePresetButton);
        panel.Children.Add(presetLabel);
        panel.Children.Add(presetPicker);
        panel.Children.Add(presetButtons);

        StackPanel bottomButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8
        };
        Button manualJumpButton = new Button { Content = "Jump to Map / Cell...", MinWidth = 140 };
        Button closeButton = new Button { Content = "Close", MinWidth = 84, IsCancel = true };
        manualJumpButton.Click += (_, _) =>
        {
            dialog.Hide();
            MenuItem_JumpMap_Click(null, new RoutedEventArgs());
            dialog.Show();
        };
        closeButton.Click += (_, _) => dialog.Close();
        bottomButtons.Children.Add(manualJumpButton);
        bottomButtons.Children.Add(closeButton);
        panel.Children.Add(bottomButtons);

        RefreshHistory();
        RefreshPresets();
        dialog.Content = panel;
        await dialog.ShowDialog(this);
    }

    private void MenuItem_JumpMap_Click(object? sender, RoutedEventArgs e)
    {
        InputDialogViewModel vm = new("Jump Army to Map / Cell", "Enter destination as Map,Room,Cell (room is optional):", "e.g., yulgar,12345,Enter", false);
        vm.DialogTextInput = $"{_lastJumpMap},{_lastJumpRoom},{_lastJumpCell}";

        if (Ioc.Default.GetRequiredService<IDialogService>().ShowDialog(vm) != true)
            return;

        string[] parts = (vm.DialogTextInput ?? "").Split(',');
        string targetMap = parts.Length > 0 ? parts[0].Trim() : "";
        string targetRoom = parts.Length > 2 ? parts[1].Trim() : "";
        string targetCell = parts.Length > 2 ? parts[2].Trim() : (parts.Length > 1 ? parts[1].Trim() : "Enter");

        if (!string.IsNullOrWhiteSpace(targetMap))
            JumpArmyToDestination(new ArmyJumpDestination { Map = targetMap, Room = targetRoom, Cell = string.IsNullOrWhiteSpace(targetCell) ? "Enter" : targetCell });
    }

    private void JumpArmyToDestination(ArmyJumpDestination destination)
    {
        _lastJumpMap = destination.Map.Trim();
        _lastJumpRoom = destination.Room.Trim();
        _lastJumpCell = string.IsNullOrWhiteSpace(destination.Cell) ? "Enter" : destination.Cell.Trim();

        SaveArmyJumpSettings();
        string mapToJoin = string.IsNullOrWhiteSpace(_lastJumpRoom) ? _lastJumpMap : $"{_lastJumpMap}-{_lastJumpRoom}";
        string tempFile = Path.Combine(Path.GetTempPath(), "skua_global_jump.txt");
        File.WriteAllLines(tempFile, new[] { mapToJoin, _lastJumpCell, string.IsNullOrWhiteSpace(destination.Pad) ? "Spawn" : destination.Pad.Trim() });

        foreach (var info in _tabs.Values)
            if (info.ChildHwnd != IntPtr.Zero)
                PostMessage(info.ChildHwnd, WM_SKUA_JUMP_MAP, IntPtr.Zero, IntPtr.Zero);
    }

    private async void MenuItem_JumpMapHistory_Click(object? sender, RoutedEventArgs e)
    {
        if (_jumpMapHistory.Count == 0)
        {
            Ioc.Default.GetRequiredService<IDialogService>().ShowMessageBox("No recently visited maps yet. Maps will appear here as your open clients travel.", "Jump Map History");
            return;
        }

        Window dialog = new Window
        {
            Title = "Jump to Recent Destination",
            Width = 440,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Background = this.Background
        };

        StackPanel panel = new StackPanel { Spacing = 12, Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "Select a recent map, room and cell:", TextWrapping = TextWrapping.Wrap });

        List<ArmyJumpDestination> history = _jumpMapHistory.ToList();
        ComboBox historyPicker = new ComboBox
        {
            ItemsSource = history.Select(item => item.DisplayName).ToList(),
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        panel.Children.Add(historyPicker);

        StackPanel buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        Button clearButton = new Button { Content = "Clear History", MinWidth = 100 };
        Button cancelButton = new Button { Content = "Cancel", MinWidth = 84 };
        Button jumpButton = new Button { Content = "Jump", MinWidth = 84, IsDefault = true };
        clearButton.Click += (_, _) =>
        {
            _jumpMapHistory.Clear();
            SaveArmyJumpSettings();
            dialog.Close(false);
        };
        cancelButton.Click += (_, _) => dialog.Close(false);
        jumpButton.Click += (_, _) => dialog.Close(true);
        buttons.Children.Add(clearButton);
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(jumpButton);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        bool? confirmed = await dialog.ShowDialog<bool?>(this);
        if (confirmed != true || historyPicker.SelectedIndex < 0 || historyPicker.SelectedIndex >= history.Count)
            return;

        JumpArmyToDestination(history[historyPicker.SelectedIndex]);
    }

    private async void MenuItem_SaveJumpMapPreset_Click(object? sender, RoutedEventArgs e)
    {
        await OpenJumpMapPresetEditor(null);
    }

    private async Task OpenJumpMapPresetEditor(ArmyJumpDestination? existingPreset)
    {
        Window dialog = new Window
        {
            Title = existingPreset == null ? "Create Map Preset" : "Edit Map Preset",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Background = this.Background
        };

        StackPanel panel = new StackPanel { Spacing = 10, Margin = new Thickness(18) };
        TextBox nameInput = new TextBox { Watermark = "Preset name", Text = existingPreset?.Name ?? "" };
        TextBox mapInput = new TextBox { Watermark = "Map name", Text = existingPreset?.Map ?? "" };
        TextBox roomInput = new TextBox { Watermark = "Room number (optional)", Text = existingPreset?.Room ?? "" };
        TextBox cellInput = new TextBox { Watermark = "Cell", Text = existingPreset?.Cell ?? "Enter" };
        TextBox padInput = new TextBox { Watermark = "Pad", Text = existingPreset?.Pad ?? "Spawn" };

        // New presets start with the selected client's current location when available.
        if (existingPreset == null
            && InstancesTabControl.SelectedItem is TabItem currentTab
            && _tabs.TryGetValue(currentTab, out TabInfo? currentInfo)
            && currentInfo.Process != null
            && _latestClientLocations.TryGetValue(currentInfo.Process.Id, out ArmyClientLocation? currentLocation)
            && currentLocation != null
            && currentLocation.UpdatedUtc >= DateTime.UtcNow.AddSeconds(-5)
            && !string.IsNullOrWhiteSpace(currentLocation.Map))
        {
            mapInput.Text = currentLocation.Map;
            roomInput.Text = currentLocation.Room;
            cellInput.Text = currentLocation.Cell;
            padInput.Text = currentLocation.Pad;
            nameInput.Text = currentLocation.Map + (string.IsNullOrWhiteSpace(currentLocation.Room) ? "" : "-" + currentLocation.Room);
        }

        panel.Children.Add(new TextBlock { Text = "Preset name" });
        panel.Children.Add(nameInput);
        panel.Children.Add(new TextBlock { Text = "Map" });
        panel.Children.Add(mapInput);
        panel.Children.Add(new TextBlock { Text = "Room number (optional)" });
        panel.Children.Add(roomInput);
        panel.Children.Add(new TextBlock { Text = "Cell" });
        panel.Children.Add(cellInput);
        panel.Children.Add(new TextBlock { Text = "Pad" });
        panel.Children.Add(padInput);

        Button saveCurrentButton = new Button { Content = "Use Current Client Location", HorizontalAlignment = HorizontalAlignment.Left };
        saveCurrentButton.Click += (_, _) =>
        {
            if (InstancesTabControl.SelectedItem is not TabItem selectedTab
                || !_tabs.TryGetValue(selectedTab, out TabInfo? selectedInfo)
                || selectedInfo.Process == null
                || !_latestClientLocations.TryGetValue(selectedInfo.Process.Id, out ArmyClientLocation? location)
                || location == null
                || location.UpdatedUtc < DateTime.UtcNow.AddSeconds(-5)
                || string.IsNullOrWhiteSpace(location.Map))
            {
                Ioc.Default.GetRequiredService<IDialogService>().ShowMessageBox("The selected client has not reported a current location yet. Log in and wait a moment, then try again.", "Current Location");
                return;
            }

            mapInput.Text = location.Map;
            roomInput.Text = location.Room;
            cellInput.Text = location.Cell;
            padInput.Text = location.Pad;
            if (string.IsNullOrWhiteSpace(nameInput.Text))
                nameInput.Text = location.Map + (string.IsNullOrWhiteSpace(location.Room) ? "" : "-" + location.Room);
        };
        panel.Children.Add(saveCurrentButton);

        StackPanel buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        Button cancelButton = new Button { Content = "Cancel", MinWidth = 84 };
        Button saveButton = new Button { Content = "Save Preset", MinWidth = 100, IsDefault = true };
        cancelButton.Click += (_, _) => dialog.Close(false);
        saveButton.Click += (_, _) =>
        {
            string name = nameInput.Text?.Trim() ?? "";
            string map = mapInput.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(map))
            {
                Ioc.Default.GetRequiredService<IDialogService>().ShowMessageBox("Enter both a preset name and map name.", "Create Map Preset");
                return;
            }

            ArmyJumpDestination preset = existingPreset ?? new ArmyJumpDestination();
            preset.Name = name;
            preset.Map = map;
            preset.Room = roomInput.Text?.Trim() ?? "";
            preset.Cell = string.IsNullOrWhiteSpace(cellInput.Text) ? "Enter" : cellInput.Text.Trim();
            preset.Pad = string.IsNullOrWhiteSpace(padInput.Text) ? "Spawn" : padInput.Text.Trim();

            _jumpMapPresets.RemoveAll(item => !ReferenceEquals(item, preset) && item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existingPreset == null)
                _jumpMapPresets.Add(preset);
            SaveArmyJumpSettings();
            dialog.Close(true);
        };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(saveButton);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        await dialog.ShowDialog<bool?>(this);
    }

    private async void MenuItem_JumpMapPreset_Click(object? sender, RoutedEventArgs e)
    {
        if (_jumpMapPresets.Count == 0)
        {
            Ioc.Default.GetRequiredService<IDialogService>().ShowMessageBox("No map presets saved yet. Use Save Current Map as Preset to add one.", "Map Presets");
            return;
        }

        Window dialog = new Window
        {
            Title = "Jump to Map Preset",
            Width = 440,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Background = this.Background
        };

        StackPanel panel = new StackPanel { Spacing = 12, Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "Select a saved map, room and cell preset:", TextWrapping = TextWrapping.Wrap });

        List<ArmyJumpDestination> presets = _jumpMapPresets.ToList();
        ComboBox presetPicker = new ComboBox
        {
            ItemsSource = presets.Select(item => $"{item.Name} — {item.DisplayName}").ToList(),
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        panel.Children.Add(presetPicker);

        StackPanel buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        Button cancelButton = new Button { Content = "Cancel", MinWidth = 84 };
        Button jumpButton = new Button { Content = "Jump", MinWidth = 84, IsDefault = true };
        cancelButton.Click += (_, _) => dialog.Close(false);
        jumpButton.Click += (_, _) => dialog.Close(true);
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(jumpButton);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        bool? confirmed = await dialog.ShowDialog<bool?>(this);
        if (confirmed != true || presetPicker.SelectedIndex < 0 || presetPicker.SelectedIndex >= presets.Count)
            return;

        JumpArmyToDestination(presets[presetPicker.SelectedIndex]);
    }

    private async void MenuItem_ManageJumpMapPresets_Click(object? sender, RoutedEventArgs e)
    {
        Window dialog = new Window
        {
            Title = "Manage Map Presets",
            Width = 600,
            MinHeight = 280,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Background = this.Background
        };

        StackPanel panel = new StackPanel { Spacing = 12, Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "Create, inspect, edit, or delete saved map presets.", TextWrapping = TextWrapping.Wrap });

        ListBox presetList = new ListBox
        {
            ItemsSource = _jumpMapPresets.Select(item => $"{item.Name} — {item.DisplayName}").ToList(),
            SelectedIndex = _jumpMapPresets.Count > 0 ? 0 : -1,
            MinHeight = 100,
            MaxHeight = 320
        };
        panel.Children.Add(presetList);

        TextBlock destinationText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        void UpdateDestination()
        {
            int index = presetList.SelectedIndex;
            destinationText.Text = index >= 0 && index < _jumpMapPresets.Count
                ? $"Destination: {_jumpMapPresets[index].DisplayName}"
                : "No preset selected.";
        }

        presetList.SelectionChanged += (_, _) => UpdateDestination();
        panel.Children.Add(destinationText);
        UpdateDestination();

        StackPanel buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        Button createButton = new Button { Content = "Create Preset...", MinWidth = 110 };
        Button editButton = new Button { Content = "Edit Selected...", MinWidth = 110, IsEnabled = _jumpMapPresets.Count > 0 };
        Button deleteButton = new Button { Content = "Delete Selected", MinWidth = 120, IsEnabled = _jumpMapPresets.Count > 0 };
        Button closeButton = new Button { Content = "Close", MinWidth = 84, IsCancel = true };

        void RefreshPresets(int selectedIndex)
        {
            presetList.ItemsSource = _jumpMapPresets.Select(item => $"{item.Name} — {item.DisplayName}").ToList();
            presetList.SelectedIndex = _jumpMapPresets.Count == 0 ? -1 : Math.Clamp(selectedIndex, 0, _jumpMapPresets.Count - 1);
            editButton.IsEnabled = _jumpMapPresets.Count > 0;
            deleteButton.IsEnabled = _jumpMapPresets.Count > 0;
            UpdateDestination();
        }

        createButton.Click += async (_, _) =>
        {
            dialog.Hide();
            await OpenJumpMapPresetEditor(null);
            dialog.Show();
            RefreshPresets(_jumpMapPresets.Count - 1);
        };
        editButton.Click += async (_, _) =>
        {
            int index = presetList.SelectedIndex;
            if (index < 0 || index >= _jumpMapPresets.Count)
                return;

            ArmyJumpDestination selectedPreset = _jumpMapPresets[index];
            dialog.Hide();
            await OpenJumpMapPresetEditor(selectedPreset);
            dialog.Show();
            RefreshPresets(index);
        };
        deleteButton.Click += (_, _) =>
        {
            int index = presetList.SelectedIndex;
            if (index < 0 || index >= _jumpMapPresets.Count)
                return;

            _jumpMapPresets.RemoveAt(index);
            SaveArmyJumpSettings();
            RefreshPresets(index);
        };
        closeButton.Click += (_, _) => dialog.Close();
        buttons.Children.Add(createButton);
        buttons.Children.Add(editButton);
        buttons.Children.Add(deleteButton);
        buttons.Children.Add(closeButton);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        await dialog.ShowDialog(this);
    }

    private async void MenuItem_JumpPlayer_Click(object? sender, RoutedEventArgs e)
    {
        SyncTabTitles();
        List<string> players = _tabs
            .Select(entry => GetTabLoggedInUsername(entry.Key, entry.Value, GetTabTitle(entry.Key)))
            .Where(username => !string.IsNullOrWhiteSpace(username))
            .Select(username => username!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(username => username, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (players.Count == 0)
        {
            Ioc.Default.GetService<IDialogService>()?.ShowMessageBox("No logged-in player names were found in the open client tabs. Log in to at least one tab and try again.", "Jump All to Player");
            return;
        }

        Window dialog = new Window
        {
            Title = "Jump Army to Player",
            Width = 360,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Background = this.Background
        };
        StackPanel panel = new StackPanel { Spacing = 12, Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "Select a player from the open client tabs:", TextWrapping = TextWrapping.Wrap });
        string initialPlayer = players.FirstOrDefault(player => player.Equals(_lastJumpPlayer, StringComparison.OrdinalIgnoreCase)) ?? players[0];
        ComboBox playerPicker = new ComboBox
        {
            ItemsSource = players,
            SelectedItem = initialPlayer,
            Text = initialPlayer,
            IsEditable = true,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        panel.Children.Add(playerPicker);
        StackPanel buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        Button cancelButton = new Button { Content = "Cancel", MinWidth = 84 };
        Button jumpButton = new Button { Content = "Jump", MinWidth = 84, IsDefault = true };
        cancelButton.Click += (_, _) => dialog.Close(false);
        jumpButton.Click += (_, _) => dialog.Close(true);
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(jumpButton);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        bool? confirmed = await dialog.ShowDialog<bool?>(this);
        string targetPlayer = playerPicker.Text?.Trim() ?? "";
        if (confirmed != true || string.IsNullOrWhiteSpace(targetPlayer))
            return;

        _lastJumpPlayer = targetPlayer;
        SaveArmyJumpSettings();
        string tempFile = Path.Combine(Path.GetTempPath(), "skua_global_jump_player.txt");
        File.WriteAllText(tempFile, targetPlayer);

        foreach (var info in _tabs.Values)
            if (info.ChildHwnd != IntPtr.Zero)
                PostMessage(info.ChildHwnd, WM_SKUA_JUMP_PLAYER, IntPtr.Zero, IntPtr.Zero);
    }

    private string GetTabTitle(TabItem tab)
    {
        if (tab.Header is StackPanel headerPanel)
            return headerPanel.Children.OfType<TextBlock>().FirstOrDefault(block => block.Text != "✕")?.Text ?? "";
        return tab.Header?.ToString() ?? "";
    }

    // Each client joins its own house (no input needed).
    private void MenuItem_JumpHouse_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var info in _tabs.Values)
            if (info.ChildHwnd != IntPtr.Zero)
                PostMessage(info.ChildHwnd, WM_SKUA_JUMP_HOUSE, IntPtr.Zero, IntPtr.Zero);
    }

    private const int WM_SKUA_JUMP_HOUSE = 0x0400 + 464;
    private const int WM_SKUA_CHANGE_SERVER = 0x0400 + 465;
    private const int WM_SKUA_ACCEPT_QUEST = 0x0400 + 458;
    private string _lastAcceptQuestId = "";

    private async void MenuItem_ChangeServerAll_Click(object? sender, RoutedEventArgs e)
    {
        List<string> serverNames;
        try
        {
            IScriptServers? scriptServers = Ioc.Default.GetService<IScriptServers>();
            if (scriptServers is null)
            {
                Ioc.Default.GetService<IDialogService>()?.ShowMessageBox("The server service is unavailable. Please restart VibeSkua and try again.", "Change Server for All");
                return;
            }

            List<Skua.Core.Models.Servers.Server> servers = await scriptServers.GetServers(true);
            serverNames = servers
                .Where(server => server.Online && !string.IsNullOrWhiteSpace(server.Name) && !string.IsNullOrWhiteSpace(server.IP))
                .Select(server => server.Name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to load Army Control servers: {ex.GetType().Name}: {ex.Message}");
            Ioc.Default.GetService<IDialogService>()?.ShowMessageBox("Could not load the current server list. Check your connection and try again.", "Change Server for All");
            return;
        }

        if (serverNames.Count == 0)
        {
            Ioc.Default.GetService<IDialogService>()?.ShowMessageBox("The server API did not return any online servers.", "Change Server for All");
            return;
        }

        Window dialog = new Window
        {
            Title = "Change Server for All",
            Width = 360,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Background = this.Background
        };
        StackPanel panel = new StackPanel { Spacing = 12, Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "Select the server for all open clients:", TextWrapping = TextWrapping.Wrap });

        string initialServer = serverNames.FirstOrDefault(name => name.Equals("Artix", StringComparison.OrdinalIgnoreCase)) ?? serverNames[0];
        ComboBox serverPicker = new ComboBox
        {
            ItemsSource = serverNames,
            SelectedItem = initialServer,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        panel.Children.Add(serverPicker);

        StackPanel buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        Button cancelButton = new Button { Content = "Cancel", MinWidth = 84 };
        Button changeButton = new Button { Content = "Change Server", MinWidth = 110, IsDefault = true };
        cancelButton.Click += (_, _) => dialog.Close(false);
        changeButton.Click += (_, _) => dialog.Close(true);
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(changeButton);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        bool? confirmed = await dialog.ShowDialog<bool?>(this);
        string targetServer = serverPicker.SelectedItem?.ToString()?.Trim() ?? string.Empty;
        if (confirmed != true || string.IsNullOrWhiteSpace(targetServer))
            return;

        try
        {
            string tempFile = Path.Combine(Path.GetTempPath(), "skua_global_change_server.txt");
            File.WriteAllText(tempFile, targetServer);
            int sentCount = 0;
            foreach (var info in _tabs.Values)
            {
                if (info.ChildHwnd != IntPtr.Zero && PostMessage(info.ChildHwnd, WM_SKUA_CHANGE_SERVER, IntPtr.Zero, IntPtr.Zero))
                    sentCount++;
            }

            if (sentCount == 0)
                Ioc.Default.GetService<IDialogService>()?.ShowMessageBox("No active client windows were available to receive the server change.", "Change Server for All");
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to broadcast Army Control server change: {ex.GetType().Name}: {ex.Message}");
            Ioc.Default.GetService<IDialogService>()?.ShowMessageBox("Could not send the server change to the clients.", "Change Server for All");
        }
    }

    private void MenuItem_AcceptQuest_Click(object? sender, RoutedEventArgs e)
    {
        var vm = new InputDialogViewModel("Accept Quest (Army)", "Enter quest ID to accept/register on all accounts:", "e.g., 1907", false);
        vm.DialogTextInput = _lastAcceptQuestId;

        if (Ioc.Default.GetRequiredService<IDialogService>().ShowDialog(vm) == true)
        {
            string questId = vm.DialogTextInput?.Trim() ?? "";
            if (!string.IsNullOrWhiteSpace(questId))
            {
                _lastAcceptQuestId = questId;
                string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "skua_global_accept_quest.txt");
                System.IO.File.WriteAllLines(tempFile, new[] { questId, "-1" });

                foreach (var info in _tabs.Values)
                    if (info.ChildHwnd != IntPtr.Zero)
                        PostMessage(info.ChildHwnd, WM_SKUA_ACCEPT_QUEST, IntPtr.Zero, IntPtr.Zero);
            }
        }
    }

    private const int WM_SKUA_SAVE_LOGS = 0x0400 + 467;

    // Asks every client of this window (not other host windows) to write its Script log to one new folder. Each tab
    // is numbered by its position in this window's tab strip, which names its file ("<Script>-P<n>.txt").
    private async void MenuItem_SaveAllLogs_Click(object? sender, RoutedEventArgs e)
    {
        var dialogService = Ioc.Default.GetRequiredService<IDialogService>();

        // Clients and their tab positions; read again after the folder picker, since tabs can move while it is open.
        List<(IntPtr Hwnd, int Position, Process Process)> CollectTargets()
        {
            List<(IntPtr Hwnd, int Position, Process Process)> found = new();
            int position = 0;
            foreach (TabItem tab in InstancesTabControl.Items.OfType<TabItem>())
            {
                if (!_tabs.TryGetValue(tab, out TabInfo? info))
                    continue;
                position++;
                if (info.ChildHwnd != IntPtr.Zero && info.Process is { } process && IsRunning(process))
                    found.Add((info.ChildHwnd, position, process));
            }
            return found;
        }

        int? token = null;
        if (MenuSaveAllLogs != null) MenuSaveAllLogs.IsEnabled = false;
        try
        {
            if (CollectTargets().Count == 0)
            {
                dialogService.ShowMessageBox("There are no open clients in this window.", "Save All Logs");
                return;
            }

            var folders = await StorageProvider.OpenFolderPickerAsync(new global::Avalonia.Platform.Storage.FolderPickerOpenOptions
            {
                Title = "Choose where to save the logs",
                AllowMultiple = false
            });
            var pickedFolder = folders.FirstOrDefault();
            if (pickedFolder is null)
                return;
            string? baseFolder = global::Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(pickedFolder);
            if (string.IsNullOrWhiteSpace(baseFolder))
                return;

            var clients = CollectTargets();
            if (clients.Count == 0)
            {
                dialogService.ShowMessageBox("There are no open clients in this window.", "Save All Logs");
                return;
            }

            string exportFolder = ScriptLogExport.CreateExportFolder(baseFolder);
            token = ScriptLogExport.CreateRequest(exportFolder);

            List<ScriptLogExport.Target> targets = new();
            foreach (var (hwnd, position, process) in clients)
            {
                // A client whose window is gone can't answer, so it isn't waited for.
                bool asked = PostMessage(hwnd, WM_SKUA_SAVE_LOGS, new IntPtr(position), new IntPtr(token.Value));
                targets.Add(new ScriptLogExport.Target(position, () => asked && IsRunning(process)));
            }

            ScriptLogExport.Result export = await ScriptLogExport.WaitAsync(exportFolder, targets, TimeSpan.FromSeconds(10));
            // Before the message box, which stays open until the user answers: no client may start a log after this.
            ScriptLogExport.DeleteRequest(token.Value);
            token = null;

            string message = export.IsComplete
                ? $"Saved the Script logs of {export.Saved} client(s) to:\r\n{exportFolder}"
                : $"Saved {export.Saved} of {export.Total} Script logs to:\r\n{exportFolder}\r\n\r\nThe other clients were closed, failed to save or did not answer in time.";
            DialogResult result = dialogService.ShowMessageBox(message, "Save All Logs", "Open Folder", "OK");
            if (result.Text == "Open Folder")
                Process.Start(new ProcessStartInfo { FileName = exportFolder, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            dialogService.ShowMessageBox($"Could not save the logs:\r\n{ex.Message}", "Save All Logs");
        }
        finally
        {
            if (token is not null)
                ScriptLogExport.DeleteRequest(token.Value);
            if (MenuSaveAllLogs != null) MenuSaveAllLogs.IsEnabled = true;
        }
    }

    // A tab closed meanwhile disposes its Process, whose HasExited then throws.
    private static bool IsRunning(Process process)
    {
        try
        {
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private void UpdateGridViewBorderColor()
    {
        if (_isGridViewEnabled)
        {
            GridViewBorder[!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaSelectionBrush");
            GridViewBorder[!Border.BorderBrushProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaAccentBrush");
            if (GridViewText != null) GridViewText[!TextBlock.ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaAccentBrush");
            if (GridViewIcon != null) GridViewIcon[!MaterialIcon.ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaAccentBrush");
        }
        else
        {
            GridViewBorder[!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaSurfaceAltBrush");
            GridViewBorder[!Border.BorderBrushProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaBorderBrush");
            if (GridViewText != null) GridViewText[!TextBlock.ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaTextBrush");
            if (GridViewIcon != null) GridViewIcon[!MaterialIcon.ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaTextBrush");
        }
    }

    /// <summary>
    /// Hides all embedded game windows to prevent their pixels remaining visible when the client is hidden.
    /// </summary>
    public void HideEmbeddedClients()
    {
        foreach (TabInfo info in _tabs.Values)
        {
            if (info.ChildHwnd != IntPtr.Zero)
                ShowWindow(info.ChildHwnd, SW_HIDE);
        }

        HotKeys.ActiveChildHwnd = IntPtr.Zero;
    }

    /// <summary>
    /// Restores embedded game windows after the client is shown again.
    /// </summary>
    public void ShowEmbeddedClients()
    {
        _lastX = int.MinValue;
        _lastY = int.MinValue;
        _lastW = int.MinValue;
        _lastH = int.MinValue;
        _lastActiveHwnd = IntPtr.Zero;
        ScheduleReposition();
    }

    // Places the tabs now, even mid-drag. A drag only moves them (FastReposition) at the size and offset cached when
    // it started, which are wrong once the host or a child has crossed onto a monitor with another scale.
    private void RepositionWithFreshCache()
    {
        if (_isClosing) return;

        bool dragging = _isDraggingWindow;
        _isDraggingWindow = false;
        _lastX = int.MinValue;
        _lastY = int.MinValue;
        _lastW = int.MinValue;
        _lastH = int.MinValue;
        _lastActiveHwnd = IntPtr.Zero;
        DoReposition();
        _isDraggingWindow = dragging;
    }

    private void OnWindowPositionChanged(PixelPoint newPos)
    {
        if (!IsLoaded || _isClosing || WindowState == WindowState.Minimized || !IsVisible)
            return;

        if (_isRepositioning)
            return;

        if (_childWidth <= 1 || _childHeight <= 1)
        {
            DoReposition();
            return;
        }

        if (newPos.X == _lastFastX && newPos.Y == _lastFastY)
            return;

        _lastFastX = newPos.X;
        _lastFastY = newPos.Y;

        FastReposition(newPos);
    }

    private void FastReposition(PixelPoint newPos)
    {
        if (_childWidth <= 1 || _childHeight <= 1)
            return;

        if (_isGridViewEnabled)
        {
            for (int i = 0; i < _gridTiles.Count; i++)
            {
                var tile = _gridTiles[i];
                if (tile.Hwnd != IntPtr.Zero)
                {
                    SetWindowPos(tile.Hwnd, IntPtr.Zero,
                        newPos.X + tile.OffsetX,
                        newPos.Y + tile.OffsetY,
                        tile.Width,
                        tile.Height,
                        SWP_NOACTIVATE | SWP_NOZORDER);
                    ShowWindow(tile.Hwnd, SW_SHOW);
                }
            }
            return;
        }

        IntPtr activeChildHwnd = _lastActiveHwnd;
        if (activeChildHwnd == IntPtr.Zero)
        {
            if (InstancesTabControl.SelectedItem is TabItem tab && _tabs.TryGetValue(tab, out var info))
                activeChildHwnd = info.ChildHwnd;
            if (activeChildHwnd == IntPtr.Zero && _tabs.Count > 0)
                activeChildHwnd = _tabs.Values.FirstOrDefault(t => t.ChildHwnd != IntPtr.Zero)?.ChildHwnd ?? IntPtr.Zero;
            _lastActiveHwnd = activeChildHwnd;
        }

        if (activeChildHwnd != IntPtr.Zero)
        {
            int targetX = newPos.X + _childOffsetX;
            int targetY = newPos.Y + _childOffsetY;

            SetWindowPos(activeChildHwnd, IntPtr.Zero,
                targetX,
                targetY,
                _childWidth,
                _childHeight,
                SWP_SHOWWINDOW | SWP_NOACTIVATE | SWP_NOZORDER);
        }
    }

    private bool _repositionScheduled = false;

    private void ScheduleReposition()
    {
        _needsReposition = true;
        if (_repositionScheduled || _isClosing) return;

        _repositionScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _repositionScheduled = false;
            if (_isClosing || !IsLoaded) return;

            _needsReposition = false;
            DoReposition();
        }, DispatcherPriority.Render);
    }

    private static void SetThrottled(TabInfo info, bool throttled)
    {
        if (info.IsThrottled == throttled)
            return;

        info.IsThrottled = throttled;
        PostMessage(info.ChildHwnd, WM_SKUA_THROTTLE, new IntPtr(throttled ? 1 : 0), IntPtr.Zero);
    }

    private static void HideTab(TabInfo info)
    {
        SetThrottled(info, true);

        // Keep inactive tabs hidden instead of moving them off-screen with an async
        // SWP_SHOWWINDOW request that could race with tray hide/show.
        ShowWindow(info.ChildHwnd, SW_HIDE);
    }

    /// <summary>
    /// Throttles the playing tabs behind the selected one. Selecting a tab throttles the others, but a tab opened in
    /// the background may never see that happen: it kept drawing off-screen at full speed. It waits for the account to
    /// be in a map so the login and loading screens run as before.
    /// </summary>
    private void ThrottleBackgroundTabs(HashSet<int> playingPids)
    {
        if (_isGridViewEnabled || WindowState == WindowState.Minimized || !IsVisible || InstancesTabControl.SelectedItem is not TabItem selected)
            return;

        foreach ((TabItem tab, TabInfo info) in _tabs)
        {
            if (tab != selected && !info.IsThrottled && info.ChildHwnd != IntPtr.Zero && info.Process is { } process && playingPids.Contains(process.Id))
                HideTab(info);
        }
    }

    private void DoReposition()
    {
        if (!IsLoaded || _isClosing || _isDraggingWindow) return;

        if (_isRepositioning)
        {
            _needsReposition = true;
            return;
        }

        _isRepositioning = true;
        try
        {
            TabItem? selectedTab = InstancesTabControl.SelectedItem as TabItem;
            if (!_isGridViewEnabled && selectedTab == null)
            {
                selectedTab = (_lastSelectedTab != null && InstancesTabControl.Items.Contains(_lastSelectedTab))
                    ? _lastSelectedTab
                    : InstancesTabControl.Items.OfType<TabItem>().FirstOrDefault();

                if (selectedTab != null)
                {
                    _ignoreSelectionChange = true;
                    InstancesTabControl.SelectedItem = selectedTab;
                    _ignoreSelectionChange = false;
                }
            }

            if (!_isGridViewEnabled && selectedTab == null) return;

            if (WindowState == WindowState.Minimized || !IsVisible)
            {
                // Let Windows handle visibility for owned windows when the host is hidden.
                // Explicitly hiding the embedded Flash HWND can leave the child renderer black
                // after restoration, so do not send SW_HIDE to child windows here.
                return;
            }

            PixelPoint screenTL;
            PixelPoint screenBR;
            try
            {
                screenTL = HostContainer.PointToScreen(new Point(0, 0));
                screenBR = HostContainer.PointToScreen(new Point(HostContainer.Bounds.Width, HostContainer.Bounds.Height));
            }
            catch
            {
                return;
            }

            int x = screenTL.X;
            int y = screenTL.Y;
            int w = Math.Max(screenBR.X - screenTL.X, 1);
            int h = Math.Max(screenBR.Y - screenTL.Y, 1);

            if (w <= 1 || h <= 1) return;

            _childOffsetX = x - Position.X;
            _childOffsetY = y - Position.Y;
            _childWidth = w;
            _childHeight = h;
            _lastFastX = Position.X;
            _lastFastY = Position.Y;

            // Do not include SWP_SHOWWINDOW in queued position requests. A stale async request
            // can otherwise re-show a child after the host has been hidden from the tray.
            uint baseFlags = SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS | SWP_NOZORDER;

            var activeWindows = InstancesTabControl.Items.OfType<TabItem>()
                .Where(t => _tabs.ContainsKey(t))
                .Select(t => _tabs[t])
                .Where(v => v.ChildHwnd != IntPtr.Zero)
                .ToList();

            bool isLoading = false;
            if (_isGridViewEnabled)
            {
                isLoading = _tabs.Values.Any(v => v.ChildHwnd == IntPtr.Zero);
            }
            else
            {
                if (selectedTab != null && _tabs.TryGetValue(selectedTab, out TabInfo? activeInfo) && activeInfo.ChildHwnd == IntPtr.Zero)
                    isLoading = true;
            }
            if (LoadingIndicator != null) LoadingIndicator.IsVisible = isLoading;

            if (activeWindows.Count == 0) return;

            if (_isGridViewEnabled)
            {
                int n = activeWindows.Count;
                int cols = (int)Math.Ceiling(Math.Sqrt(n));
                int rows = (int)Math.Ceiling((double)n / cols);
                int cellW = w / cols;
                int cellH = h / rows;

                _gridTiles.Clear();
                for (int i = 0; i < n; i++)
                {
                    int r = i / cols;
                    int c = i % cols;
                    _gridTiles.Add(new GridTile
                    {
                        Hwnd = activeWindows[i].ChildHwnd,
                        OffsetX = _childOffsetX + (c * cellW),
                        OffsetY = _childOffsetY + (r * cellH),
                        Width = cellW,
                        Height = cellH
                    });
                    SetWindowPos(activeWindows[i].ChildHwnd, IntPtr.Zero, x + c * cellW, y + r * cellH, cellW, cellH, baseFlags);
                    ShowWindow(activeWindows[i].ChildHwnd, SW_SHOW);
                    SetThrottled(activeWindows[i], false);
                }
                _lastGridViewState = true;
                _lastActiveHwnd = IntPtr.Zero;
                if (selectedTab != null && _tabs.TryGetValue(selectedTab, out TabInfo? selInfo) && selInfo.ChildHwnd != IntPtr.Zero)
                    HotKeys.ActiveChildHwnd = selInfo.ChildHwnd;
                else if (activeWindows.Count > 0)
                    HotKeys.ActiveChildHwnd = activeWindows[0].ChildHwnd;
            }
            else
            {
                TabInfo? activeInfo = null;
                IntPtr activeChildHwnd = IntPtr.Zero;
                if (selectedTab != null && _tabs.TryGetValue(selectedTab, out activeInfo) && activeInfo.ChildHwnd != IntPtr.Zero)
                {
                    activeChildHwnd = activeInfo.ChildHwnd;
                }
                if (activeChildHwnd == IntPtr.Zero && _tabs.Count > 0)
                {
                    activeChildHwnd = _tabs.Values.FirstOrDefault(t => t.ChildHwnd != IntPtr.Zero)?.ChildHwnd ?? IntPtr.Zero;
                }
                HotKeys.ActiveChildHwnd = activeChildHwnd;

                if (x == _lastX && y == _lastY && w == _lastW && h == _lastH &&
                    activeChildHwnd == _lastActiveHwnd && _lastGridViewState == _isGridViewEnabled)
                {
                    return;
                }

                _lastX = x;
                _lastY = y;
                _lastW = w;
                _lastH = h;
                _lastActiveHwnd = activeChildHwnd;
                _lastGridViewState = false;

                if (activeChildHwnd != IntPtr.Zero)
                {
                    SetWindowPos(activeChildHwnd, IntPtr.Zero, x, y, w, h, baseFlags);
                    ShowWindow(activeChildHwnd, SW_SHOW);
                    if (activeInfo != null)
                        SetThrottled(activeInfo, false);
                }

                foreach (var kvp in _tabs)
                {
                    if (kvp.Key == selectedTab) continue;

                    TabInfo info = kvp.Value;
                    if (info.ChildHwnd == IntPtr.Zero) continue;

                    HideTab(info);
                }
            }
        }
        finally
        {
            _isRepositioning = false;
            if (_needsReposition)
            {
                _needsReposition = false;
                Dispatcher.UIThread.Post(DoReposition, DispatcherPriority.Render);
            }

            // ShowWindow(SW_SHOW) above may lift a game window over an open host dialog.
            if (IsHostModalOpen)
                KeepGameWindowsBelowHostWindows();
        }
    }

    #endregion Tab Switching & Positioning

    private static IntPtr FindWindowByProcessId(int processId)
    {
        IntPtr result = IntPtr.Zero;
        EnumWindows((hWnd, lParam) =>
        {
            GetWindowThreadProcessId(hWnd, out uint pid);
            if ((int)pid == processId)
            {
                System.Text.StringBuilder sb = new(256);
                GetWindowText(hWnd, sb, sb.Capacity);
                string title = sb.ToString();

                // Match WPF exactly: just check if it's visible and belongs to the process.
                if (IsWindowVisible(hWnd))
                {
                    result = hWnd;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        return result;
    }

    #region Tab Management

    private void CloseTab(TabItem tab)
    {
        if (!_tabs.ContainsKey(tab) && !InstancesTabControl.Items.Contains(tab))
            return;

        if (_tabs.TryGetValue(tab, out TabInfo? info))
        {
            CompleteTabLaunch(info, false);
            _tabs.Remove(tab);
            Task.Run(() =>
            {
                try
                {
                    if (info.ChildHwnd != IntPtr.Zero)
                        ShowWindow(info.ChildHwnd, SW_HIDE);
                    if (info.Process != null && !info.Process.HasExited)
                        info.Process.Kill();
                    if (info.Process != null)
                    {
                        try { File.Delete(Path.Combine(Path.GetTempPath(), "VibeSkuaTabs", $"{info.Process.Id}.txt")); } catch { }
                        try { File.Delete(Path.Combine(Path.GetTempPath(), "VibeSkuaTabs", $"{info.Process.Id}.location.json")); } catch { }
                        try { File.Delete(Path.Combine(Path.GetTempPath(), "VibeSkuaTabs", $"{info.Process.Id}.remote.txt")); } catch { }
                    }
                }
                catch { }
            });
        }
        InstancesTabControl.Items.Remove(tab);
        UpdateTabScrollButtons();

        if (_tabs.Count == 0 || !InstancesTabControl.Items.OfType<TabItem>().Any())
        {
            _lastSelectedTab = null;
            _lastActiveHwnd = IntPtr.Zero;
            _isGridViewEnabled = false;

            // Army Queue passes this flag so its monitored host process exits after the
            // final account finishes. Without it, keep the normal reusable tab host open.
            if (_initialArgs.Contains("--exit-on-script-stop", StringComparer.OrdinalIgnoreCase))
            {
                Close();
                return;
            }

            // Keep the normal host alive when the final account tab closes so the user
            // can open another tab without restarting VibeSkua.
            if (!IsVisible)
                Show();
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            Activate();
            ScheduleReposition();
            return;
        }

        if (_isGridViewEnabled)
        {
            if (_tabs.Count <= 1)
            {
                ExitGridView();
                return;
            }

            DoReposition();
            return;
        }

        var remaining = InstancesTabControl.Items.OfType<TabItem>().FirstOrDefault();
        if (remaining != null && InstancesTabControl.SelectedItem == null)
            InstancesTabControl.SelectedItem = remaining;
    }

    public void AddNewInstance(string rawArgs)
    {
        AddNewInstance(ParseRawCommandLine(rawArgs));
    }

    public bool AddNewInstance(string[]? clientArgs = null, Action<bool>? launchCompletion = null)
    {
        clientArgs ??= Array.Empty<string>();

        int availableId = 1;
        var currentTitles = InstancesTabControl.Items.OfType<TabItem>()
            .Select(t => t.Header as StackPanel)
            .Where(p => p != null)
            .Select(p => p!.Children.OfType<TextBlock>().FirstOrDefault(tb => tb.Text != "✕")?.Text)
            .Where(t => t != null && (t.StartsWith("User ") || t.StartsWith("Skua ")))
            .Select(t =>
            {
                string numStr = t!.StartsWith("User ") ? t.Substring(5) : t.Substring(5);
                int.TryParse(numStr, out int id);
                return id;
            })
            .ToList();

        while (currentTitles.Contains(availableId))
        {
            availableId++;
        }

        string tabName = "User " + availableId;
        string? accountUsername = null;
        for (int i = 0; i < clientArgs.Length; i++)
        {
            if ((clientArgs[i] == "-u" || clientArgs[i] == "--user") && i + 1 < clientArgs.Length)
            {
                if (!string.IsNullOrWhiteSpace(clientArgs[i + 1]))
                {
                    accountUsername = clientArgs[i + 1].Trim();
                    tabName = accountUsername;
                }
                break;
            }
        }

        FileStream? accountReservation = null;
        if (!string.IsNullOrWhiteSpace(accountUsername))
        {
            if (FindExistingAccountTab(accountUsername) is not null || IsExternalAccountRunning(accountUsername))
            {
                launchCompletion?.Invoke(false);
                return false;
            }

            accountReservation = TryAcquireAccountReservation(accountUsername);
            if (accountReservation is null)
            {
                launchCompletion?.Invoke(false);
                return false;
            }
        }

        #region Tab Header UI

        StackPanel headerPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        MaterialIcon tabIcon = new MaterialIcon
        {
            Kind = MaterialIconKind.ShieldAccountOutline,
            Width = 13,
            Height = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        tabIcon[!MaterialIcon.ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaAccentBrush");

        TextBox editTitle = new TextBox
        {
            Text = tabName,
            IsVisible = false,
            MinWidth = 60,
            MaxWidth = 180,
            Height = 24,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(4, 1, 4, 1),
            Margin = new Thickness(0, 0, 6, 0),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4)
        };
        editTitle[!TextBox.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaSurfaceAltBrush");
        editTitle[!TextBox.ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaTextBrush");
        editTitle[!TextBox.CaretBrushProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaTextBrush");
        editTitle[!TextBox.BorderBrushProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaBorderBrush");

        TextBlock title = new TextBlock
        {
            Text = tabName,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            FontWeight = FontWeight.SemiBold,
            FontSize = 12
        };
        title[!TextBlock.ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaTextBrush");

        Border closeBtn = new Border
        {
            Background = Brushes.Transparent,
            Cursor = new global::Avalonia.Input.Cursor(global::Avalonia.Input.StandardCursorType.Hand),
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            VerticalAlignment = VerticalAlignment.Center
        };
        TextBlock closeTxt = new TextBlock
        {
            Text = "✕",
            FontSize = 10,
            FontWeight = FontWeight.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        closeTxt[!TextBlock.ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaMutedTextBrush");
        closeBtn.Child = closeTxt;

        headerPanel.Children.Add(tabIcon);
        headerPanel.Children.Add(editTitle);
        headerPanel.Children.Add(title);
        headerPanel.Children.Add(closeBtn);

        closeBtn.PointerEntered += (s, ev) => { closeTxt.Foreground = Brushes.White; closeBtn.Background = new SolidColorBrush(Color.Parse("#EF4444")); };
        closeBtn.PointerExited += (s, ev) => { closeTxt[!TextBlock.ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SkuaMutedTextBrush"); closeBtn.Background = Brushes.Transparent; };

        TabInfo info = new()
        {
            Username = accountUsername,
            LaunchCompletion = launchCompletion,
            AccountReservation = accountReservation
        };

        Action closeEditMode = () =>
        {
            if (!editTitle.IsVisible) return;
            string newName = string.IsNullOrWhiteSpace(editTitle.Text) ? title.Text : editTitle.Text;
            if (title.Text != newName)
            {
                title.Text = newName;
                info.IsCustomNamed = true;
            }
            title.IsVisible = true;
            editTitle.IsVisible = false;
        };

        title.DoubleTapped += (s, ev) =>
        {
            editTitle.Text = title.Text;
            title.IsVisible = false;
            editTitle.IsVisible = true;

            Dispatcher.UIThread.Post(() =>
            {
                editTitle.Focus();
                editTitle.SelectAll();
            }, DispatcherPriority.Input);

            ev.Handled = true;
        };

        editTitle.LostFocus += (s, ev) => closeEditMode();

        editTitle.KeyDown += (s, ev) =>
        {
            if (ev.Key == Key.Enter)
            {
                closeEditMode();
                ev.Handled = true;
            }
            else if (ev.Key == Key.Escape)
            {
                editTitle.Text = title.Text; // revert
                closeEditMode();
                ev.Handled = true;
            }
        };

        #endregion Tab Header UI

        TabItem newTab = new TabItem { Header = headerPanel };
        DragDrop.SetAllowDrop(newTab, true);

        InstancesTabControl.Items.Add(newTab);
        if (InstancesTabControl.SelectedItem == null)
        {
            InstancesTabControl.SelectedItem = newTab;
        }
        Dispatcher.UIThread.Post(() =>
        {
            TabScrollViewer.Offset = new Vector(Math.Max(0, TabScrollViewer.Extent.Width - TabScrollViewer.Viewport.Width), 0);
            UpdateTabScrollButtons();
        }, DispatcherPriority.Background);

        _tabs[newTab] = info;

        Action spawn = null!;
        spawn = () =>
        {
            if (_isClosing || !_tabs.ContainsKey(newTab))
            {
                info.AccountReservation?.Dispose();
                info.AccountReservation = null;
                CompleteTabLaunch(info, false);
                _isSpawning = false;
                ProcessNextSpawn();
                return;
            }

            Process p = new Process();
            p.StartInfo = Skua.Core.ClientLauncher.CreateClientStart(out bool is32Bit);
            Stopwatch startedAt = Stopwatch.StartNew();

            // A 32-bit client that ended, failed to start or hung before it showed its window: the next clients run as
            // 64-bit, and this tab starts again once as 64-bit instead of closing or staying empty. Runs on the UI
            // thread. True while this tab is starting again, so the exit of the failed process does not close it.
            int restarting = 0;
            bool RestartAs64Bit()
            {
                if (Volatile.Read(ref restarting) == 1)
                    return true;
                if (!Skua.Core.ClientStartWatch.ShouldRetryAs64Bit(is32Bit, info.ChildHwnd != IntPtr.Zero, info.RestartedAs64Bit,
                        !_isClosing && _tabs.ContainsKey(newTab)))
                    return false;
                Volatile.Write(ref restarting, 1);
                Skua.Core.ClientLauncher.Report32BitStartFailure();
                info.RestartedAs64Bit = true;
                Trace.WriteLine($"The 32-bit client of tab '{tabName}' did not start; starting it again as 64-bit.");
                EnqueueSpawn(spawn);
                return true;
            }

            p.StartInfo.ArgumentList.Add("--embed");
            p.StartInfo.ArgumentList.Add(_hostHwnd.ToInt64().ToString());
            p.StartInfo.ArgumentList.Add("--host-pid");
            p.StartInfo.ArgumentList.Add(Process.GetCurrentProcess().Id.ToString());
            if (!string.IsNullOrWhiteSpace(App.HostInstanceId))
            {
                p.StartInfo.ArgumentList.Add("--host-instance");
                p.StartInfo.ArgumentList.Add(App.HostInstanceId);
            }

            foreach (string arg in clientArgs)
            {
                if (!string.IsNullOrEmpty(arg))
                    p.StartInfo.ArgumentList.Add(arg);
            }

            p.EnableRaisingEvents = true;
            p.Exited += (s, e) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (is32Bit && info.ChildHwnd == IntPtr.Zero && !_isClosing && _tabs.ContainsKey(newTab))
                    {
                        Skua.Core.ClientLauncher.Report32BitStartFailure();
                        if (RestartAs64Bit())
                            return;
                    }
                    CompleteTabLaunch(info, false);
                    info.AccountReservation?.Dispose();
                    info.AccountReservation = null;
                    if (!_isClosing)
                        CloseTab(newTab);
                    UpdateQuickLaunchStatuses();
                });
            };

            try
            {
                p.Start();
            }
            catch (Exception ex)
            {
                p.Dispose();
                if (is32Bit)
                {
                    Skua.Core.ClientLauncher.Report32BitStartFailure();
                    if (RestartAs64Bit())
                    {
                        Trace.WriteLine($"VibeSkua failed to start the 32-bit client for tab '{tabName}': {ex.Message}");
                        _isSpawning = false;
                        Dispatcher.UIThread.Post(ProcessNextSpawn, DispatcherPriority.Background);
                        return;
                    }
                }
                CompleteTabLaunch(info, false);
                info.AccountReservation?.Dispose();
                info.AccountReservation = null;
                _isSpawning = false;
                Trace.WriteLine($"VibeSkua failed to start child process for tab '{tabName}': {ex}");
                Dispatcher.UIThread.Post(() =>
                {
                    if (_tabs.ContainsKey(newTab))
                        CloseTab(newTab);
                    ProcessNextSpawn();
                }, DispatcherPriority.Background);
                return;
            }

            info.Process = p;

            // A client that never reports a logged-in identity must not hold the account
            // reservation forever. Terminate the stalled child so a retry can acquire it.
            if (!string.IsNullOrWhiteSpace(accountUsername))
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromMinutes(3));
                    if (p.HasExited || !string.IsNullOrWhiteSpace(GetProcessLoggedInUsername(info)))
                        return;

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (p.HasExited || !string.IsNullOrWhiteSpace(GetProcessLoggedInUsername(info)))
                            return;

                        CompleteTabLaunch(info, false);
                        try { p.Kill(entireProcessTree: true); } catch { }
                    });
                });
            }

            try
            {
                EnsureChildJobObject();
                if (_childJobHandle != IntPtr.Zero)
                    AssignProcessToJobObject(_childJobHandle, p.Handle);
            }
            catch { }
            HotKeys.RegisterSkuaPid((uint)p.Id);

            int pid = p.Id;
            Task.Run(async () =>
            {
                bool childWindowFound = false;

                for (int attempt = 0; attempt < 120 && !p.HasExited && info.ChildHwnd == IntPtr.Zero && !_isClosing; attempt++)
                {
                    await Task.Delay(50);

                    if (info.ChildHwnd != IntPtr.Zero)
                    {
                        childWindowFound = true;
                        break;
                    }

                    IntPtr childHwnd = FindWindowByProcessId(pid);
                    if (childHwnd != IntPtr.Zero)
                    {
                        childWindowFound = true;
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!_isClosing && info.ChildHwnd == IntPtr.Zero)
                                AttachChildWindow(info, childHwnd);
                        });
                        break;
                    }
                }

                // AttachChildWindow advances the spawn queue itself. Do not advance it again
                // when a window was found but its UI-thread attachment has not run yet.
                if (!childWindowFound && info.ChildHwnd == IntPtr.Zero)
                {
                    // Here, before the queue advances: the Exited handler reports it too, but from a later UI-thread
                    // post, and the next client would already have been started as 32-bit. A client that is only slow
                    // is not a failure: it may still show its window.
                    // A tab closed before its window appeared had its process ended on purpose: not a failure either.
                    if (is32Bit && p.HasExited
                        && await Dispatcher.UIThread.InvokeAsync(() => !_isClosing && _tabs.ContainsKey(newTab)))
                        Skua.Core.ClientLauncher.Report32BitStartFailure();
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (info.ChildHwnd == IntPtr.Zero)
                        {
                            _isSpawning = false;
                            ProcessNextSpawn();
                        }
                    });

                    // A 32-bit client still running without a window: the queue goes on, and this one gets until the
                    // deadline. Its window may still come (it attaches itself); if not, it is ended and its tab starts
                    // again as 64-bit.
                    if (is32Bit && !p.HasExited && !_isClosing)
                    {
                        bool shown = await Skua.Core.ClientStartWatch.WaitForWindowAsync(() => info.ChildHwnd != IntPtr.Zero,
                            () => p.HasExited || _isClosing, startedAt, Skua.Core.ClientStartWatch.Deadline32Bit);
                        if (!shown && !p.HasExited && !_isClosing)
                        {
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (info.ChildHwnd != IntPtr.Zero || p.HasExited || !RestartAs64Bit())
                                    return;
                                Trace.WriteLine($"The 32-bit client of tab '{tabName}' showed no window in {Skua.Core.ClientStartWatch.Deadline32Bit.TotalSeconds:0} s.");
                                try { p.Kill(entireProcessTree: true); } catch { }
                            });
                        }
                    }
                }
            });
        };

        EnqueueSpawn(spawn);

        #region Tab Interactions

        closeBtn.PointerPressed += (s, ev) =>
        {
            CloseTab(newTab);
            ev.Handled = true;
        };

        headerPanel.PointerReleased += (s, ev) =>
        {
            if (ev.InitialPressMouseButton == MouseButton.Middle)
                CloseTab(newTab);
        };

        ContextMenu ctx = new ContextMenu();
        MenuItem closeItem = new MenuItem { Header = "Close Tab" };
        closeItem.Click += (s, ev) => CloseTab(newTab);
        MenuItem closeOthersItem = new MenuItem { Header = "Close Other Tabs" };
        closeOthersItem.Click += (s, ev) =>
        {
            var toRemove = InstancesTabControl.Items.OfType<TabItem>().Where(t => t != newTab && t.Header is StackPanel).ToList();
            foreach (var tab in toRemove) CloseTab(tab);
        };
        MenuItem closeRightItem = new MenuItem { Header = "Close Tabs to the Right" };
        closeRightItem.Click += (s, ev) =>
        {
            int idx = InstancesTabControl.Items.IndexOf(newTab);
            var toRemove = InstancesTabControl.Items.OfType<TabItem>().Where((t, i) => i > idx && t.Header is StackPanel).ToList();
            foreach (var tab in toRemove) CloseTab(tab);
        };
        ctx.Items.Add(closeItem);
        ctx.Items.Add(closeOthersItem);
        ctx.Items.Add(closeRightItem);
        ctx.Items.Add(new Separator());

        MenuItem addToGroupItem = new MenuItem
        {
            Header = "Add to Group",
            Icon = new MaterialIcon { Kind = MaterialIconKind.AccountMultiplePlus, Width = 14, Height = 14 }
        };
        ctx.Items.Add(addToGroupItem);

        void UpdateGroupSubMenu()
        {
            PopulateAddToGroupMenu(addToGroupItem, newTab, info, title.Text);
        }

        UpdateGroupSubMenu();
        headerPanel.ContextRequested += (s, ev) => UpdateGroupSubMenu();
        newTab.ContextRequested += (s, ev) => UpdateGroupSubMenu();

        headerPanel.ContextMenu = ctx;
        newTab.ContextMenu = ctx;

        Point startPoint = new Point();
        PointerPressedEventArgs? dragStartEvent = null;
        headerPanel.PointerPressed += (s, ev) =>
        {
            var prop = ev.GetCurrentPoint(headerPanel).Properties;
            if (prop.IsRightButtonPressed)
            {
                InstancesTabControl.SelectedItem = newTab;
                return;
            }

            if (!prop.IsLeftButtonPressed)
                return;

            startPoint = ev.GetPosition(null);
            dragStartEvent = ev;
            InstancesTabControl.SelectedItem = newTab;

            if (_isGridViewEnabled)
            {
                _isGridViewEnabled = false;
                UpdateGridViewBorderColor();
                foreach (var tInfo in _tabs.Values)
                {
                    if (tInfo.ChildHwnd != IntPtr.Zero)
                    {
                        PostMessage(tInfo.ChildHwnd, WM_SKUA_GRIDVIEW, IntPtr.Zero, IntPtr.Zero);
                    }
                }
                DoReposition();
            }
            ev.Handled = true;
        };

        newTab.PointerPressed += (s, ev) =>
        {
            if (ev.GetCurrentPoint(newTab).Properties.IsRightButtonPressed)
            {
                InstancesTabControl.SelectedItem = newTab;
            }
        };

        headerPanel.PointerReleased += (s, ev) => dragStartEvent = null;

        headerPanel.PointerMoved += async (s, ev) =>
        {
            if (editTitle.IsVisible) return;

            if (ev.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
            {
                Point mousePos = ev.GetPosition(null);
                Vector diff = startPoint - mousePos;
                if ((Math.Abs(diff.X) > 4 || Math.Abs(diff.Y) > 4) && dragStartEvent is { } dragStart)
                {
                    dragStartEvent = null;
                    DataTransfer dragData = new();
                    dragData.Add(DataTransferItem.Create(TabItemDataFormat, newTab));
                    await DragDrop.DoDragDropAsync(dragStart, dragData, DragDropEffects.Move);
                }
            }
        };

        newTab.AddHandler(DragDrop.DropEvent, (s, ev) =>
        {
            if (ev.DataTransfer.TryGetValue(TabItemDataFormat) is TabItem droppedTab && droppedTab != newTab)
            {
                int targetIndex = InstancesTabControl.Items.IndexOf(newTab);
                InstancesTabControl.Items.Remove(droppedTab);
                InstancesTabControl.Items.Insert(targetIndex, droppedTab);
                InstancesTabControl.SelectedItem = droppedTab;
            }
        });

        #endregion Tab Interactions
        return true;
    }

    #region Group Assignment Helper

    private string? GetProcessLoggedInUsername(TabInfo? info)
    {
        if (info?.Process == null || info.Process.HasExited)
            return null;

        try
        {
            string directory = Path.Combine(Path.GetTempPath(), "VibeSkuaTabs");
            string file = Path.Combine(directory, $"{info.Process.Id}.txt");
            if (!File.Exists(file)
                || File.GetLastWriteTimeUtc(file) < info.Process.StartTime.ToUniversalTime())
                return null;

            string locationFile = Path.Combine(directory, $"{info.Process.Id}.location.json");
            if (File.Exists(locationFile))
            {
                using JsonDocument location = JsonDocument.Parse(File.ReadAllText(locationFile));
                if (location.RootElement.TryGetProperty("LoggedIn", out JsonElement loggedIn)
                    && loggedIn.ValueKind == JsonValueKind.False)
                    return null;
            }

            string username = File.ReadAllText(file).Trim();
            if (!string.IsNullOrWhiteSpace(username)
                && !username.StartsWith("User ", StringComparison.OrdinalIgnoreCase)
                && !username.StartsWith("Skua ", StringComparison.OrdinalIgnoreCase))
                return username;
        }
        catch { }

        return null;
    }

    private string? GetTabLoggedInUsername(TabItem tab, TabInfo? info, string currentTitle)
    {
        string? processUsername = GetProcessLoggedInUsername(info);
        if (!string.IsNullOrWhiteSpace(processUsername))
            return processUsername;

        string title = currentTitle?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(title) &&
            !title.StartsWith("User ", StringComparison.OrdinalIgnoreCase) &&
            !title.StartsWith("Skua ", StringComparison.OrdinalIgnoreCase))
            return title;

        return null;
    }

    private static void CompleteTabLaunch(TabInfo info, bool success)
    {
        Action<bool>? completion = info.LaunchCompletion;
        if (completion == null)
            return;

        info.LaunchCompletion = null;
        completion(success);
    }

    private void PopulateAddToGroupMenu(MenuItem parentItem, TabItem tab, TabInfo? info, string currentTitle)
    {
        parentItem.Items.Clear();

        string? loggedInUsername = GetTabLoggedInUsername(tab, info, currentTitle);
        if (string.IsNullOrWhiteSpace(loggedInUsername))
        {
            MenuItem notLoggedInItem = new MenuItem
            {
                Header = "Please log in first",
                Icon = new MaterialIcon { Kind = MaterialIconKind.AlertCircleOutline, Width = 14, Height = 14 }
            };
            notLoggedInItem.Click += (s, ev) =>
            {
                Ioc.Default.GetService<IDialogService>()?.ShowMessageBox(
                    "Please log in to your game account first before adding it to an account group.",
                    "Account Not Logged In");
            };
            parentItem.Items.Add(notLoggedInItem);
            return;
        }

        string accountName = loggedInUsername;
        ISettingsService? settings = Ioc.Default.GetService<ISettingsService>();
        settings?.ReloadSettings();
        List<GroupData> groups = settings?.Get<List<GroupData>>("AccountGroups") ?? new List<GroupData>();

        if (groups.Count > 0)
        {
            foreach (var group in groups)
            {
                bool alreadyInGroup = group.Accounts.Contains(accountName, StringComparer.OrdinalIgnoreCase);
                MenuItem groupItem = new MenuItem
                {
                    Header = group.Name,
                    Icon = alreadyInGroup ? new MaterialIcon { Kind = MaterialIconKind.Check, Width = 14, Height = 14 } : null
                };
                groupItem.Click += (s, ev) =>
                {
                    AddAccountToGroupAndManaged(accountName, group, settings);
                };
                parentItem.Items.Add(groupItem);
            }
            parentItem.Items.Add(new Separator());
        }
        else
        {
            MenuItem emptyItem = new MenuItem { Header = "No groups created", IsEnabled = false };
            parentItem.Items.Add(emptyItem);
            parentItem.Items.Add(new Separator());
        }

        MenuItem newGroupItem = new MenuItem
        {
            Header = "+ New Group...",
            Icon = new MaterialIcon { Kind = MaterialIconKind.Plus, Width = 14, Height = 14 }
        };
        newGroupItem.Click += (s, ev) =>
        {
            var dialogService = Ioc.Default.GetService<IDialogService>();
            if (dialogService == null) return;

            var inputVm = new InputDialogViewModel("New Group", "Enter group name:", "Group Name", false);
            if (dialogService.ShowDialog(inputVm) == true && !string.IsNullOrWhiteSpace(inputVm.DialogTextInput))
            {
                string newGroupName = inputVm.DialogTextInput.Trim();
                var existing = groups.FirstOrDefault(g => g.Name.Equals(newGroupName, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                {
                    existing = new GroupData { Name = newGroupName };
                    groups.Add(existing);
                }
                AddAccountToGroupAndManaged(accountName, existing, settings);
            }
        };
        parentItem.Items.Add(newGroupItem);
    }

    private void AddAccountToGroupAndManaged(string accountName, GroupData group, ISettingsService? settings)
    {
        if (settings == null) return;
        var dialogService = Ioc.Default.GetService<IDialogService>();

        settings.ReloadSettings();

        // 1. Ensure the account exists in ManagedAccounts so it appears in VibeSkua Manager!
        var accs = settings.Get<Dictionary<string, AccountData>>("ManagedAccounts") ?? new();
        if (!accs.ContainsKey(accountName))
        {
            accs[accountName] = new AccountData
            {
                DisplayName = accountName,
                Password = string.Empty,
                Tags = new List<string>(),
                UseCheck = false
            };
            settings.Set("ManagedAccounts", accs);
        }

        // 2. Ensure account is in the selected group
        var currentGroups = settings.Get<List<GroupData>>("AccountGroups") ?? new List<GroupData>();
        var targetGroup = currentGroups.FirstOrDefault(g => g.Name.Equals(group.Name, StringComparison.OrdinalIgnoreCase));
        if (targetGroup == null)
        {
            targetGroup = new GroupData { Name = group.Name };
            currentGroups.Add(targetGroup);
        }

        if (!targetGroup.Accounts.Contains(accountName, StringComparer.OrdinalIgnoreCase))
        {
            targetGroup.Accounts.Add(accountName);
            settings.Set("AccountGroups", currentGroups);
            dialogService?.ShowMessageBox($"Added '{accountName}' to group '{targetGroup.Name}'.", "Add to Group");
        }
        else
        {
            dialogService?.ShowMessageBox($"'{accountName}' is already in group '{targetGroup.Name}'.", "Add to Group");
        }
    }

    #endregion Group Assignment Helper

    #region Remote Control Gateway Helpers

    public int GetActiveChildPid()
    {
        try
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                return Dispatcher.UIThread.Invoke(() => GetActiveChildPid());
            }

            string dir = Path.Combine(Path.GetTempPath(), "VibeSkuaTabs");

            bool IsTabAuthenticated(int pid)
            {
                try
                {
                    string userFile = Path.Combine(dir, $"{pid}.txt");
                    if (File.Exists(userFile))
                    {
                        string u = File.ReadAllText(userFile).Trim();
                        if (!string.IsNullOrWhiteSpace(u) && !u.StartsWith("User ") && !u.StartsWith("Skua "))
                            return true;
                    }
                    string locFile = Path.Combine(dir, $"{pid}.location.json");
                    if (File.Exists(locFile))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(locFile));
                        if (doc.RootElement.TryGetProperty("LoggedIn", out var li) && li.GetBoolean())
                            return true;
                    }
                }
                catch { }
                return false;
            }

            // 1. If currently selected tab is alive and has an active login session, use it
            if (InstancesTabControl.SelectedItem is TabItem selTab &&
                _tabs.TryGetValue(selTab, out TabInfo? info) &&
                info.Process != null && !info.Process.HasExited &&
                IsTabAuthenticated(info.Process.Id))
            {
                return info.Process.Id;
            }

            // 2. Check all tabs for any that has an active logged-in character
            foreach (var tabInfo in _tabs.Values)
            {
                if (tabInfo.Process != null && !tabInfo.Process.HasExited && IsTabAuthenticated(tabInfo.Process.Id))
                {
                    return tabInfo.Process.Id;
                }
            }

            // 3. Fallback to currently selected tab even if unauthenticated
            if (InstancesTabControl.SelectedItem is TabItem selTab2 &&
                _tabs.TryGetValue(selTab2, out TabInfo? info2) &&
                info2.Process != null && !info2.Process.HasExited)
            {
                return info2.Process.Id;
            }

            // 4. Fallback to any alive tab
            foreach (var tabInfo in _tabs.Values)
            {
                if (tabInfo.Process != null && !tabInfo.Process.HasExited)
                    return tabInfo.Process.Id;
            }
        }
        catch { }

        return 0;
    }

    public void SelectTabByPid(int pid)
    {
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var kvp in _tabs)
            {
                if (kvp.Value?.Process != null && kvp.Value.Process.Id == pid)
                {
                    InstancesTabControl.SelectedItem = kvp.Key;
                    break;
                }
            }
        });
    }

    public void FocusTabByPid(int pid)
    {
        Dispatcher.UIThread.Post(() =>
        {
            SelectTabByPid(pid);
            try
            {
                if (WindowState == WindowState.Minimized)
                    WindowState = WindowState.Normal;
                Show();
                Activate();
                Topmost = true;
                Topmost = false;
                Focus();
            }
            catch { }
        });
    }

    public bool CloseTabByPid(int pid)
    {
        return Dispatcher.UIThread.Invoke(() =>
        {
            foreach (var kvp in _tabs)
            {
                if (kvp.Value?.Process != null && kvp.Value.Process.Id == pid)
                {
                    CloseTab(kvp.Key);
                    return true;
                }
            }
            return false;
        });
    }

    public void LaunchAccount(string username, string? password = null, string? server = null, Action<bool>? onCompleted = null)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (FindExistingAccountTab(username) is TabItem existingTab)
            {
                FocusAccountTab(existingTab);
                onCompleted?.Invoke(true);
                return;
            }

            ISettingsService settings = Ioc.Default.GetRequiredService<ISettingsService>();
            settings.ReloadSettings();
            Dictionary<string, AccountData>? accs = settings.Get<Dictionary<string, AccountData>>("ManagedAccounts");
            string pass = password ?? string.Empty;
            if (string.IsNullOrEmpty(pass) && accs != null && accs.TryGetValue(username, out var acc))
            {
                pass = acc.Password ?? string.Empty;
            }
            if (!string.IsNullOrEmpty(pass) && pass.StartsWith("enc:"))
            {
                try
                {
                    pass = Skua.Core.Utils.CryptoUtils.Decrypt(pass);
                }
                catch { }
            }
            string srv = !string.IsNullOrEmpty(server) ? server : (settings.Get("LastServer", "Twilly") ?? "Twilly");

            string[] args = { "-u", username, "-p", pass, "-s", srv };
            AddNewInstance(args, onCompleted);
        });
    }

    public void LaunchGroup(string groupName)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ISettingsService settings = Ioc.Default.GetRequiredService<ISettingsService>();
            settings.ReloadSettings();
            List<GroupData> groups = settings.Get<List<GroupData>>("AccountGroups") ?? new List<GroupData>();
            GroupData? group = groups.FirstOrDefault(item =>
                string.Equals(item.Name, groupName, StringComparison.OrdinalIgnoreCase));
            if (group?.Accounts != null)
                LaunchAccountBatch(group.Accounts);
        });
    }

    public void StartAllScripts()
    {
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var info in _tabs.Values)
            {
                if (info.ChildHwnd != IntPtr.Zero)
                    PostMessage(info.ChildHwnd, (uint)WM_SKUA_START_SCRIPT, IntPtr.Zero, IntPtr.Zero);
            }
        });
    }

    public void StopAllScripts()
    {
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var info in _tabs.Values)
            {
                if (info.ChildHwnd != IntPtr.Zero)
                    PostMessage(info.ChildHwnd, (uint)WM_SKUA_STOP_SCRIPT, IntPtr.Zero, IntPtr.Zero);
            }
        });
    }

    public void HeadlessAll(bool enabled)
    {
        Dispatcher.UIThread.Post(() =>
        {
            // Forward option 2 (Headless) with value
            foreach (var info in _tabs.Values)
            {
                if (info.ChildHwnd != IntPtr.Zero)
                    PostMessage(info.ChildHwnd, (uint)WM_SKUA_SET_OPTION, new IntPtr(2), new IntPtr(enabled ? 1 : 0));
            }
        });
    }

    public void ReloginAll()
    {
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var info in _tabs.Values)
            {
                if (info.ChildHwnd != IntPtr.Zero)
                    PostMessage(info.ChildHwnd, (uint)WM_SKUA_LOGIN, new IntPtr(1), IntPtr.Zero);
            }
        });
    }

    // A queued script's options profile: null = its own queue options, "default" or a profile's storage.
    private static string? ReadOptionsProfile(System.Text.Json.JsonElement item) =>
        (item.TryGetProperty("OptionsProfile", out var prop) || item.TryGetProperty("optionsProfile", out prop))
        && prop.ValueKind == System.Text.Json.JsonValueKind.String
            ? prop.GetString()
            : null;

    public void BroadcastArmyScheduler(string playlistJson)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(playlistJson) && playlistJson.Trim().StartsWith("["))
            {
                var normalizedList = new List<ScriptSchedulerViewModel.SavedScriptItem>();
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(playlistJson);
                    if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        foreach (var el in doc.RootElement.EnumerateArray())
                        {
                            string sPath = string.Empty;
                            string sName = string.Empty;
                            string? sProfile = null;
                            if (el.ValueKind == System.Text.Json.JsonValueKind.String)
                            {
                                sPath = el.GetString() ?? string.Empty;
                            }
                            else if (el.ValueKind == System.Text.Json.JsonValueKind.Object)
                            {
                                if (el.TryGetProperty("Path", out var pProp) || el.TryGetProperty("path", out pProp))
                                    sPath = pProp.GetString() ?? string.Empty;
                                if (el.TryGetProperty("Name", out var nProp) || el.TryGetProperty("name", out nProp))
                                    sName = nProp.GetString() ?? string.Empty;
                                sProfile = ReadOptionsProfile(el);
                            }

                            if (!string.IsNullOrWhiteSpace(sPath))
                            {
                                if (string.IsNullOrWhiteSpace(sName))
                                    sName = System.IO.Path.GetFileName(sPath);
                                normalizedList.Add(new ScriptSchedulerViewModel.SavedScriptItem
                                {
                                    Path = sPath,
                                    Name = sName,
                                    Id = Guid.NewGuid(),
                                    OptionsProfile = sProfile
                                });
                            }
                        }
                    }
                }
                catch { }

                string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "skua_global_playlist.json");
                if (normalizedList.Count > 0)
                {
                    System.IO.File.WriteAllText(tempFile, System.Text.Json.JsonSerializer.Serialize(normalizedList));
                }
                else
                {
                    System.IO.File.WriteAllText(tempFile, playlistJson);
                }
            }
            foreach (var info in _tabs.Values)
                if (info.ChildHwnd != IntPtr.Zero)
                    PostMessage(info.ChildHwnd, WM_SKUA_ARMY_SCHEDULER, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
    }

    public void StopArmyScheduler()
    {
        try
        {
            foreach (var info in _tabs.Values)
                if (info.ChildHwnd != IntPtr.Zero)
                    PostMessage(info.ChildHwnd, WM_SKUA_ARMY_SCHEDULER_STOP, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
    }

    public List<object> GetTabsInfoList()
    {
        try
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                return Dispatcher.UIThread.Invoke(() => GetTabsInfoList());
            }

            var list = new List<object>();
            int activePid = GetActiveChildPid();
            string dir = Path.Combine(Path.GetTempPath(), "VibeSkuaTabs");

            int tabIndex = 1;
            foreach (var kvp in _tabs)
            {
                if (kvp.Value?.Process == null || kvp.Value.Process.HasExited)
                    continue;

                int pid = kvp.Value.Process.Id;
                string tabTitle = GetTabTitle(kvp.Key);
                string username = !string.IsNullOrWhiteSpace(tabTitle) ? tabTitle : $"Skua {tabIndex}";
                try
                {
                    string userFile = Path.Combine(dir, $"{pid}.txt");
                    if (File.Exists(userFile))
                    {
                        string u = File.ReadAllText(userFile).Trim();
                        if (!string.IsNullOrWhiteSpace(u) && !u.StartsWith("Tab ", StringComparison.OrdinalIgnoreCase))
                            username = u;
                    }
                }
                catch { }
                tabIndex++;

                string map = "";
                string cell = "";
                string pad = "";
                string server = "";
                int hp = 0;
                int maxHp = 0;
                int mp = 0;
                int maxMp = 0;
                bool isScriptRunning = false;
                string scriptName = "";

                string locFile = Path.Combine(dir, $"{pid}.location.json");
                if (File.Exists(locFile))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(locFile));
                        var root = doc.RootElement;
                        if (root.TryGetProperty("Map", out var mpProp)) map = mpProp.GetString() ?? "";
                        if (root.TryGetProperty("Cell", out var clProp)) cell = clProp.GetString() ?? "";
                        if (root.TryGetProperty("Pad", out var pdProp)) pad = pdProp.GetString() ?? "";
                        if (root.TryGetProperty("Server", out var svProp)) server = svProp.GetString() ?? "";
                        if (root.TryGetProperty("Hp", out var hProp)) hp = hProp.GetInt32();
                        if (root.TryGetProperty("MaxHp", out var mhProp)) maxHp = mhProp.GetInt32();
                        if (root.TryGetProperty("Mp", out var mProp)) mp = mProp.GetInt32();
                        if (root.TryGetProperty("MaxMp", out var mmProp)) maxMp = mmProp.GetInt32();
                        if (root.TryGetProperty("ScriptRunning", out var srProp)) isScriptRunning = srProp.GetBoolean();
                        if (root.TryGetProperty("ScriptName", out var snProp)) scriptName = snProp.GetString() ?? "";
                    }
                    catch { }
                }

                list.Add(new
                {
                    pid = pid,
                    username = username,
                    is_active = (pid == activePid),
                    map = map,
                    cell = cell,
                    pad = pad,
                    server = server,
                    hp = hp,
                    max_hp = maxHp,
                    mp = mp,
                    max_mp = maxMp,
                    script_running = isScriptRunning,
                    script_name = scriptName
                });
            }
            return list;
        }
        catch
        {
            return new List<object>();
        }
    }

    #endregion Remote Control Gateway Helpers

    #endregion Tab Management
}