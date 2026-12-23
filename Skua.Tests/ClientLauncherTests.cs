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
    public void Only_clients_get_the_small_process_settings()
    {
        ProcessStartInfo client = ClientLauncher.CreateClientStart(out _);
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
}
