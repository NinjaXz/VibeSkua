using System.Runtime.InteropServices;

namespace Skua.Tests;

// Sourcery on #87, and the maintainers' re-review: is the hotkey forwarding's buffer (freed right after
// SendMessageTimeout returns) still read by a receiver that was too slow to answer in time? Windows copies the data
// of a cross-process WM_COPYDATA into the receiver when the message is sent, so it must not be. This shows it with the
// same structure, flags and timeout pattern as HotKeys.ExecuteOrForward, against a receiver in another process.
public class CopyDataTests
{
    private const uint WM_COPYDATA = 0x004A, SMTO_ABORTIFHUNG = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    internal struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, ref COPYDATASTRUCT lParam, uint flags, uint timeout, out IntPtr result);

    [Fact]
    public void A_receiver_slower_than_the_timeout_still_reads_what_was_sent_after_the_buffer_is_freed()
    {
        using System.Diagnostics.Process receiver = ChildProcess.Start(CopyDataReceiver.Argument, "3000");
        try
        {
            IntPtr hwnd = new(long.Parse(receiver.StandardOutput.ReadLine()!));
            const string action = "ArmyLogoutAll";

            COPYDATASTRUCT cds = new() { dwData = 0x484B, cbData = (action.Length + 1) * 2, lpData = Marshal.StringToHGlobalUni(action) };
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            IntPtr sent = SendMessageTimeout(hwnd, WM_COPYDATA, IntPtr.Zero, ref cds, SMTO_ABORTIFHUNG, 500, out _);
            watch.Stop();
            // Gave up before the receiver answered, as with a busy client.
            Assert.Equal(IntPtr.Zero, sent);
            Assert.InRange(watch.ElapsedMilliseconds, 400, 2500);

            // Overwrite, then free, the sender's buffer while the receiver is still sleeping in its handler.
            Marshal.Copy(new byte[cds.cbData], 0, cds.lpData, cds.cbData);
            Marshal.FreeHGlobal(cds.lpData);

            Assert.True(receiver.WaitForExit(15000));
            Assert.Equal($"received:{action}", receiver.StandardOutput.ReadToEnd().Trim());
        }
        finally
        {
            if (!receiver.HasExited)
                receiver.Kill();
        }
    }
}

/// <summary>A window in another process that takes <c>delay</c> ms over a WM_COPYDATA before reading it.</summary>
internal static class CopyDataReceiver
{
    public const string Argument = "copydata-receiver";
    private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public WndProc lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public int x, y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassW(ref WNDCLASS c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);

    private static WndProc? _proc; // kept alive while the window exists

    public static int Run(int delayMs)
    {
        _proc = (hWnd, msg, wParam, lParam) =>
        {
            if (msg == 0x004A)
            {
                Thread.Sleep(delayMs);
                CopyDataTests.COPYDATASTRUCT cds = Marshal.PtrToStructure<CopyDataTests.COPYDATASTRUCT>(lParam);
                Console.Out.WriteLine($"received:{Marshal.PtrToStringUni(cds.lpData)}");
                Console.Out.Flush();
                PostQuitMessage(0);
                return new IntPtr(1);
            }
            return DefWindowProcW(hWnd, msg, wParam, lParam);
        };
        WNDCLASS c = new() { lpfnWndProc = _proc, lpszClassName = "SkuaCopyDataTest" + Environment.ProcessId };
        RegisterClassW(ref c);
        IntPtr hwnd = CreateWindowExW(0, c.lpszClassName, "copydata", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        Console.Out.WriteLine(hwnd.ToInt64());
        Console.Out.Flush();
        while (GetMessageW(out MSG m, IntPtr.Zero, 0, 0) > 0)
            DispatchMessageW(ref m);
        return 0;
    }
}
