using CommunityToolkit.Mvvm.ComponentModel;
using System.IO;

namespace Skua.Shared.Avalonia.ViewModels;

public partial class ScriptItemViewModel : ObservableObject
{
    public ScriptItemViewModel(string path)
    {
        Path = path;
        Name = System.IO.Path.GetFileName(path);
        Status = "Queued";
    }

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    private string _path;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning), nameof(IsDone), nameof(IsStopped), nameof(IsProblem))]
    private string _status;

    // For the Scheduler's status chip: running green, stopped amber, problems red, done dimmed
    public bool IsRunning => Status == "Running";
    public bool IsDone => Status == "Completed";
    public bool IsStopped => Status == "Stopped";
    public bool IsProblem => Status is "Failed" or "Crashed" or "File Not Found" or "Disconnected";

    [ObservableProperty]
    private string _duration = "00:00";

    public System.Guid Id { get; set; } = System.Guid.NewGuid();

    /// <summary>Options profile the Manager chose for this item: null = the item's own options, "default" or a profile's storage.</summary>
    public string? OptionsProfile { get; set; }

    /// <summary>
    /// The options storage this item runs with: its own when no profile was chosen, null (the script's own Default
    /// options) for Default or a profile that doesn't exist for this script, otherwise the profile's storage.
    /// </summary>
    public string? Storage => Services.ScriptOptionProfiles.IsOwnOptions(OptionsProfile)
        ? $"Queue_{System.IO.Path.GetFileNameWithoutExtension(Path)}_{Id}"
        : Services.ScriptOptionProfiles.Resolve(Path, OptionsProfile);
}
