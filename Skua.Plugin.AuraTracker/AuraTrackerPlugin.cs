using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Skua.Core.Interfaces;
using Skua.Plugin.AuraTracker.Views;

namespace Skua.Plugin.AuraTracker;

/// <summary>
/// Aura Tracker as a plugin: the auras on you and on your target, who applied each one, what it gives,
/// stacks against the known limit and time left, in a window (Plugins > Aura Tracker) or as panels over
/// the game. Uses only callbacks the stock client already has.
/// </summary>
public sealed class AuraTrackerPlugin : ISkuaPlugin
{
    private const string MenuText = "Aura Tracker";

    private IPluginHelper? _helper;
    private GameAuraReader? _reader;
    private AuraTrackerViewModel? _vm;
    private AuraTrackerWindow? _window;
    private DispatcherTimer? _attachTimer;

    public string Name => "Aura Tracker";
    public string Author => "Arglax";
    public string Description => "Auras on you and your target: who applied them, what they give, stacks and time left.";
    public List<IOption>? Options => [];

    public void Load(IServiceProvider provider, IPluginHelper helper)
    {
        _helper = helper;
        _reader = new GameAuraReader(provider.GetRequiredService<IFlashUtil>(), provider.GetRequiredService<IScriptInterface>());
        AuraTrackerService service = new(_reader);
        AuraTrackerSettings settings = new();
        helper.AddMenuButton(MenuText, ShowWindow);
        Dispatcher.UIThread.Post(() =>
        {
            _vm = new AuraTrackerViewModel(service, settings);
            // Plugins can load before the main window is up: the overlay panels are owned by it, so wait.
            _attachTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => TryAttachOverlay());
            _attachTimer.Start();
        });
    }

    public void Unload()
    {
        _helper?.RemoveMenuButton(MenuText);
        Dispatcher.UIThread.Post(() =>
        {
            _attachTimer?.Stop();
            _attachTimer = null;
            _window?.Close();
            _window = null;
            AuraOverlay.Detach();
            _vm?.Stop();
            _vm = null;
            _reader?.Dispose();
            _reader = null;
        });
    }

    private void TryAttachOverlay()
    {
        if (_vm is null || Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { IsVisible: true } main })
            return;
        _attachTimer?.Stop();
        _attachTimer = null;
        AuraOverlay.Attach(main, _vm, main.FindControl<Control>("FlashHost"));
    }

    private void ShowWindow()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_vm is null)
                return;
            if (_window is null || !_window.IsVisible)
            {
                _window = new AuraTrackerWindow(_vm);
                _window.Closed += (_, _) => _window = null;
            }
            _window.Show();
            _window.Activate();
        });
    }
}
