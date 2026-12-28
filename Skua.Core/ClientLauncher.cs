using Microsoft.Win32;
using Skua.Core.Models;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Skua.Core;

/// <summary>
/// Decides which program starts a window and which one starts the clients inside it.
/// </summary>
/// <remarks>
/// Clients run as 64-bit processes, as before. With the "Run Clients As 32-bit" option they run as 32-bit processes when
/// the PC can do it: the game, the Flash player and .NET need far less memory there. The 32-bit program only differs in
/// its launcher (Large Address Aware, so 4 GB of address space) and runs the same files as the 64-bit one. Windows keep
/// using the 64-bit program, and so do the clients when anything the 32-bit one needs is missing.
/// </remarks>
public static class ClientLauncher
{
    private const string MainAssembly = "VibeSkua.dll";
    private const string FlashClass = @"CLSID\{D27CDB6E-AE6D-11cf-96B8-444553540000}\InprocServer32";

    /// <summary>Set to 1 to always run the clients as 64-bit processes.</summary>
    private const string Force64BitVariable = "VIBESKUA_CLIENT_64BIT";
    private const string RuntimeRoot32Variable = "DOTNET_ROOT_X86";
    /// <summary>The settings below that the launcher added itself, so a value the user set is never removed.</summary>
    private const string AddedSettingsVariable = "VIBESKUA_ADDED_RUNTIME_SETTINGS";

    /// <summary>
    /// Garbage collector settings (hexadecimal) for the 32-bit clients: many small processes that should give memory
    /// back, instead of one large process that should be as fast as possible. 64-bit clients keep the .NET defaults.
    /// </summary>
    private static readonly KeyValuePair<string, string>[] _clientRuntimeSettings =
    [
        new("DOTNET_GCgen0size", "300000"),
        new("DOTNET_gcConcurrent", "0"),
        new("DOTNET_GCConserveMemory", "7"),
        // Idle thread pool threads spin before they sleep: ~2.5% of a core per client in a profile, for nothing here.
        new("DOTNET_ThreadPool_UnfairSemaphoreSpinLimit", "0")
    ];

    private static readonly Lazy<string?> _runtimeRoot32 = new(FindRuntimeRoot32);
    private static volatile bool _failed32Bit;

    /// <summary>The 64-bit program, also when this process is a 32-bit client.</summary>
    public static string MainExecutable
    {
        get
        {
            string current = Environment.ProcessPath ?? string.Empty;
            if (IsDotnetHost(current))
                return current;

            string main = Path.Combine(AppContext.BaseDirectory, "VibeSkua.exe");
            return File.Exists(main) ? main : current;
        }
    }

    private static string Executable32 => Path.Combine(AppContext.BaseDirectory, "x86", "VibeSkua.exe");

    /// <summary>Starts a window of its own.</summary>
    public static ProcessStartInfo CreateWindowStart()
    {
        ProcessStartInfo start = CreateStart(MainExecutable);
        RemoveClientSettings(start);
        return start;
    }

    /// <summary>Starts a client that lives inside a window.</summary>
    /// <param name="is32Bit">Whether the client runs as a 32-bit process.</param>
    public static ProcessStartInfo CreateClientStart(out bool is32Bit)
    {
        is32Bit = CanRun32Bit();
        return CreateClientStart(is32Bit);
    }

    /// <summary>Starts a client that lives inside a window, as the given kind of process.</summary>
    public static ProcessStartInfo CreateClientStart(bool is32Bit)
    {
        ProcessStartInfo start = CreateStart(is32Bit ? Executable32 : MainExecutable);
        if (!is32Bit)
        {
            RemoveClientSettings(start);
            return start;
        }

        // A client starting a client hands on the list of what was added, as well as the settings
        HashSet<string> added = AddedSettings(start);
        foreach ((string name, string value) in _clientRuntimeSettings)
        {
            // A value the user chose wins
            if (!start.Environment.ContainsKey(name))
            {
                start.Environment[name] = value;
                added.Add(name);
            }
        }
        if (added.Count > 0)
            start.Environment[AddedSettingsVariable] = string.Join(',', added);

        start.Environment[RuntimeRoot32Variable] = _runtimeRoot32.Value;
        return start;
    }

    /// <summary>Keeps the clients from inheriting settings to a program that does not want them.</summary>
    internal static void RemoveClientSettings(ProcessStartInfo start)
    {
        HashSet<string> added = AddedSettings(start);
        foreach ((string name, string value) in _clientRuntimeSettings)
        {
            if (added.Contains(name) && start.Environment.TryGetValue(name, out string? current) && current == value)
                start.Environment.Remove(name);
        }
        start.Environment.Remove(AddedSettingsVariable);
    }

