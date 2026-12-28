using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Skua.Core.Interfaces;
using Skua.Core.Messaging;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System;
using Skua.Core.Models;

namespace Skua.Shared.Avalonia.ViewModels;

public partial class ScriptSchedulerViewModel : BotControlViewModelBase
{
    private readonly IScriptManager _manager;
    private readonly IFileDialogService _fileDialog;
    private readonly IDiscordWebhookService _discord;
    private readonly ISettingsService _settingsService;
    private readonly IWindowService _windowService;
    private readonly IDialogService _dialogService;
    private Stopwatch _scriptStopwatch = new();
    private System.Threading.CancellationTokenSource? _queueCts;
    // Counts the stopped messages, on the thread that sends them.
    private int _scriptStops;
    
    public ScriptSchedulerViewModel(IScriptManager manager, IFileDialogService fileDialog, IDiscordWebhookService discord, ISettingsService settingsService, IWindowService windowService, IDialogService dialogService) : base("Scheduler")
    {
        _manager = manager;
        _fileDialog = fileDialog;
        _discord = discord;
        _settingsService = settingsService;
        _windowService = windowService;
        _dialogService = dialogService;
        _scriptQueue.CollectionChanged += ScriptQueue_CollectionChanged;

        StrongReferenceMessenger.Default.Register<ScriptSchedulerViewModel, ScriptStoppedMessage, int>(this, (int)MessageChannels.ScriptStatus, (r, m) =>
        {
            Interlocked.Increment(ref r._scriptStops);
            Dispatcher.UIThread.Post(r.OnScriptStopped);
        });
        StrongReferenceMessenger.Default.Register<ScriptSchedulerViewModel, QueueScriptMessage, int>(this, (int)MessageChannels.ScriptStatus, (r, m) => r.OnQueueScript(m));
    }

    private void OnQueueScript(QueueScriptMessage message)
    {
        if (IsRunningQueue)
        {
            _dialogService.ShowMessageBox("Cannot add scripts while the playlist is running.", "Scheduler Running");
            return;
        }

        if (!string.IsNullOrEmpty(message.Path))
        {
            var item = new ScriptItemViewModel(message.Path);
            int count = ScriptQueue.Count(x => x.Path == message.Path);
            if (count > 0)
                item.Name = $"{Path.GetFileNameWithoutExtension(message.Path)} ({count + 1}){Path.GetExtension(message.Path)}";
            
            ScriptQueue.Add(item);
        }
    }

    [ObservableProperty]
    private ObservableCollection<ScriptItemViewModel> _scriptQueue = new();

    [ObservableProperty]
    private bool _isRunningQueue;

    [ObservableProperty]
    private string _queueStartedTime = string.Empty;

    public string ToggleQueueText => IsRunningQueue ? "Stop queue" : "Start queue";

    // "Started at 22:10:05 · running 2 of 4", or "4 scripts" while stopped
    public string QueueSummary => IsRunningQueue
        ? $"{QueueStartedTime} · running {Math.Min(CurrentIndex + 1, ScriptQueue.Count)} of {ScriptQueue.Count}"
        : ScriptQueue.Count == 1 ? "1 script" : $"{ScriptQueue.Count} scripts";

    partial void OnIsRunningQueueChanged(bool value)
    {
        OnPropertyChanged(nameof(ToggleQueueText));
        if (!value)
            QueueStartedTime = string.Empty;
        OnPropertyChanged(nameof(QueueSummary));
    }

    partial void OnQueueStartedTimeChanged(string value) => OnPropertyChanged(nameof(QueueSummary));

    partial void OnCurrentIndexChanged(int value) => OnPropertyChanged(nameof(QueueSummary));

    partial void OnScriptQueueChanged(ObservableCollection<ScriptItemViewModel>? oldValue, ObservableCollection<ScriptItemViewModel> newValue)
    {
        if (oldValue is not null)
            oldValue.CollectionChanged -= ScriptQueue_CollectionChanged;
        newValue.CollectionChanged += ScriptQueue_CollectionChanged;
        OnPropertyChanged(nameof(QueueSummary));
    }

