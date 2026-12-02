using Skua.Core.Interfaces;
using Skua.Core.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Skua.Shared.Avalonia.Services;

/// <summary>
/// Named option profiles for a script. Each profile is its own options file (the storage name passed to
/// <c>IScriptManager.OverrideStorage</c>); "Default" is the script's own options file. Also remembers which
/// profile each account last chose for each script. Every client process shares one JSON file, so each change
/// re-reads it under an exclusive lock.
/// </summary>
public static class ScriptOptionProfiles
{
    public const string DefaultProfileName = "Default";

    /// <summary>Saved/passed value meaning "the script's own Default options".</summary>
    public const string DefaultValue = "default";

    /// <summary>Client argument naming the profile (storage or <see cref="DefaultValue"/>) a launched client uses.</summary>
    public const string LaunchArgument = "--script-options-profile";

    /// <summary>The OverrideStorage for a profile value: null for Default (the script's own options file).</summary>
    public static string? StorageFor(string? value) =>
        string.IsNullOrEmpty(value) || value == DefaultValue ? null : value;

    /// <summary>
    /// Opens the options window of <paramref name="scriptPath"/> for a profile value (Default or a profile's
    /// storage). With <paramref name="copyFromValue"/>, a profile without an options file first gets a copy of that
    /// profile's file. Restores OverrideStorage to null afterwards, as the Manager's other option editors do.
    /// </summary>
    public static async Task ConfigureAsync(IScriptManager scriptManager, IDialogService dialogService, string scriptPath, string? value, string? copyFromValue = null)
    {
        try
        {
            scriptManager.SetLoadedScript(scriptPath);
            object? compiled = await Task.Run(() => scriptManager.Compile(File.ReadAllText(scriptPath)));
            if (compiled is null)
            {
                dialogService.ShowMessageBox("Failed to compile script for configuration.", "Script Error");
                return;
            }

            string? storage = StorageFor(value);
            if (copyFromValue is not null && storage is not null && !File.Exists(OptionsFile(storage)))
            {
                scriptManager.OverrideStorage = StorageFor(copyFromValue);
                scriptManager.LoadScriptConfig(compiled);
                string? source = scriptManager.Config?.OptionsFile;
                if (!string.IsNullOrWhiteSpace(source) && File.Exists(source))
                    File.Copy(source, OptionsFile(storage));
            }

            scriptManager.OverrideStorage = storage;
            scriptManager.LoadScriptConfig(compiled);
            if (scriptManager.Config is { } config && (config.Options.Count > 0 || config.MultipleOptions.Count > 0))
                config.Configure();
            else
                dialogService.ShowMessageBox("The loaded script has no options to configure.", "No Options");
        }
        catch (Exception ex)
        {
            dialogService.ShowMessageBox($"Script cannot be configured as it has compilation errors:\n{ex.Message}", "Script Error");
        }
        finally
        {
            scriptManager.OverrideStorage = null;
        }
    }

