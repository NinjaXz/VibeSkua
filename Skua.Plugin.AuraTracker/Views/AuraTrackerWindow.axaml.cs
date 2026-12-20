using Avalonia.Controls;

namespace Skua.Plugin.AuraTracker.Views;

/// <summary>The Aura Tracker window. The game is read only while it, or the overlay, is open.</summary>
public partial class AuraTrackerWindow : Window
{
    public AuraTrackerWindow()
    {
        InitializeComponent();
    }

    public AuraTrackerWindow(AuraTrackerViewModel vm) : this()
    {
        DataContext = vm;
        Opened += (_, _) => vm.IsActive = true;
        Closed += (_, _) => vm.IsActive = false;
    }
}