    private void ScriptQueue_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => OnPropertyChanged(nameof(QueueSummary));

    [ObservableProperty]
    private int _currentIndex = 0;

    [RelayCommand]
    private void OpenScriptRepo()
    {
        _windowService.ShowManagedWindow("Script Repo");
    }

    [ObservableProperty]
    private ScriptItemViewModel? _selectedScript;

    [RelayCommand]
    private void MoveScriptUp(ScriptItemViewModel item)
    {
        if (IsRunningQueue)
        {
            _dialogService.ShowMessageBox("Cannot reorder scripts while the playlist is running.", "Scheduler Running");
            return;
        }

        if (item == null) return;
        int index = ScriptQueue.IndexOf(item);
        if (index > 0)
        {
            ScriptQueue.Move(index, index - 1);
            SelectedScript = item;
        }
    }

    [RelayCommand]
    private void MoveScriptDown(ScriptItemViewModel item)
    {
        if (IsRunningQueue)
        {
            _dialogService.ShowMessageBox("Cannot reorder scripts while the playlist is running.", "Scheduler Running");
            return;
        }

        if (item == null) return;
        int index = ScriptQueue.IndexOf(item);
        if (index >= 0 && index < ScriptQueue.Count - 1)
        {
            ScriptQueue.Move(index, index + 1);
            SelectedScript = item;
        }
    }

    [RelayCommand]
    private void MoveSelectedUp()
    {
        if (SelectedScript != null)
            MoveScriptUp(SelectedScript);
    }

    [RelayCommand]
    private void MoveSelectedDown()
    {
        if (SelectedScript != null)
            MoveScriptDown(SelectedScript);
    }

    [RelayCommand]
    private void RemoveScript(ScriptItemViewModel item)
    {
        if (IsRunningQueue)
        {
            _dialogService.ShowMessageBox("Cannot remove scripts while the playlist is running.", "Scheduler Running");
            return;
        }

        if (ScriptQueue.Contains(item))
            ScriptQueue.Remove(item);
    }

    [RelayCommand]
    private async Task EditScriptConfig(ScriptItemViewModel item)
    {
        if (_manager.ScriptRunning)
        {
            _dialogService.ShowMessageBox("Script currently running. Stop the script to change its options.", "Script Running");
            return;
        }

        string? previousOverride = _manager.OverrideStorage;
        try
        {
            object compiled = await Task.Run(() => _manager.Compile(File.ReadAllText(item.Path))!);
            _manager.OverrideStorage = item.Storage;
            _manager.LoadScriptConfig(compiled);
            if (_manager.Config!.Options.Count > 0 || _manager.Config.MultipleOptions.Count > 0)
                _manager.Config.Configure();
            else
                _dialogService.ShowMessageBox("The loaded script has no options to configure.", "No Options");
        }
        catch (Exception ex)
        {
            _dialogService.ShowMessageBox($"Script cannot be configured as it has compilation errors:\r\n{ex}", "Script Error");
        }
        finally
        {
            _manager.OverrideStorage = previousOverride;
        }
    }

    public class ArmySchedulerMessage
    {
        public System.Collections.Generic.IEnumerable<ScriptItemViewModel> Queue { get; }
        public bool Handled { get; set; } = false;
        public ArmySchedulerMessage(System.Collections.Generic.IEnumerable<ScriptItemViewModel> queue) { Queue = queue; }
    }

    public class ArmySchedulerStopMessage
    {
        public bool Handled { get; set; } = false;
    }

    [RelayCommand]
    private async Task ToggleQueue()
    {
        if (IsRunningQueue)
            await StopQueue();
        else
            StartQueue();
    }

