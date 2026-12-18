using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Skua.Core.Utils;

public static class MemoryUtils
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, UIntPtr minimumWorkingSetSize, UIntPtr maximumWorkingSetSize);

    /// <summary>
    /// Takes the pages of this process out of its working set, without a garbage collection. Pages still in use
    /// come back by themselves.
    /// </summary>
    public static void ReleaseUnusedPages()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            SetProcessWorkingSetSize(GetCurrentProcess(), UIntPtr.MaxValue, UIntPtr.MaxValue);
    }

    private static Timer? _releaseTimer;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

    /// <summary>Percent of the machine's physical memory in use (0-100), or -1 when unknown.</summary>
    public static int SystemMemoryLoad()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return -1;
        MemoryStatusEx status = new() { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status) ? (int)status.MemoryLoad : -1;
    }

    /// <summary>
    /// From this much physical memory in use, released pages are worth it. Below it (a PC with plenty of free RAM)
    /// releasing only makes the pages fault back in right after, which costs CPU and gains nothing.
    /// </summary>
    public const int ReleaseFromMemoryLoad = 50;

    /// <summary>
    /// Calls <see cref="ReleaseUnusedPages"/> about twice a minute until the process ends, while the machine's memory is
    /// filling up. A process keeps pages it used once (starting, loading, a map change), so this keeps its memory down to
    /// what it really touches.
    /// </summary>
    public static void KeepReleasingUnusedPages()
    {
        // Not all processes at the same moment
        TimeSpan interval = TimeSpan.FromSeconds(Random.Shared.Next(25, 35));
        _releaseTimer ??= new Timer(_ =>
        {
            int load = SystemMemoryLoad();
            if (load < 0 || load >= ReleaseFromMemoryLoad)
                ReleaseUnusedPages();
        }, null, interval, interval);
    }

    /// <summary>
    /// Forces a Garbage Collection pass and trims the process working set, 
    /// significantly reducing the memory footprint of COM objects like the Flash Player.
    /// </summary>
    public static void TrimWorkingSet()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: true);
                SetProcessWorkingSetSize(GetCurrentProcess(), UIntPtr.MaxValue, UIntPtr.MaxValue);
            }
        }
        catch 
        { 
            // Suppress errors if run on non-Windows platforms or insufficient privileges
        }
    }
}