    private static HashSet<string> AddedSettings(ProcessStartInfo start)
    {
        start.Environment.TryGetValue(AddedSettingsVariable, out string? list);
        return new((list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A 32-bit client ended before it showed its window: use 64-bit clients until this window is closed.</summary>
    public static void Report32BitStartFailure()
    {
        // Reported by the window search and by the exit handler: say it once
        if (_failed32Bit)
            return;
        _failed32Bit = true;
        Trace.WriteLine("A 32-bit client did not start. The next clients run as 64-bit processes.");
    }

    private static bool CanRun32Bit()
    {
        return OperatingSystem.IsWindows()
            && Choose32Bit(SettingsFileReader.ReadBool("shared", "ClientsAs32Bit"), Environment.GetEnvironmentVariable(Force64BitVariable) == "1",
                _failed32Bit, () => Found(File.Exists(Executable32), "x86\\VibeSkua.exe"),
                () => Found(_runtimeRoot32.Value is not null, "the 32-bit .NET 10 Desktop Runtime"),
                () => Found(IsFlash32Registered(), "the 32-bit Flash player"));
    }

    private static int _missingLogged;

    // The option is on but something is missing: says so once, or the clients would silently run as 64-bit.
    private static bool Found(bool found, string what)
    {
        if (!found && Interlocked.Exchange(ref _missingLogged, 1) == 0)
            Trace.WriteLine($"Run Clients As 32-bit is on, but {what} was not found. Clients run as 64-bit processes.");
        return found;
    }

    /// <summary>
    /// Whether a client runs as 32-bit. Only when the option is on and nothing is missing: with no 32-bit program, no
    /// 32-bit .NET desktop runtime or no 32-bit Flash player, or after a 32-bit client failed to start, the client
    /// runs as the usual 64-bit process. The checks run in this order and stop at the first that fails.
    /// </summary>
    public static bool Choose32Bit(bool optionOn, bool force64Bit, bool failedBefore, Func<bool> program32Exists, Func<bool> runtime32Found,
        Func<bool> flash32Registered)
        => optionOn && !force64Bit && !failedBefore && program32Exists() && runtime32Found() && flash32Registered();

    private static string? FindRuntimeRoot32()
    {
        // Windows on Arm runs x86 programs too; the runtime and Flash checks still decide
        if (!OperatingSystem.IsWindows() || RuntimeInformation.OSArchitecture is not (Architecture.X64 or Architecture.Arm64))
            return null;

        List<string?> candidates = [Environment.GetEnvironmentVariable(RuntimeRoot32Variable)];
        try
        {
            using RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using RegistryKey? setup = machine.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x86");
            candidates.Add(setup?.GetValue("InstallLocation") as string);
        }
        catch (Exception e)
        {
            Trace.WriteLine($"Could not read the 32-bit .NET location: {e.Message}");
        }
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet"));

        return candidates.FirstOrDefault(root => !string.IsNullOrWhiteSpace(root) && HasRuntime(root, Environment.Version));
    }

    /// <summary>Whether a .NET installation can run the client, which needs the desktop runtime of the same major.minor version.</summary>
    public static bool HasRuntime(string root, Version needed)
    {
        if (!File.Exists(Path.Combine(root, "dotnet.exe")))
            return false;

        return HasFramework("Microsoft.NETCore.App") && HasFramework("Microsoft.WindowsDesktop.App");

        bool HasFramework(string name)
        {
            string directory = Path.Combine(root, "shared", name);
            try
            {
                return Directory.Exists(directory)
                    && Directory.EnumerateDirectories(directory).Any(path =>
                        Version.TryParse(Path.GetFileName(path), out Version? version)
                        && version.Major == needed.Major
                        && version.Minor == needed.Minor);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Unreadable counts as missing: the clients then run as 64-bit instead of failing to launch
                return false;
            }
        }
    }

    private static bool IsFlash32Registered()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            using RegistryKey classes = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Registry32);
            using RegistryKey? server = classes.OpenSubKey(FlashClass);
            return IsFlashServerFile(server?.GetValue(null));
        }
        catch (Exception e)
        {
            Trace.WriteLine($"Could not check the 32-bit Flash player: {e.Message}");
            return false;
        }
    }

    /// <summary>Whether the 32-bit Flash registration names a file that is there: a stale entry left by an uninstall is not.</summary>
    public static bool IsFlashServerFile(object? registeredPath)
        => registeredPath is string path && !string.IsNullOrWhiteSpace(path) && File.Exists(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));

    private static ProcessStartInfo CreateStart(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable))
            throw new InvalidOperationException("Could not locate the VibeSkua executable.");

        ProcessStartInfo start = new() { FileName = executable };
        if (IsDotnetHost(executable))
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, MainAssembly));
        return start;
    }

    private static bool IsDotnetHost(string path)
        => Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
}