    [RelayCommand]
    private void StartQueue()
    {
        if (ScriptQueue.Count == 0 || IsRunningQueue) return;
        
        var msg = new ArmySchedulerMessage(ScriptQueue);
        StrongReferenceMessenger.Default.Send(msg);
        if (msg.Handled) return;

        IsRunningQueue = true;
        QueueStartedTime = $"Started at {DateTime.Now:HH:mm:ss}";
        _queueCts = new System.Threading.CancellationTokenSource();
        _discord.SuppressDefaultNotifications = true;
        CurrentIndex = 0;
        
        foreach (var item in ScriptQueue)
            item.Status = "Queued";
            
        RunNextScript();
    }

    [RelayCommand]
    private async Task StopQueue()
    {
        var msg = new ArmySchedulerStopMessage();
        StrongReferenceMessenger.Default.Send(msg);
        if (msg.Handled) return;

        IsRunningQueue = false;
        QueueStartedTime = string.Empty;
        _queueCts?.Cancel();
        _discord.SuppressDefaultNotifications = false;
        if (CurrentIndex < ScriptQueue.Count)
        {
            ScriptQueue[CurrentIndex].Status = "Stopped";
            ScriptQueue[CurrentIndex].Duration = GetFormattedDuration();
        }

        try
        {
            await _manager.StopScript();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Failed to stop the current scheduler script: {ex}");
        }
        finally
        {
            _queueCts?.Dispose();
            _queueCts = null;
        }

        _ = _discord.SendEmbedAsync("Scheduler Stopped", "**Scheduler** playlist execution manually halted.", 0xFF0000);
    }

    public class SavedScriptItem
    {
        public string Path { get; set; } = string.Empty;
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? OptionsProfile { get; set; }
    }