    private static readonly string FilePath = Path.Combine(ClientFileSources.SkuaOptionsDIR, "script_option_profiles.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public sealed class Profile
    {
        public string Name { get; set; } = string.Empty;
        public string Storage { get; set; } = string.Empty;
    }

    private sealed class Data
    {
        // Key: script file name (e.g. "ArmyLR.cs").
        public Dictionary<string, List<Profile>> Scripts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        // Key: "<hashed account>|<script file name>"; value: the chosen profile's storage.
        public Dictionary<string, string> Selections { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public static string ScriptKey(string scriptPath) => Path.GetFileName(scriptPath);

    public static List<Profile> GetProfiles(string scriptKey)
    {
        Data data = Read();
        return data.Scripts.TryGetValue(scriptKey, out List<Profile>? profiles) ? profiles.ToList() : new();
    }

    public static Profile? Create(string scriptKey, string name)
    {
        Profile? created = null;
        Update(data =>
        {
            List<Profile> profiles = GetOrAdd(data, scriptKey);
            if (IsTaken(profiles, name, null))
                return;

            string baseName = Path.GetFileNameWithoutExtension(scriptKey);
            foreach (char invalid in Path.GetInvalidFileNameChars())
                baseName = baseName.Replace(invalid, '_');
            created = new Profile { Name = name, Storage = $"Profile_{baseName}_{Guid.NewGuid().ToString("N")[..8]}" };
            profiles.Add(created);
        });
        return created;
    }

    public static bool Rename(string scriptKey, string storage, string newName)
    {
        bool renamed = false;
        Update(data =>
        {
            List<Profile> profiles = GetOrAdd(data, scriptKey);
            Profile? profile = profiles.FirstOrDefault(p => p.Storage == storage);
            if (profile is null || IsTaken(profiles, newName, storage))
                return;
            profile.Name = newName;
            renamed = true;
        });
        return renamed;
    }

    public static void Delete(string scriptKey, string storage)
    {
        Update(data =>
        {
            if (data.Scripts.TryGetValue(scriptKey, out List<Profile>? profiles))
                profiles.RemoveAll(p => p.Storage == storage);
            foreach (string key in data.Selections.Where(kv => kv.Value == storage).Select(kv => kv.Key).ToList())
                data.Selections.Remove(key);
        });

        try
        {
            string optionsFile = OptionsFile(storage);
            if (File.Exists(optionsFile))
                File.Delete(optionsFile);
        }
        catch { }
    }

    /// <summary>The storage of the profile the account last chose for the script, or null for Default.</summary>
    public static string? GetSelection(string username, string scriptKey)
    {
        Data data = Read();
        if (!data.Selections.TryGetValue(SelectionKey(username, scriptKey), out string? storage))
            return null;
        // A deleted profile falls back to Default.
        return data.Scripts.TryGetValue(scriptKey, out List<Profile>? profiles) && profiles.Any(p => p.Storage == storage) ? storage : null;
    }

    public static void SetSelection(string username, string scriptKey, string? storage)
    {
        Update(data =>
        {
            string key = SelectionKey(username, scriptKey);
            if (string.IsNullOrEmpty(storage))
                data.Selections.Remove(key);
            else
                data.Selections[key] = storage;
        });
    }

    public static string OptionsFile(string storage) => Path.Combine(ClientFileSources.SkuaOptionsDIR, $"{storage}.cfg");

    private static bool IsTaken(List<Profile> profiles, string name, string? exceptStorage) =>
        name.Equals(DefaultProfileName, StringComparison.OrdinalIgnoreCase)
        || profiles.Any(p => p.Storage != exceptStorage && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static List<Profile> GetOrAdd(Data data, string scriptKey)
    {
        if (!data.Scripts.TryGetValue(scriptKey, out List<Profile>? profiles))
            data.Scripts[scriptKey] = profiles = new();
        return profiles;
    }

    // The account name is stored hashed so the file doesn't list the user's logins.
    private static string SelectionKey(string username, string scriptKey) =>
        $"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(username.Trim().ToUpperInvariant())))[..16]}|{scriptKey}";

    private static Data Read()
    {
        try
        {
            if (!File.Exists(FilePath))
                return new();
            using FileStream stream = OpenWithRetry(FileMode.Open, FileAccess.Read, FileShare.Read);
            return Deserialize(stream);
        }
        catch
        {
            return new();
        }
    }

    private static void Update(Action<Data> change)
    {
        Directory.CreateDirectory(ClientFileSources.SkuaOptionsDIR);
        using FileStream stream = OpenWithRetry(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Data data = stream.Length > 0 ? Deserialize(stream) : new();
        change(data);
        stream.SetLength(0);
        JsonSerializer.Serialize(stream, data, JsonOptions);
    }

    private static Data Deserialize(Stream stream)
    {
        try
        {
            Data? data = JsonSerializer.Deserialize<Data>(stream);
            if (data is null)
                return new();
            // Restore case-insensitive keys, which deserialization doesn't keep.
            data.Scripts = new(data.Scripts ?? new(), StringComparer.OrdinalIgnoreCase);
            data.Selections = new(data.Selections ?? new(), StringComparer.OrdinalIgnoreCase);
            return data;
        }
        catch (JsonException)
        {
            return new();
        }
    }

    private static FileStream OpenWithRetry(FileMode mode, FileAccess access, FileShare share)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(FilePath, mode, access, share);
            }
            catch (IOException) when (attempt < 40)
            {
                Thread.Sleep(50);
            }
        }
    }
}
