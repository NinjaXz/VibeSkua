using System.Diagnostics;
using System.Reflection.PortableExecutable;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Skua.Core;
using Skua.Core.Interfaces;
using Skua.Core.Models;
using Skua.Core.Options;
using Skua.Core.Plugins;

namespace Skua.Tests;

/// <summary>
/// Review of #89: plugins with 32-bit clients. The same <see cref="PluginManager"/> runs in a 64-bit and in a 32-bit
/// process (this test program started by the x86 dotnet), over the same plugins folder.
/// </summary>
public class PluginCompatibilityTests
{
    private static readonly string[] BuiltInPlugins =
    [
        @"Skua.Plugin.ButlerV5\bin\Release\net10.0\ButlerV5.dll",
        @"Skua.Plugin.Cosmetics\bin\Release\net10.0\Skua.Plugin.Cosmetics.dll",
        @"Skua.Plugin.DailyTracker\bin\Release\net10.0\Skua.Plugin.DailyTracker.dll",
        @"Skua.Plugin.Omniscope\bin\Release\net10.0\Skua.Plugin.Omniscope.dll"
    ];

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Skua.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Skua.sln not found above the test folder.");
    }

    // AnyCPU (IL only, not 32-bit required): the same file loads in 64-bit and in 32-bit clients.
    [Fact]
    public void The_built_in_plugins_are_built_for_any_processor()
    {
        foreach (string relative in BuiltInPlugins)
        {
            string path = Path.Combine(RepoRoot(), relative);
            Assert.True(File.Exists(path), $"Build the solution first: {path}");
            using PEReader pe = new(File.OpenRead(path));
            CorHeader cor = pe.PEHeaders.CorHeader!;
            Assert.Equal(Machine.I386, pe.PEHeaders.CoffHeader.Machine);
            Assert.True(cor.Flags.HasFlag(CorFlags.ILOnly), $"{relative} has native code");
            Assert.False(cor.Flags.HasFlag(CorFlags.Requires32Bit), $"{relative} is 32-bit only");
            Assert.False(cor.Flags.HasFlag(CorFlags.Prefers32Bit), $"{relative} prefers 32-bit");
        }
    }

    private const string GoodSource = """
        using System; using System.Collections.Generic; using Skua.Core.Interfaces;
        public class {0} : ISkuaPlugin
        {{
            public string Name => "{0}"; public string Author => "Tests"; public string Description => "";
            public List<IOption>? Options => null;
            public void Load(IServiceProvider provider, IPluginHelper helper) {{ {1} }}
            public void Unload() {{ }}
        }}
        """;

    private static void BuildPlugin(string folder, string name, Platform platform, string loadBody = "", string extra = "")
    {
        IEnumerable<MetadataReference> references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        string source = string.Format(GoodSource, name, loadBody) + extra;
        CSharpCompilation compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, platform: platform, nullableContextOptions: NullableContextOptions.Enable));
        var result = compilation.Emit(Path.Combine(folder, name + ".dll"));
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
    }

    private static string? Dotnet32()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet");
        return ClientLauncher.HasRuntime(root, Environment.Version) ? Path.Combine(root, "dotnet.exe") : null;
    }

    private sealed record HostResult(string Architecture, string[] Loaded, string[] Failed, int ExitCode);

    private static HostResult RunHost(string dataDir, bool as32Bit)
    {
        ProcessStartInfo info = as32Bit
            ? new(Dotnet32()!) { ArgumentList = { Path.Combine(AppContext.BaseDirectory, "Skua.Tests.dll"), PluginHost.Argument } }
            : new(Path.Combine(AppContext.BaseDirectory, "Skua.Tests.exe")) { ArgumentList = { PluginHost.Argument } };
        info.UseShellExecute = false;
        info.RedirectStandardOutput = true;
        info.CreateNoWindow = true;
        info.Environment[TestEnvironment.ParentDataDirVariable] = dataDir;
        using Process host = Process.Start(info)!;
        string output = host.StandardOutput.ReadToEnd();
        Assert.True(host.WaitForExit(60000));
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string Value(string key) => lines.FirstOrDefault(l => l.StartsWith(key))?[key.Length..] ?? string.Empty;
        return new(Value("arch="), lines.Where(l => l.StartsWith("loaded=")).Select(l => l[7..]).Order().ToArray(),
            lines.Where(l => l.StartsWith("failed=")).Select(l => l[7..]).Order().ToArray(), host.ExitCode);
    }

    [Fact]
    public void An_incompatible_plugin_fails_alone_and_discovery_is_the_same_in_64_and_32_bit_clients()
    {
        if (Dotnet32() is null)
            return; // the 32-bit .NET desktop runtime is not installed: there are no 32-bit clients to compare
        string dataDir = Path.Combine(TestEnvironment.Root, "plugin-compat");
        TestEnvironment.RequireInsideRoot(dataDir);
        if (Directory.Exists(dataDir))
            Directory.Delete(dataDir, true);
        string plugins = Path.Combine(dataDir, "plugins");
        Directory.CreateDirectory(plugins);

        BuildPlugin(plugins, "A_Good", Platform.AnyCpu);
        BuildPlugin(plugins, "B_X64Only", Platform.X64);
        BuildPlugin(plugins, "C_X86Only", Platform.X86);
        BuildPlugin(plugins, "D_ThrowsOnLoad", Platform.AnyCpu, "throw new InvalidOperationException(\"broken\");");
        BuildPlugin(plugins, "E_MissingNative", Platform.AnyCpu, "Native.Missing();",
            "static class Native { [System.Runtime.InteropServices.DllImport(\"vibeskua_x64_only_native.dll\")] public static extern void Missing(); }");
        File.WriteAllBytes(Path.Combine(plugins, "F_NotDotNet.dll"), [0x4D, 0x5A, 1, 2, 3, 4]);
        BuildPlugin(plugins, "G_GoodAfterTheBadOnes", Platform.AnyCpu);

        HostResult x64 = RunHost(dataDir, as32Bit: false);
        HostResult x86 = RunHost(dataDir, as32Bit: true);

        Assert.Equal(("x64", 0), (x64.Architecture, x64.ExitCode));
        Assert.Equal(("x86", 0), (x86.Architecture, x86.ExitCode));
        Assert.Equal(["A_Good", "B_X64Only", "G_GoodAfterTheBadOnes"], x64.Loaded);
        Assert.Equal(["A_Good", "C_X86Only", "G_GoodAfterTheBadOnes"], x86.Loaded);
        // An x64-only plugin needs 64-bit clients (and an x86-only one 32-bit clients); every other result is the same
        // .NET refuses an assembly built for the other processor with a FileLoadException
        Assert.Contains("B_X64Only.dll: FileLoadException", x86.Failed);
        Assert.Contains("C_X86Only.dll: FileLoadException", x64.Failed);
        Assert.Equal(x64.Failed.Where(f => !f.StartsWith("C_")), x86.Failed.Where(f => !f.StartsWith("B_")));
        Assert.Equal(["D_ThrowsOnLoad.dll", "E_MissingNative.dll", "F_NotDotNet.dll"],
            x64.Failed.Select(f => f[..f.IndexOf(':')]).Where(f => !f.StartsWith("C_")));
    }
}

/// <summary>A client's plugin loading without the game: run as a child process, 64-bit or 32-bit.</summary>
internal static class PluginHost
{
    public const string Argument = "plugin-host";

    public static int Run()
    {
        ServiceCollection services = new();
        services.AddSingleton(Stub.Of<IDialogService>());
        services.AddTransient<IOptionContainer, OptionContainer>();
        services.AddSingleton(Stub.Of<IPluginHelper>());
        Ioc.Default.ConfigureServices(services.BuildServiceProvider());

        Console.WriteLine($"arch={(Environment.Is64BitProcess ? "x64" : "x86")}");
        PluginManager manager = new();
        foreach (string file in Directory.GetFiles(ClientFileSources.SkuaPluginsDIR, "*.dll").Order())
        {
            Exception? error = manager.Load(file);
            if (error is not null)
            {
                Exception root = error.GetBaseException();
                Console.WriteLine($"failed={Path.GetFileName(file)}: {root.GetType().Name}");
            }
        }
        foreach (IPluginContainer container in manager.Containers)
            Console.WriteLine($"loaded={container.Plugin.Name}");
        return 0;
    }
}
