using Microsoft.Extensions.DependencyInjection;
using Skua.App.Avalonia.AppStartup;
using Skua.App.Avalonia.Services;
using Skua.Core.AppStartup;
using Skua.Core.Interfaces;
using Skua.Core.Scripts;

namespace Skua.Tests;

public class DependencyInjectionTests
{
    [Fact]
    public void The_apps_registrations_resolve_the_profile_resolver()
    {
        // As App.axaml.cs registers them; only what needs a window or the Flash control is a stub.
        ServiceCollection services = new();
        services.AddCommonServices();
        services.AddCompiler();
        services.AddScriptableObjects();
        services.AddSingleton(Stub.Of<ISettingsService>());
        services.AddSingleton(Stub.Of<IDispatcherService>());
        services.AddSingleton(Stub.Of<IDialogService>());
        services.AddSingleton(Stub.Of<IWindowService>());
        services.AddSingleton(Stub.Of<IFlashUtil>());
        using ServiceProvider provider = services.BuildServiceProvider();

        IScriptOptionProfileResolver resolver = provider.GetRequiredService<IScriptOptionProfileResolver>();
        Assert.IsType<ScriptOptionProfileResolver>(resolver);
        IScriptServers servers = provider.GetRequiredService<Lazy<IScriptServers>>().Value;
        Assert.IsType<ScriptServers>(servers);
        Assert.Same(provider.GetRequiredService<IScriptServers>(), servers);

        servers.SetLoginInfo("alice", "x");
        Assert.Equal("alice", resolver.CurrentAccount);
    }
}
