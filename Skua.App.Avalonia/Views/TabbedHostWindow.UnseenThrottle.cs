using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.DependencyInjection;
using Skua.Core.Interfaces;
using Skua.Core.Models;

namespace Skua.App.Avalonia.Views;

// Option "Slow Down Unseen Clients" (ThrottleUnseenClients, off by default). A visible client draws the game at the
// account's own frame rate, ~50-60% of a core in Grid View; a throttled one (2 fps, LOW, like a background tab) ~20%.
// When this host window is minimized or fully covered by other windows nobody sees its clients, so with the option on
// they are throttled until the window can be seen again. Clients the user can see are never touched.
public partial class TabbedHostWindow
{
    private bool _unseenThrottled;
    private int _unseenChecks;
    private bool _throttleUnseenEnabled;
    private DateTime _settingsWriteTime;
    private DispatcherTimer? _unseenTimer;

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(UnseenPoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct UnseenPoint
    {
        public int X;
        public int Y;
    }

    private void StartUnseenWatch()
    {
        _unseenTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _unseenTimer.Tick += (_, _) => CheckUnseen();
        _unseenTimer.Start();
    }

    private void CheckUnseen()
    {
        if (_isClosing)
        {
            _unseenTimer?.Stop();
            return;
        }

        try
        {
            RefreshThrottleUnseenSetting();
            bool unseen = _throttleUnseenEnabled && _tabs.Count > 0 && IsHostUnseen();
            // Two checks in a row (~4 s) before throttling: a window dragged over this one or a popup is not enough.
            _unseenChecks = unseen ? _unseenChecks + 1 : 0;
            bool throttle = _unseenChecks >= 2;
            if (throttle == _unseenThrottled)
                return;

            _unseenThrottled = throttle;
            if (throttle)
            {
                foreach (TabInfo info in _tabs.Values)
                {
                    if (info.ChildHwnd != IntPtr.Zero)
                        SetThrottled(info, true);
                }
            }
            else
            {
                // Seen again: lay out as on any change, which gives the visible clients their own settings back.
                _lastActiveHwnd = IntPtr.Zero;
                ScheduleReposition();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Unseen clients check failed: {ex.Message}");
        }
    }

    // The option is changed in a client's Application Options, another process: reload only when the file changed.
    private void RefreshThrottleUnseenSetting()
    {
        DateTime written;
        try { written = File.GetLastWriteTimeUtc(ClientFileSources.SkuaSettingsDIR); }
        catch { return; }
        if (written == _settingsWriteTime)
            return;
        _settingsWriteTime = written;
        ISettingsService? settings = Ioc.Default.GetService<ISettingsService>();
        if (settings is null)
            return;
        settings.TryReloadSettings();
        _throttleUnseenEnabled = settings.Get<bool>("ThrottleUnseenClients");
    }

    private bool IsHostUnseen()
    {
        if (WindowState == WindowState.Minimized || !IsVisible)
            return true;

        PixelPoint topLeft = HostContainer.PointToScreen(new Point(0, 0));
        PixelPoint bottomRight = HostContainer.PointToScreen(new Point(HostContainer.Bounds.Width, HostContainer.Bounds.Height));
        int w = bottomRight.X - topLeft.X, h = bottomRight.Y - topLeft.Y;
        if (w <= 4 || h <= 4)
            return false;

        int[] ours = _tabs.Values.Select(t => t.Process?.Id ?? 0).Append(Environment.ProcessId).ToArray();
        // 5 x 4 points over the game area: any of them on this window or one of its clients means it can be seen.
        for (int i = 1; i <= 5; i++)
        {
            for (int j = 1; j <= 4; j++)
            {
                UnseenPoint p = new() { X = topLeft.X + w * i / 6, Y = topLeft.Y + h * j / 5 };
                IntPtr hit = WindowFromPoint(p);
                if (hit == IntPtr.Zero)
                    continue;
                IntPtr root = GetAncestor(hit, 2 /* GA_ROOT */);
                GetWindowThreadProcessId(root != IntPtr.Zero ? root : hit, out uint pid);
                if (ours.Contains((int)pid))
                    return false;
            }
        }
        return true;
    }
}