    [RelayCommand]
    private void SavePlaylist()
    {
        if (ScriptQueue.Count == 0)
        {
            _dialogService.ShowMessageBox("The playlist is empty.", "Save Playlist");
            return;
        }

        string? path = _fileDialog.Save("JSON Files (*.json)|*.json|All files (*.*)|*.*");
        if (path == null)
            return;

        try
        {
            var data = ScriptQueue.Select(x => new SavedScriptItem { Path = x.Path, Id = x.Id, Name = x.Name, OptionsProfile = x.OptionsProfile }).ToList();
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(data, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            _dialogService.ShowMessageBox("Playlist saved successfully.", "Save Playlist");
        }
        catch (Exception ex)
        {
            _dialogService.ShowMessageBox($"Failed to save playlist: {ex.Message}", "Save Error");
        }
    }

    public void StartQueueDirect() => StartQueue();

    [RelayCommand]
    private void LoadPlaylist()
    {
        if (IsRunningQueue)
        {
            _dialogService.ShowMessageBox("Cannot load a playlist while the queue is running.", "Scheduler Running");
            return;
        }

        string? path = _fileDialog.OpenFile("JSON Files (*.json)|*.json|All files (*.*)|*.*");
        if (path != null && File.Exists(path))
        {
            if (!LoadPlaylistFromFile(path))
            {
                _dialogService.ShowMessageBox("Failed to load playlist.", "Load Error");
            }
        }
    }

    public bool LoadPlaylistFromFile(string path)
    {
        if (IsRunningQueue || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        try
        {
            var data = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.List<SavedScriptItem>>(File.ReadAllText(path));
            if (data != null)
            {
                ScriptQueue.Clear();
                foreach (var item in data)
                {
                    if (File.Exists(item.Path))
                    {
                        var vm = new ScriptItemViewModel(item.Path) { Id = item.Id, OptionsProfile = item.OptionsProfile };
                        if (!string.IsNullOrEmpty(item.Name))
                            vm.Name = item.Name;
                        ScriptQueue.Add(vm);
                    }
                }
                return true;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Failed to load playlist '{path}': {ex.Message}");
        }
        return false;
    }

    private string GetFormattedDuration()
    {
        var ts = _scriptStopwatch.Elapsed;
        return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
    }

    private async void RunNextScript()
    {
        if (!IsRunningQueue || _queueCts?.IsCancellationRequested == true) return;

        IScriptPlayer? player = CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.GetService<IScriptPlayer>();
        string botName = GetBotUsername(player);

        if (player != null && !player.LoggedIn)
        {
            _ = _discord.SendEmbedAsync("Scheduler Paused", "**Scheduler** is waiting for account to reconnect before running next script...", 0xFFD700);
            while (!player.LoggedIn && IsRunningQueue && _queueCts?.IsCancellationRequested != true)
            {
                await Task.Delay(1500);
            }
            if (!IsRunningQueue || _queueCts?.IsCancellationRequested == true)
                return;
            await Task.Delay(3000);
            botName = GetBotUsername(player);
        }

        if (CurrentIndex >= ScriptQueue.Count)
        {
            IsRunningQueue = false;
            QueueStartedTime = string.Empty;
            _discord.SuppressDefaultNotifications = false;
            _queueCts?.Dispose();
            _queueCts = null;
            _ = _discord.SendEmbedAsync("Scheduler Finished", "All scripts in the **Scheduler** playlist have completed!", 0x00FF00);
            StrongReferenceMessenger.Default.Send(new PlaylistFinishedMessage(), (int)MessageChannels.ScriptStatus);
            return;
        }

        var nextScript = ScriptQueue[CurrentIndex];
        
        if (File.Exists(nextScript.Path))
        {
            if (_manager.ScriptRunning)
            {
                string currentLoaded = _manager.LoadedScript ?? string.Empty;
                bool isSameScript = false;
                try
                {
                    if (!string.IsNullOrEmpty(currentLoaded))
                    {
                        string fullLoaded = Path.GetFullPath(currentLoaded);
                        string fullNext = Path.GetFullPath(nextScript.Path);
                        isSameScript = string.Equals(fullLoaded, fullNext, StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch
                {
                    isSameScript = string.Equals(currentLoaded, nextScript.Path, StringComparison.OrdinalIgnoreCase);
                }

                // The running script is this item only if it also runs with this item's options; a same-path item
                // with another profile restarts with its own.
                if (isSameScript && string.Equals(_manager.RunOverrideStorage, nextScript.Storage, StringComparison.OrdinalIgnoreCase))
                {
                    nextScript.Status = "Running";
                    _scriptStopwatch.Restart();
                    _ = _discord.SendEmbedAsync($"Script Resumed [{CurrentIndex + 1}/{ScriptQueue.Count}]", $"**{botName}** has resumed execution of **{nextScript.Name}** after reconnection.", 0x00FF00);
                    return;
                }
                else
                {
                    System.Diagnostics.Trace.WriteLine($"Stopping lingering script ({currentLoaded}) before launching scheduled script ({nextScript.Name})...");
                    try { await _manager.StopScript(); } catch { }
                    await Task.Delay(1500);
                }
            }

            nextScript.Status = "Running";
            _scriptStopwatch.Restart();
            
            _ = _discord.SendEmbedAsync($"Script Started [{CurrentIndex + 1}/{ScriptQueue.Count}]", $"**{botName}** has begun execution of **{nextScript.Name}**.", 0x00FF00);
            
            try
            {
                _manager.SetLoadedScript(nextScript.Path);
                string? storage = nextScript.Storage;
                string? previousOverride = _manager.OverrideStorage;
                bool previousSilentConfig = _manager.SilentConfig;
                Task<Exception?> start;
                int stopsBefore = Volatile.Read(ref _scriptStops);
                try
                {
                    // StartScript reads both before its first await, so they apply to this start only.
                    _manager.OverrideStorage = storage;
                    _manager.SilentConfig = true;
                    start = _manager.StartScript();
                }
                finally
                {
                    _manager.OverrideStorage = previousOverride;
                    _manager.SilentConfig = previousSilentConfig;
                }
                Exception? startEx = await start;

                // A start that ends after it was announced (a stop while the script compiles) also sends the stopped
                // message, and OnScriptStopped moves the queue on: doing it here too would skip the next script.
                if (startEx != null && Volatile.Read(ref _scriptStops) != stopsBefore)
                    return;

                if (startEx != null)
                {
                    nextScript.Status = "Failed";
                    nextScript.Duration = GetFormattedDuration();
                    var actualStartEx = startEx is System.Reflection.TargetInvocationException && startEx.InnerException != null ? startEx.InnerException : startEx;
                    System.Diagnostics.Trace.WriteLine($"Scheduler script failed to start: {actualStartEx.Message}");
                    var fields = new List<object> { new { name = "Error", value = $"```{actualStartEx.Message}```", inline = false } };
                    _ = _discord.SendEmbedAsync($"Script Error [{CurrentIndex + 1}/{ScriptQueue.Count}]", $"**{botName}** failed to start **{nextScript.Name}**.", 0xFF0000, fields);
                    CurrentIndex++;
                    if (!IsRunningQueue || _queueCts?.IsCancellationRequested == true) return;
                    await Task.Delay(3000);
                    RunNextScript();
                }
            }
            catch (Exception ex)
            {
                nextScript.Status = "Crashed";
                nextScript.Duration = GetFormattedDuration();
                var actualEx = ex is System.Reflection.TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                System.Diagnostics.Trace.WriteLine($"Scheduler script crash: {actualEx.Message}");
                var fields = new List<object> { new { name = "Error", value = $"```{actualEx.Message}```", inline = false } };
                _ = _discord.SendEmbedAsync($"Script Error [{CurrentIndex + 1}/{ScriptQueue.Count}]", $"**{botName}** crashed while starting **{nextScript.Name}**.", 0xFF0000, fields);
                CurrentIndex++;
                if (!IsRunningQueue || _queueCts?.IsCancellationRequested == true) return;
                await Task.Delay(3000);
                RunNextScript();
            }
        }
        else
        {
            nextScript.Status = "File Not Found";
            CurrentIndex++;
            if (!IsRunningQueue || _queueCts?.IsCancellationRequested == true) return;
            await Task.Delay(1500);
            RunNextScript();
        }
    }

    private void OnScriptStopped()
    {
        if (!IsRunningQueue || _queueCts?.IsCancellationRequested == true) return;

        if (CurrentIndex < ScriptQueue.Count)
        {
            _scriptStopwatch.Stop();
            IScriptPlayer? player = CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.GetService<IScriptPlayer>();
            string botName = GetBotUsername(player);

            if (player != null && !player.LoggedIn)
            {
                ScriptQueue[CurrentIndex].Status = "Disconnected";
            }
            else
            {
                ScriptQueue[CurrentIndex].Status = "Completed";
                ScriptQueue[CurrentIndex].Duration = GetFormattedDuration();
                
                var fields = new List<object>
                {
                    new { name = "Duration", value = ScriptQueue[CurrentIndex].Duration, inline = true }
                };
                _ = _discord.SendEmbedAsync($"Farming Session Concluded [{CurrentIndex + 1}/{ScriptQueue.Count}]", $"**{botName}** has finished execution of **{ScriptQueue[CurrentIndex].Name}**.", 0xFF0000, fields);

                CurrentIndex++;
            }
        }

        System.Threading.CancellationToken queueToken = _queueCts?.Token ?? System.Threading.CancellationToken.None;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2000, queueToken);
                Dispatcher.UIThread.Post(RunNextScript);
            }
            catch (TaskCanceledException)
            {
                // The queue was stopped while waiting to start the next script.
            }
        });
    }

    private string GetBotUsername(IScriptPlayer? player)
    {
        if (player != null && !string.IsNullOrWhiteSpace(player.Username) && player.Username != "loginInfo.strUsername")
            return player.Username;
        try
        {
            var servers = CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.GetService<IScriptServers>();
            if (servers != null && !string.IsNullOrWhiteSpace(servers.CachedUsername))
                return servers.CachedUsername!;
        }
        catch { }
        return "VibeSkua Bot";
    }
}
