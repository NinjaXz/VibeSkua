using System.Diagnostics;
using Skua.Core;

namespace Skua.Tests;

public sealed class ClientLauncherTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("skua-runtime").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData("10.0.11", "10.0.11", true)]
    [InlineData("10.0.0", "10.0.3", true)]
    [InlineData("10.0.11", "8.0.14", false)]
    [InlineData("10.0.11", null, false)]
    [InlineData("11.0.0", "11.0.0", false)]
    [InlineData("10.0.0-rc.1", "10.0.0-rc.1", false)]
    public void A_32_bit_client_needs_the_core_and_desktop_runtimes(string core, string? desktop, bool expected)
    {
        File.WriteAllText(Path.Combine(_root, "dotnet.exe"), "");
        Directory.CreateDirectory(Path.Combine(_root, "shared", "Microsoft.NETCore.App", core));
        if (desktop is not null)
            Directory.CreateDirectory(Path.Combine(_root, "shared", "Microsoft.WindowsDesktop.App", desktop));

        Assert.Equal(expected, ClientLauncher.HasRuntime(_root, new Version(10, 0, 5)));
    }

    [Fact]
    public void An_empty_folder_is_not_a_runtime()
        => Assert.False(ClientLauncher.HasRuntime(_root, new Version(10, 0)));

    // Review of PR #81: 64-bit clients and windows drawn by the graphics card stay the default; the other ways are opt-in.
    [Fact]
    public void Running_clients_as_32_bit_and_drawing_windows_with_the_processor_are_off_by_default()
    {
        Skua.Core.Models.SharedSettings settings = new();
        Assert.False(settings.ClientsAs32Bit);
        Assert.False(settings.DrawWindowsWithProcessor);
    }

    [Fact]
    public void Without_the_32_bit_program_clients_use_the_64_bit_one()
    {
        ProcessStartInfo client = ClientLauncher.CreateClientStart(out bool is32Bit);

        Assert.False(is32Bit);
        Assert.Equal(ClientLauncher.MainExecutable, client.FileName);
        Assert.False(client.Environment.ContainsKey("DOTNET_ROOT_X86"));
    }

    [Fact]
    public void Only_32_bit_clients_get_the_small_process_settings()
    {
        // Review of #89: with the options off a client starts with the same .NET settings as before.
        ProcessStartInfo client64 = ClientLauncher.CreateClientStart(is32Bit: false);
        foreach (string name in new[] { "DOTNET_GCgen0size", "DOTNET_gcConcurrent", "DOTNET_GCConserveMemory", "DOTNET_ThreadPool_UnfairSemaphoreSpinLimit", "VIBESKUA_ADDED_RUNTIME_SETTINGS" })
            Assert.False(client64.Environment.ContainsKey(name), name);

        ProcessStartInfo client = ClientLauncher.CreateClientStart(is32Bit: true);
        Assert.Equal("7", client.Environment["DOTNET_GCConserveMemory"]);
        Assert.Contains("DOTNET_GCConserveMemory", client.Environment["VIBESKUA_ADDED_RUNTIME_SETTINGS"]);

        // A client hands its own environment to what it starts
        Environment.SetEnvironmentVariable("DOTNET_GCConserveMemory", "7");
        Environment.SetEnvironmentVariable("VIBESKUA_ADDED_RUNTIME_SETTINGS", "DOTNET_GCConserveMemory");
        try
        {
            ProcessStartInfo window = ClientLauncher.CreateWindowStart();
            Assert.False(window.Environment.ContainsKey("DOTNET_GCConserveMemory"));
            Assert.False(window.Environment.ContainsKey("VIBESKUA_ADDED_RUNTIME_SETTINGS"));
            Assert.False(ClientLauncher.CreateClientStart(is32Bit: false).Environment.ContainsKey("DOTNET_GCConserveMemory"));

            // The same value set by the user, not by the launcher, stays
            Environment.SetEnvironmentVariable("VIBESKUA_ADDED_RUNTIME_SETTINGS", null);
            Assert.Equal("7", ClientLauncher.CreateWindowStart().Environment["DOTNET_GCConserveMemory"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_GCConserveMemory", null);
            Environment.SetEnvironmentVariable("VIBESKUA_ADDED_RUNTIME_SETTINGS", null);
        }
    }

    // #88 and #89 together: the compiler helper is started by a client, so it inherits the client settings.
    [Fact]
    public void The_compiler_helper_does_not_get_the_client_settings_but_keeps_the_user_ones_and_the_32_bit_runtime()
    {
        Environment.SetEnvironmentVariable("DOTNET_GCgen0size", "300000");
        Environment.SetEnvironmentVariable("DOTNET_gcConcurrent", "0");
        Environment.SetEnvironmentVariable("VIBESKUA_ADDED_RUNTIME_SETTINGS", "DOTNET_GCgen0size");
        Environment.SetEnvironmentVariable("DOTNET_ROOT_X86", @"C:\Program Files (x86)\dotnet");
        try
        {
            ProcessStartInfo helper = CompilerWorker.CreateHelperStart(ClientLauncher.MainExecutable);
            Assert.False(helper.Environment.ContainsKey("DOTNET_GCgen0size"));
            Assert.False(helper.Environment.ContainsKey("VIBESKUA_ADDED_RUNTIME_SETTINGS"));
            Assert.Equal("0", helper.Environment["DOTNET_gcConcurrent"]); // set by the user, not by the launcher
            Assert.Equal(@"C:\Program Files (x86)\dotnet", helper.Environment["DOTNET_ROOT_X86"]);
            Assert.Equal(CompilerWorker.Argument, helper.Arguments);
        }
        finally
        {
            foreach (string name in new[] { "DOTNET_GCgen0size", "DOTNET_gcConcurrent", "VIBESKUA_ADDED_RUNTIME_SETTINGS", "DOTNET_ROOT_X86" })
                Environment.SetEnvironmentVariable(name, null);
        }
    }

    // Re-review of #89: anything missing for 32-bit picks the existing 64-bit program, and the option stays opt-in.
    [Theory]
    [InlineData(false, false, false, true, true, true, false)] // option off (the default)
    [InlineData(true, true, false, true, true, true, false)]   // VIBESKUA_CLIENT_64BIT=1
    [InlineData(true, false, true, true, true, true, false)]   // a 32-bit client already failed to start
    [InlineData(true, false, false, false, true, true, false)] // no x86\VibeSkua.exe
    [InlineData(true, false, false, true, false, true, false)] // no x86 .NET 10 desktop runtime
    [InlineData(true, false, false, true, true, false, false)] // no 32-bit Flash player
    [InlineData(true, false, false, true, true, true, true)]
    public void A_client_runs_as_32_bit_only_when_nothing_is_missing(bool optionOn, bool force64, bool failed, bool program, bool runtime, bool flash, bool expected)
        => Assert.Equal(expected, ClientLauncher.Choose32Bit(optionOn, force64, failed, () => program, () => runtime, () => flash));

    [Fact]
    public void With_the_option_off_the_32_bit_prerequisites_are_not_even_checked()
    {
        int checks = 0;
        Assert.False(ClientLauncher.Choose32Bit(false, false, false, () => ++checks > 0, () => ++checks > 0, () => ++checks > 0));
        Assert.Equal(0, checks);
    }

    [Fact]
    public void A_32_bit_Flash_entry_counts_only_when_its_file_is_there()
    {
        string ocx = Path.Combine(_root, "Flash32.ocx");
        Assert.False(ClientLauncher.IsFlashServerFile(null));
        Assert.False(ClientLauncher.IsFlashServerFile(""));
        Assert.False(ClientLauncher.IsFlashServerFile(ocx)); // left behind by an uninstall
        File.WriteAllText(ocx, "");
        Assert.True(ClientLauncher.IsFlashServerFile(ocx));
        Assert.True(ClientLauncher.IsFlashServerFile($"\"{ocx}\" "));
        Assert.False(ClientLauncher.IsFlashServerFile(42));
    }

    [Fact]
    public void An_unreadable_runtime_folder_counts_as_missing_instead_of_failing_the_launch()
    {
        File.WriteAllText(Path.Combine(_root, "dotnet.exe"), "");
        string core = Path.Combine(_root, "shared", "Microsoft.NETCore.App");
        Directory.CreateDirectory(Path.Combine(core, "10.0.11"));
        Directory.CreateDirectory(Path.Combine(_root, "shared", "Microsoft.WindowsDesktop.App", "10.0.11"));
        Assert.True(ClientLauncher.HasRuntime(_root, new Version(10, 0)));

        string user = Environment.UserName;
        RunIcacls($"\"{core}\" /deny \"{user}:(RD)\"");
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => Directory.EnumerateDirectories(core).ToList());
            Assert.False(ClientLauncher.HasRuntime(_root, new Version(10, 0)));
        }
        finally
        {
            RunIcacls($"\"{core}\" /remove:d \"{user}\"");
        }
    }

    private static void RunIcacls(string arguments)
    {
        using Process icacls = Process.Start(new ProcessStartInfo("icacls.exe", arguments) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        icacls.StandardOutput.ReadToEnd();
        Assert.True(icacls.WaitForExit(10000));
        Assert.Equal(0, icacls.ExitCode);
    }
}
