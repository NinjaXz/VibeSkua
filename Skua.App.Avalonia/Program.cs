using Avalonia;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Velopack;

using Skua.Core.Models;

namespace Skua.App.Avalonia;

internal static class Program
{
    private static string? _embeddedLifecycleLogPath;

    // One taskbar group for every client window: the 64-bit host and the 32-bit clients run from
    // different .exe files, and without an explicit ID Windows groups taskbar buttons per .exe.
    // The Manager keeps its own group (it sets no ID).
    internal const string TaskbarAppId = "VibeSkua";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [STAThread]
    public static void Main(string[] args)
    {
        if (OperatingSystem.IsWindows())
        {
            try { SetCurrentProcessExplicitAppUserModelID(TaskbarAppId); } catch { }
        }

        if (args.Any(argument => string.Equals(argument, "--embed", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                string directory = Path.Combine(Path.GetTempPath(), "VibeSkuaTabs");
                Directory.CreateDirectory(directory);
                _embeddedLifecycleLogPath = Path.Combine(directory, $"{Environment.ProcessId}.lifecycle.log");
                LogEmbeddedProcessEvent("Program.Main");
                AppDomain.CurrentDomain.ProcessExit += (_, _) => LogEmbeddedProcessEvent("ProcessExit");
                AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
                    LogEmbeddedProcessEvent($"UnhandledException (IsTerminating={eventArgs.IsTerminating}): {eventArgs.ExceptionObject}");
            }
            catch (Exception exception)
            {
                System.Diagnostics.Trace.WriteLine($"Embedded startup logging failed: {exception}");
            }
        }

        InitializeAssemblyResolvers();
        if (args is [CompilerWorkerArgument])
        {
            RunCompilerWorker();
            return;
        }
        PreloadOwnNativeLibraries();
        RunApp(args);
    }

    // Repeated here because reading it from Skua.Core would need the resolvers before they are set.
    private const string CompilerWorkerArgument = "--compile-worker";

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunCompilerWorker()
    {
        Skua.Core.CompilerWorker.RunServer(Console.OpenStandardInput(), Console.OpenStandardOutput());
    }

    private static void LogEmbeddedProcessEvent(string eventName)
    {
        if (_embeddedLifecycleLogPath is null)
            return;

        try
        {
            File.AppendAllText(
                _embeddedLifecycleLogPath,
                $"{DateTimeOffset.UtcNow:O} | PID={Environment.ProcessId} | {eventName}{Environment.NewLine}");
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"Embedded process logging failed: {exception}");
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool SetDllDirectory(string lpPathName);

    private static void InitializeAssemblyResolvers()
    {
        string assembliesDir = Path.Combine(AppContext.BaseDirectory, "Assemblies");
        HashSet<string>? assembliesSet = null;
        if (Directory.Exists(assembliesDir))
        {
            try
            {
                SetDllDirectory(assembliesDir);
                assembliesSet = new HashSet<string>(
                    Directory.EnumerateFiles(assembliesDir, "*.dll").Select(Path.GetFileName)!,
                    StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
            }
        }

        string arch = Environment.Is64BitProcess ? "win-x64" : "win-x86";
        string runtimeNativeDir = Path.Combine(AppContext.BaseDirectory, "Assemblies", "runtimes", arch, "native");
        HashSet<string>? runtimeNativeSet = null;
        if (Directory.Exists(runtimeNativeDir))
        {
            try
            {
                runtimeNativeSet = new HashSet<string>(
                    Directory.EnumerateFiles(runtimeNativeDir, "*.dll").Select(Path.GetFileName)!,
                    StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
            }
        }

        AssemblyLoadContext.Default.Resolving += (context, assemblyName) =>
        {
            if (assemblyName.Name == null || assemblyName.Name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
                return null;

            string fileName = $"{assemblyName.Name}.dll";
            if (assembliesSet != null && assembliesSet.Contains(fileName))
            {
                return context.LoadFromAssemblyPath(Path.Combine(assembliesDir, fileName));
            }

            string rootPath = Path.Combine(AppContext.BaseDirectory, fileName);
            if (File.Exists(rootPath))
                return context.LoadFromAssemblyPath(rootPath);

            return null;
        };

        AssemblyLoadContext.Default.ResolvingUnmanagedDll += (assembly, unmanagedDllName) =>
        {
            string fileName = unmanagedDllName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? unmanagedDllName
                : $"{unmanagedDllName}.dll";

            if (assembliesSet != null && assembliesSet.Contains(fileName))
                return NativeLibrary.Load(Path.Combine(assembliesDir, fileName));

            if (runtimeNativeSet != null && runtimeNativeSet.Contains(fileName))
                return NativeLibrary.Load(Path.Combine(runtimeNativeDir, fileName));

            return IntPtr.Zero;
        };

        AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
        {
            if (args.Name.Contains(".resources"))
                return null;

            Assembly? existing = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.FullName == args.Name);
            if (existing != null)
                return existing;

            string assemblyName = new AssemblyName(args.Name).Name + ".dll";
            if (assembliesSet != null && assembliesSet.Contains(assemblyName))
            {
                return Assembly.LoadFrom(Path.Combine(assembliesDir, assemblyName));
            }

            string rootPath = Path.Combine(AppContext.BaseDirectory, assemblyName);
            if (File.Exists(rootPath))
                return Assembly.LoadFrom(rootPath);

            return null;
        };
    }

    /// <summary>
    /// Loads the app's own native libraries by full path before anything asks for them by name: Windows then gives that
    /// copy to every later request by name instead of searching. Git for Windows puts older 32-bit copies of all three
    /// on PATH, which a 32-bit client found first and failed to start with ("libSkiaSharp 88.1 is incompatible"); a
    /// 64-bit process skips them only because they are 32-bit. ANGLE is used only when the graphics card draws the
    /// windows, so it is not loaded otherwise. Separate from <see cref="InitializeAssemblyResolvers"/>: it uses
    /// Skua.Shared.Avalonia, which only the resolvers find.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PreloadOwnNativeLibraries()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "Assemblies", "runtimes", Environment.Is64BitProcess ? "win-x64" : "win-x86", "native");
        List<string> names = ["libSkiaSharp.dll", "libHarfBuzzSharp.dll"];
        if (Skua.Shared.Avalonia.Utils.UiRendering.UseGpu)
            names.Add("av_libglesv2.dll");
        foreach (string name in names)
        {
            string path = Path.Combine(directory, name);
            if (File.Exists(path) && !NativeLibrary.TryLoad(path, out _))
                System.Diagnostics.Trace.WriteLine($"Could not load {path}.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunApp(string[] args)
    {
        try
        {
            ClientFileSources.EnsureInitialized();
            // The 64-bit program in the app folder; a 32-bit client runs the same files from x86\ and finds it here too.
            Skua.Core.CompilerWorker.ExecutablePath = Path.Combine(AppContext.BaseDirectory, "VibeSkua.exe");
            System.Threading.Tasks.Task.Run(() => Skua.App.Avalonia.Flash.FlashUtil.PreloadSwf());
            VelopackApp.Build().Run();
            if (Skua.Shared.Avalonia.Utils.AppShortcutHelper.IsInstalled())
            {
                Skua.Shared.Avalonia.Utils.AppShortcutHelper.CreateOrUpdateShortcuts(createIfMissing: false);
            }
            Environment.CurrentDirectory = AppContext.BaseDirectory;
            Skua.Core.Utils.MemoryUtils.KeepReleasingUnusedPages();
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "crash_program.txt"), ex.ToString());
        }
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        AppBuilder builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new Win32PlatformOptions
            {
                RenderingMode = Skua.Shared.Avalonia.Utils.UiRendering.UseGpu
                    ? [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software]
                    : [Win32RenderingMode.Software],
                CompositionMode = Skua.Shared.Avalonia.Utils.UiRendering.UseGpu
                    ? [Win32CompositionMode.WinUIComposition, Win32CompositionMode.RedirectionSurface]
                    : [Win32CompositionMode.RedirectionSurface]
            });
#if DEBUG
        builder = builder.WithDeveloperTools();
#endif
        return builder.LogToTrace();
    }
}
