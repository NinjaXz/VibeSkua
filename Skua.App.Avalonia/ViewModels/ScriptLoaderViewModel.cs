using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.DependencyInjection;
using Skua.Shared.Avalonia.Services;
using Skua.App.Avalonia.ViewModels.AppLogs;
using Skua.Core.Interfaces;
using Skua.Core.Messaging;
using Skua.Core.Models;
using Skua.Shared.Avalonia.ViewModels;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Material.Icons;

namespace Skua.App.Avalonia.ViewModels;

public partial class ScriptLoaderViewModel : BotControlViewModelBase
{
    private readonly string _scriptPath;

    public ScriptLoaderViewModel(
        IProcessService processService,
        IFileDialogService fileDialog,
        IScriptManager scriptManager,
        IWindowService windowService,
        IDialogService dialogService,
        IEnumerable<LogTabViewModel> logs)
        : base("Script Loader", 370, 500)
    {
        StrongReferenceMessenger.Default.Register<ScriptLoaderViewModel, LoadScriptMessage, int>(this, (int)MessageChannels.ScriptStatus, LoadScript);
        StrongReferenceMessenger.Default.Register<ScriptLoaderViewModel, EditScriptMessage, int>(this, (int)MessageChannels.ScriptStatus, EditScript);
        StrongReferenceMessenger.Default.Register<ScriptLoaderViewModel, StartScriptMessage, int>(this, (int)MessageChannels.ScriptStatus, StartScript);
        StrongReferenceMessenger.Default.Register<ScriptLoaderViewModel, ToggleScriptMessage, int>(this, (int)MessageChannels.ScriptStatus, ToggleScript);
        StrongReferenceMessenger.Default.Register<ScriptLoaderViewModel, ScriptStartedMessage, int>(this, (int)MessageChannels.ScriptStatus, ScriptStarted);
        StrongReferenceMessenger.Default.Register<ScriptLoaderViewModel, ScriptStoppedMessage, int>(this, (int)MessageChannels.ScriptStatus, ScriptStopped);
        StrongReferenceMessenger.Default.Register<ScriptLoaderViewModel, ScriptStoppingMessage, int>(this, (int)MessageChannels.ScriptStatus, ScriptStopping);

        _scriptPath = ClientFileSources.SkuaScriptsDIR;
        _processService = processService;
        _fileDialog = fileDialog;
        ScriptManager = scriptManager;
        ScriptManager.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(IScriptManager.LoadedScript))
            {
                LoadedScript = Path.GetFileName(ScriptManager.LoadedScript) ?? string.Empty;
                if (Dispatcher.UIThread.CheckAccess())
                    LoadProfilesForScript();
                else
                    Dispatcher.UIThread.Post(LoadProfilesForScript);
            }
            else if (e.PropertyName == nameof(IScriptManager.ScriptRunning))
            {
                OnPropertyChanged(nameof(ToggleScriptText));
            }
            else if (e.PropertyName == nameof(IScriptManager.ScriptPaused))
            {
                if (ScriptManager.ScriptRunning)
                    ScriptStatus = ScriptManager.ScriptPaused ? "[Paused]" : "[Running]";
                OnPropertyChanged(nameof(TogglePauseScriptText));
                OnPropertyChanged(nameof(TogglePauseScriptIcon));
            }
        };
        _windowService = windowService;
        _dialogService = dialogService;
        ScriptLogs = logs.FirstOrDefault(l => l.Title == "Script") ?? logs.First();
        RefreshScriptProfiles(null);
    }

    public IScriptManager ScriptManager { get; }

    public string ToggleScriptText => ScriptManager.ScriptRunning ? "Stop Script" : "Start Script";
    public string TogglePauseScriptText => ScriptManager.ScriptPaused ? "Resume Script" : "Pause Script";
    public MaterialIconKind TogglePauseScriptIcon => ScriptManager.ScriptPaused ? MaterialIconKind.Play : MaterialIconKind.Pause;

    private readonly IWindowService _windowService;
    private readonly IProcessService _processService;
    private readonly IDialogService _dialogService;
    private readonly IFileDialogService _fileDialog;
    public LogTabViewModel ScriptLogs { get; }

    [ObservableProperty]
    private string _scriptErrorToolTip = string.Empty;

    [ObservableProperty]
    private bool _toggleScriptEnabled = true;

    [ObservableProperty]
    private string _scriptStatus = "[No Script Loaded]";

    [ObservableProperty]
    private string _loadedScript = "No script loaded";

    [RelayCommand]
    private void OpenBrowserForm()
    {
        _processService.OpenLink(@"https://discord.gg/Xz5bF6q2CX");
    }

    [RelayCommand]
    private void OpenScriptRepo()
    {
        _windowService.ShowManagedWindow("Script Repo");
    }

    [RelayCommand]
    private void OpenVSCode()
    {
        _processService.OpenVSC();
    }

    public async Task StartScriptAsync(string? path = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        ScriptManager.SetLoadedScript(path);

        if (ScriptManager.ScriptRunning)
            await ScriptManager.StopScript();
        await StartScript();
    }

    [RelayCommand]
    private async Task ToggleScript()
    {
        ToggleScriptEnabled = false;
        if (string.IsNullOrWhiteSpace(ScriptManager.LoadedScript))
        {
            _dialogService.ShowMessageBox("No script loaded.", "Scripts");
            ToggleScriptEnabled = true;
            return;
        }

        if (ScriptManager.ScriptRunning)
        {
            await ScriptManager.StopScript();
            ToggleScriptEnabled = true;
            OnPropertyChanged(nameof(ToggleScriptText));
            return;
        }

        await StartScript();
        OnPropertyChanged(nameof(ToggleScriptText));
    }

    [RelayCommand]
    private async Task TogglePauseScript()
    {
        if (ScriptManager.ScriptRunning)
            await ScriptManager.SetPausedAsync(!ScriptManager.ScriptPaused);
    }

    private async Task StartScript()
    {
        ScriptStatus = "Compiling...";
        string? profileStorage = ResolveProfileForStart();
        string? launcherStorage = ScriptManager.OverrideStorage;
        bool profileApplied = ApplyProfileOverride(profileStorage);
        Task<Exception?> start;
        try
        {
            // StartScript reads OverrideStorage before its first await, so it can be cleared right after the call.
            start = ScriptManager.StartScript();
        }
        finally
        {
            if (profileApplied)
                ScriptManager.OverrideStorage = null;
        }
        LogOptionsForStart(profileStorage, launcherStorage);
        Exception? ex = await start;
        if (ex is OperationCanceledException)
        {
            // Stopped while it was compiling: what the user asked for, not an error.
            ScriptStatus = "[Stopped]";
            ToggleScriptEnabled = true;
        }
        else if (ex is not null)
        {
            // Also in the Script log: a start the Manager launched has no one watching the dialog.
            Ioc.Default.GetService<ILogService>()?.ScriptLog($"[Start] Error while starting script: {ex.Message}");
            if (ex is ScriptVersionException versionEx)
            {
                _dialogService.ShowMessageBox($"Error while starting script:\r\n{ex.Message}", "Version Error");
                _processService.OpenLink(versionEx.UpdateUrl);
            }
            else
            {
                _dialogService.ShowMessageBox($"Error while starting script:\r\n{ex.Message}", "Script Error");
            }
            ScriptStatus = "[Error]";
            ScriptErrorToolTip = $"Error while starting script:\r\n{ex}";
            ToggleScriptEnabled = true;
        }
        else
        {
            ScriptStatus = "[Running]";
        }
        OnPropertyChanged(nameof(ToggleScriptText));
    }

    [RelayCommand]
    public void LoadScript(string? path = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            path = _fileDialog.OpenFile(_scriptPath, "Skua Scripts (*.cs)|*.cs");
            if (path is null)
                return;
        }

        ScriptManager.SetLoadedScript(path);
        LoadedScript = Path.GetFileName(path) ?? string.Empty;
        ScriptStatus = "[Script loaded]";
    }

    [RelayCommand]
    private void EditScript(string? path = null)
    {
        if (path is null && string.IsNullOrEmpty(ScriptManager.LoadedScript))
            return;

        _processService.OpenVSC(path ?? ScriptManager.LoadedScript);
    }

    [RelayCommand]
    private async Task EditScriptConfig()
    {
        if (string.IsNullOrWhiteSpace(ScriptManager.LoadedScript))
        {
            _dialogService.ShowMessageBox("No script is currently loaded. Please load a script to edit its options.", "No Script Loaded");
            return;
        }

        if (ScriptManager.ScriptRunning)
        {
            _dialogService.ShowMessageBox("Script currently running. Stop the script to change its options.", "Script Running");
            return;
        }

        try
        {
            await ConfigureProfileAsync(CheckedSelectedStorage(out _));
        }
        catch (Exception ex)
        {
            _dialogService.ShowMessageBox($"Script cannot be configured as it has compilation errors:\r\n{ex}", "Script Error");
        }
    }

    #region Option profiles

    // Profiles of the loaded script; the first entry is always Default (the script's own options, empty Storage).
    public ObservableCollection<ScriptOptionProfiles.Profile> ScriptProfiles { get; } = new();

    [ObservableProperty]
    private ScriptOptionProfiles.Profile? _selectedScriptProfile;

    public bool CanChangeScriptProfile => SelectedScriptProfile is { Storage.Length: > 0 };

    private bool _applyingProfileSelection;
    // Set once the profile is picked by hand after loading the script: for which script, and for the client's account
    // then (see CurrentUsername; null when no account was known yet). It is used only by that same account (or, for
    // null, only while still no account is known); otherwise starting re-reads the account's remembered profile, so a
    // script loaded before login still gets that account's choice.
    private sealed record ManualChoice(string ScriptPath, string? Account);
    private ManualChoice? _manualChoice;
    // A profile the launcher chose for the next start of a script (the Manager's --script-options-profile; null
    // storage = Default). Used as given rather than re-read from the account's remembered profile, which another
    // client could change in between.
    private sealed record LaunchProfile(string ScriptPath, string? Storage, bool Remember);
    private LaunchProfile? _launchProfile;

    private string ScriptKey => ScriptOptionProfiles.ScriptKey(ScriptManager.LoadedScript);

    /// <summary>
    /// Makes the next start of <paramref name="scriptPath"/> use this profile (a storage, or null for Default) and,
    /// with <paramref name="remember"/>, remembers it for the account.
    /// </summary>
    public void UseProfileForNextStart(string scriptPath, string? storage, bool remember = true) =>
        _launchProfile = new(scriptPath, storage, remember);

    partial void OnSelectedScriptProfileChanged(ScriptOptionProfiles.Profile? value)
    {
        OnPropertyChanged(nameof(CanChangeScriptProfile));
        if (_applyingProfileSelection || value is null || string.IsNullOrWhiteSpace(ScriptManager.LoadedScript))
            return;

        // An explicit choice replaces the options the launcher set for this script; keeping those would show one
        // profile and run or edit another.
        ScriptManager.OverrideStorage = null;
        string? username = CurrentUsername();
        _manualChoice = new(ScriptManager.LoadedScript, username);
        if (username is not null)
            SaveSelection(username, NullIfEmpty(value.Storage));
    }

    // Remembering the choice is not worth failing over: a start goes on with the profile even if it can't be saved.
    private void SaveSelection(string username, string? storage)
    {
        try
        {
            ScriptOptionProfiles.SetSelection(username, ScriptKey, storage);
        }
        catch (Exception ex)
        {
            Ioc.Default.GetService<ILogService>()?.ScriptLog($"[Options] Could not remember the options profile for this account: {ex.Message}");
        }
    }

    private void LoadProfilesForScript()
    {
        _manualChoice = null;
        string? username = CurrentUsername();
        string? storage = username is not null && !string.IsNullOrWhiteSpace(ScriptManager.LoadedScript)
            ? ScriptOptionProfiles.GetSelection(username, ScriptKey)
            : null;
        RefreshScriptProfiles(storage);
    }

    private void RefreshScriptProfiles(string? selectStorage)
    {
        _applyingProfileSelection = true;
        try
        {
            ScriptProfiles.Clear();
            ScriptProfiles.Add(new ScriptOptionProfiles.Profile { Name = ScriptOptionProfiles.DefaultProfileName });
            if (!string.IsNullOrWhiteSpace(ScriptManager.LoadedScript))
            {
                foreach (ScriptOptionProfiles.Profile profile in ScriptOptionProfiles.GetProfiles(ScriptKey))
                    ScriptProfiles.Add(profile);
            }
            SelectedScriptProfile = ScriptProfiles.FirstOrDefault(p => p.Storage == (selectStorage ?? string.Empty)) ?? ScriptProfiles[0];
        }
        finally
        {
            _applyingProfileSelection = false;
        }
    }

    private string? ResolveProfileForStart()
    {
        if (string.IsNullOrWhiteSpace(ScriptManager.LoadedScript))
            return null;

        string? username = CurrentUsername();
        LaunchProfile? launch = _launchProfile;
        _launchProfile = null;
        if (launch is not null && string.Equals(launch.ScriptPath, ScriptManager.LoadedScript, StringComparison.OrdinalIgnoreCase))
        {
            // Later starts of this script keep it too, as if it had been picked by hand; but not the Default that
            // stands in for a profile that could not be used, which would replace the account's remembered choice.
            RefreshScriptProfiles(launch.Storage);
            _manualChoice = launch.Remember ? new(launch.ScriptPath, username) : null;
            if (username is not null && launch.Remember)
                SaveSelection(username, launch.Storage);
            // Already checked by the launcher's caller, and used as given: the list may not show it when its file
            // can't be read, and falling back to Default would run with the wrong options.
            return launch.Storage;
        }

        // A choice made for another script or by another account is neither used nor remembered for this one. One made
        // while no account was known belongs to no account: the account that logs in starts with its own remembered
        // profile.
        if (_manualChoice is { } choice
            && string.Equals(choice.ScriptPath, ScriptManager.LoadedScript, StringComparison.OrdinalIgnoreCase)
            && string.Equals(choice.Account, username, StringComparison.OrdinalIgnoreCase))
        {
            // Another client or the Manager may have deleted the chosen profile since it was picked. The Default used
            // instead is nobody's choice, so it isn't remembered (the profile may only be unreadable right now).
            string? storage = CheckedSelectedStorage(out bool fellBack);
            if (fellBack)
                _manualChoice = null;
            else if (username is not null)
                SaveSelection(username, storage);
            return storage;
        }

        _manualChoice = null;
        // No account known (logged out, and not launched with an account): the profile shown, if it is this script's
        if (username is null)
            return CheckedSelectedStorage(out _);
        RefreshScriptProfiles(ScriptOptionProfiles.GetSelection(username, ScriptKey));
        return NullIfEmpty(SelectedScriptProfile?.Storage);
    }

    // Says in the Script log which options this start loads, so a run with the wrong options can be traced.
    private void LogOptionsForStart(string? profileStorage, string? launcherStorage)
    {
        ILogService? log = Ioc.Default.GetService<ILogService>();
        if (log is null)
            return;

        if (launcherStorage is not null)
        {
            log.ScriptLog(profileStorage is null || profileStorage == launcherStorage
                ? $"[Options] Using the options storage \"{launcherStorage}\" set by the launcher."
                : $"[Options] Profile \"{ProfileName(profileStorage)}\" not used: the launcher set the options storage \"{launcherStorage}\".");
            return;
        }

        if (profileStorage is null)
        {
            log.ScriptLog("[Options] Using the Default options.");
            return;
        }

        log.ScriptLog($"[Options] Using profile \"{ProfileName(profileStorage)}\".");
        if (!File.Exists(ScriptOptionProfiles.OptionsFile(profileStorage)))
            log.ScriptLog($"[Options] Profile \"{ProfileName(profileStorage)}\" has no saved options ({profileStorage}.cfg): the script's default values are used.");
    }

    // The selected profile's storage, or null (Default, also selected then) when it has been deleted elsewhere or
    // can't be checked; fellBack tells that from Default being the choice.
    private string? CheckedSelectedStorage(out bool fellBack)
    {
        string? storage = ScriptOptionProfiles.Resolve(ScriptManager.LoadedScript, NullIfEmpty(SelectedScriptProfile?.Storage), out string? problem);
        fellBack = problem is not null;
        if (fellBack)
        {
            Ioc.Default.GetService<ILogService>()?.ScriptLog($"[Options] {problem}");
            RefreshScriptProfiles(null);
        }
        return storage;
    }

    private string ProfileName(string storage) =>
        ScriptProfiles.FirstOrDefault(p => p.Storage == storage)?.Name ?? storage;

    // Leaves an OverrideStorage set by someone else alone (e.g. a client the Manager started with its own options).
    private bool ApplyProfileOverride(string? storage)
    {
        if (storage is null || ScriptManager.OverrideStorage is not null)
            return false;
        ScriptManager.OverrideStorage = storage;
        return true;
    }

    // Opens the options window for a profile (null = Default), or for the options the launcher set for this script.
    // With copyFromSelected, a profile that has no options file yet first gets a copy of the source profile's file
    // (sourceStorage, null = Default).
    private Task ConfigureProfileAsync(string? storage, bool copyFromSelected = false, string? sourceStorage = null) =>
        ScriptOptionProfiles.ConfigureStorageAsync(ScriptManager, _dialogService, ScriptManager.LoadedScript,
            copyFromSelected ? storage : ScriptManager.OverrideStorage ?? storage,
            copyFromSelected, sourceStorage);

    [RelayCommand]
    private async Task NewScriptProfile()
    {
        if (!CanEditProfiles())
            return;

        string? name = AskProfileName("New Options Profile", string.Empty);
        if (name is null)
            return;

        // What the options in use are now: the launcher's, if it set any, else the selected profile's.
        string? sourceStorage = ScriptManager.OverrideStorage ?? CheckedSelectedStorage(out _);
        ScriptOptionProfiles.Profile? created = ScriptOptionProfiles.Create(ScriptKey, name);
        if (created is null)
        {
            _dialogService.ShowMessageBox($"A profile named \"{name}\" already exists for this script.", "Options Profiles");
            return;
        }

        RefreshScriptProfiles(created.Storage);
        OnSelectedScriptProfileChanged(SelectedScriptProfile);

        try
        {
            // The new profile starts as a copy of the profile that was selected.
            await ConfigureProfileAsync(created.Storage, copyFromSelected: true, sourceStorage);
        }
        catch (Exception ex)
        {
            _dialogService.ShowMessageBox($"Script cannot be configured as it has compilation errors:\r\n{ex}", "Script Error");
        }
    }

    [RelayCommand]
    private void RenameScriptProfile()
    {
        if (!CanEditProfiles() || SelectedScriptProfile is not { Storage.Length: > 0 } profile)
            return;

        string? name = AskProfileName("Rename Options Profile", profile.Name);
        if (name is null || name == profile.Name)
            return;

        if (!ScriptOptionProfiles.Rename(ScriptKey, profile.Storage, name))
        {
            _dialogService.ShowMessageBox($"A profile named \"{name}\" already exists for this script.", "Options Profiles");
            return;
        }
        RefreshScriptProfiles(profile.Storage);
    }

    [RelayCommand]
    private void DeleteScriptProfile()
    {
        if (!CanEditProfiles() || SelectedScriptProfile is not { Storage.Length: > 0 } profile)
            return;

        if (_dialogService.ShowMessageBox($"Delete the options profile \"{profile.Name}\"?", "Options Profiles", true) != true)
            return;

        ScriptOptionProfiles.Delete(ScriptKey, profile.Storage);
        RefreshScriptProfiles(null);
        OnSelectedScriptProfileChanged(SelectedScriptProfile);
    }

    private bool CanEditProfiles()
    {
        if (string.IsNullOrWhiteSpace(ScriptManager.LoadedScript))
        {
            _dialogService.ShowMessageBox("No script is currently loaded. Please load a script to manage its options profiles.", "No Script Loaded");
            return false;
        }
        if (ScriptManager.ScriptRunning)
        {
            _dialogService.ShowMessageBox("Script currently running. Stop the script to change its options profiles.", "Script Running");
            return false;
        }
        return true;
    }

    private string? AskProfileName(string title, string current)
    {
        var dialog = new Skua.Shared.Avalonia.ViewModels.Dialogs.InputDialogViewModel(title, "Profile name:", "e.g., Group A", numericInputOnly: false) { DialogTextInput = current };
        if (_dialogService.ShowDialog(dialog) != true)
            return null;

        string name = dialog.DialogTextInput?.Trim() ?? string.Empty;
        if (name.Length == 0)
            return null;
        if (name.Equals(ScriptOptionProfiles.DefaultProfileName, StringComparison.OrdinalIgnoreCase))
        {
            _dialogService.ShowMessageBox($"\"{ScriptOptionProfiles.DefaultProfileName}\" is reserved for the script's own options.", "Options Profiles");
            return null;
        }
        return name;
    }

    // The account a start runs for, the same one ScriptManager reads: the one logged in or, while disconnected, the
    // account the client was launched with and reconnects as. A choice made while disconnected is that account's, and
    // still only that account's: another account that logs in by hand doesn't match it.
    private static string? CurrentUsername()
    {
        try
        {
            return Ioc.Default.GetService<IScriptOptionProfileResolver>()?.CurrentAccount;
        }
        catch
        {
            return null;
        }
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    #endregion Option profiles

    private async void ToggleScript(ScriptLoaderViewModel recipient, ToggleScriptMessage message)
    {
        await recipient.ToggleScript();
    }

    private async void StartScript(ScriptLoaderViewModel recipient, StartScriptMessage message)
    {
        ToggleScriptEnabled = false;

        try
        {
            bool startNew = false;
            string msgPathFileName = Path.GetFileName(message.Path) ?? string.Empty;
            string runningScriptMessage = $"Script {LoadedScript} is already running. Do you want to stop it?";

            if (ScriptManager.ScriptRunning)
            {
                if (!string.Equals(Path.GetFileName(ScriptManager.LoadedScript), msgPathFileName, StringComparison.OrdinalIgnoreCase))
                {
                    runningScriptMessage = $"{LoadedScript} is running. Do you want to stop it and start {msgPathFileName}?";
                    startNew = true;
                }

                DialogResult dialogResult = _dialogService.ShowMessageBox(runningScriptMessage, "Script Error", "No", "Yes");
                if (dialogResult.Text != "Yes")
                    return;

                await ScriptManager.StopScript();

                if (!startNew)
                    return;

                LoadedScript = msgPathFileName;
                await Task.Delay(5000);
            }
            else
            {
                LoadedScript = msgPathFileName;
            }

            await recipient.StartScriptAsync(message.Path);
        }
        catch (Exception ex)
        {
            _dialogService.ShowMessageBox($"Failed to start script: {ex.Message}", "Script Error");
        }
        finally
        {
            ToggleScriptEnabled = true;
            OnPropertyChanged(nameof(ToggleScriptText));
        }
    }

    private void EditScript(ScriptLoaderViewModel recipient, EditScriptMessage message)
    {
        recipient.EditScript(message.Path);
    }

    private void LoadScript(ScriptLoaderViewModel recipient, LoadScriptMessage message)
    {
        recipient.LoadScript(message.Path);
    }

    private void ScriptStopping(ScriptLoaderViewModel recipient, ScriptStoppingMessage message)
    {
        recipient.ToggleScriptEnabled = false;
        recipient.ScriptStatus = "Stopping...";
        OnPropertyChanged(nameof(ToggleScriptText));
    }

    private void ScriptStopped(ScriptLoaderViewModel recipient, ScriptStoppedMessage message)
    {
        recipient.ToggleScriptEnabled = true;
        recipient.ScriptStatus = "[Stopped]";
        if (!string.IsNullOrEmpty(recipient.ScriptManager.LoadedScript))
        {
            recipient.LoadedScript = Path.GetFileName(recipient.ScriptManager.LoadedScript) ?? string.Empty;
        }
        OnPropertyChanged(nameof(ToggleScriptText));
        OnPropertyChanged(nameof(TogglePauseScriptText));
        OnPropertyChanged(nameof(TogglePauseScriptIcon));
    }

    private void ScriptStarted(ScriptLoaderViewModel recipient, ScriptStartedMessage message)
    {
        recipient.ToggleScriptEnabled = true;
        recipient.ScriptStatus = "[Running]";
        if (!string.IsNullOrEmpty(recipient.ScriptManager.LoadedScript))
        {
            recipient.LoadedScript = Path.GetFileName(recipient.ScriptManager.LoadedScript) ?? string.Empty;
        }
        OnPropertyChanged(nameof(ToggleScriptText));
        OnPropertyChanged(nameof(TogglePauseScriptText));
        OnPropertyChanged(nameof(TogglePauseScriptIcon));
    }
}
