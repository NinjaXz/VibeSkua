using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Skua.Shared.Avalonia.Services;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;

namespace Skua.Shared.Avalonia.ViewModels;

/// <summary>
/// Backs an options-profile combo for one script in the Manager. <see cref="Value"/> is what gets saved:
/// null = the place's own options (only offered when an own-options label is given),
/// <see cref="ScriptOptionProfiles.DefaultValue"/> = the script's Default options, otherwise a profile's storage.
/// </summary>
public partial class ScriptOptionProfilePickerViewModel : ObservableObject
{
    public sealed record Choice(string Name, string? Value);

    private readonly string? _ownOptionsLabel;
    private string? _scriptPath;
    private bool _refreshing;

    public ScriptOptionProfilePickerViewModel(string? ownOptionsLabel, string? value = null)
    {
        _ownOptionsLabel = ownOptionsLabel;
        _value = Normalize(value);
        // Created, renamed and deleted profiles show up in every picker of the script at once.
        WeakReferenceMessenger.Default.Register<ScriptOptionProfilePickerViewModel, ScriptOptionProfiles.ProfilesChangedMessage>(this, static (picker, message) => picker.OnProfilesChanged(message.ScriptKey));
    }

    private string? Normalize(string? value) =>
        !ScriptOptionProfiles.IsOwnOptions(value) ? value : _ownOptionsLabel is null ? ScriptOptionProfiles.DefaultValue : null;

    private void OnProfilesChanged(string scriptKey)
    {
        if (string.IsNullOrWhiteSpace(_scriptPath) || !string.Equals(ScriptOptionProfiles.ScriptKey(_scriptPath), scriptKey, StringComparison.OrdinalIgnoreCase))
            return;
        if (Dispatcher.UIThread.CheckAccess())
            Refresh();
        else
            Dispatcher.UIThread.Post(Refresh);
    }

    public ObservableCollection<Choice> Choices { get; } = new();

    [ObservableProperty]
    private Choice? _selectedChoice;

    [ObservableProperty]
    private string? _value;

    /// <summary>True when a named profile (not own options nor Default) is selected.</summary>
    public bool IsNamedProfile => !string.IsNullOrEmpty(Value) && Value != ScriptOptionProfiles.DefaultValue;

    /// <summary>
    /// Raised when the user picks another choice, or when the chosen profile is gone and the choice became Default;
    /// not when the list is only rebuilt.
    /// </summary>
    public event Action? ValueChanged;

    public void SetScript(string? scriptPath, bool keepValue = false)
    {
        bool changed = !string.Equals(_scriptPath, scriptPath, StringComparison.OrdinalIgnoreCase);
        _scriptPath = scriptPath;
        if (changed && !keepValue)
            Value = Normalize(null);
        Refresh();
    }

    /// <summary>Rebuilds the list (profiles may have been added elsewhere), keeping the choice when it still exists.</summary>
    public void Refresh()
    {
        bool fellBack = false;
        _refreshing = true;
        try
        {
            Choices.Clear();
            if (_ownOptionsLabel is not null)
                Choices.Add(new Choice(_ownOptionsLabel, null));
            Choices.Add(new Choice(ScriptOptionProfiles.DefaultProfileName, ScriptOptionProfiles.DefaultValue));
            bool listKnown = false;
            if (!string.IsNullOrWhiteSpace(_scriptPath))
            {
                listKnown = ScriptOptionProfiles.TryGetProfiles(ScriptOptionProfiles.ScriptKey(_scriptPath), out var profiles);
                foreach (ScriptOptionProfiles.Profile profile in profiles)
                    Choices.Add(new Choice(profile.Name, profile.Storage));
            }

            Choice? match = Choices.FirstOrDefault(c => c.Value == Value);
            if (match is null && !listKnown && Value is not null)
            {
                // No script yet, or its profiles can't be read right now: keep the saved choice rather than lose it.
                match = new Choice("(unavailable profile)", Value);
                Choices.Add(match);
            }
            else if (match is null)
            {
                // The saved profile was deleted or is another script's: fall back to the script's Default options,
                // not to the place's own ones, which may hold old values.
                Trace.WriteLine($"[ScriptOptionProfiles] The options profile \"{Value}\" does not exist for {_scriptPath}; using the Default options.");
                match = Choices.First(c => c.Value == ScriptOptionProfiles.DefaultValue);
                Value = match.Value;
                fellBack = true;
            }
            SelectedChoice = match;
        }
        finally
        {
            _refreshing = false;
        }
        OnPropertyChanged(nameof(IsNamedProfile));
        if (fellBack)
            ValueChanged?.Invoke();
    }

    public void Select(string? value)
    {
        Value = Normalize(value);
        Refresh();
    }

    partial void OnSelectedChoiceChanged(Choice? value)
    {
        if (_refreshing || value is null)
            return;
        Value = value.Value;
        OnPropertyChanged(nameof(IsNamedProfile));
        ValueChanged?.Invoke();
    }
}
