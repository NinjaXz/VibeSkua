using Skua.Core.Interfaces;
using Skua.Core.Models;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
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
    // Held exclusively while a change reads and replaces FilePath, so changes from several clients never interleave.
    private static readonly string LockPath = FilePath + ".lock";
    private static readonly string TempPath = FilePath + ".tmp";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public sealed class Profile
    {
        public string Name { get; set; } = string.Empty;
        public string Storage { get; set; } = string.Empty;
    }

    private sealed class Data
    {
        // Key: the script key (see ScriptKey, e.g. "Army/ArmyLR.cs"). Files saved before keys held the folder use
        // the bare file name (see LegacyKeyFor).
        public Dictionary<string, List<Profile>> Scripts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        // Key: "<hashed account>|<script key>"; value: the chosen profile's storage.
        public Dictionary<string, string> Selections { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The key profiles are saved under: the script's path inside the Scripts folder ("Army/ArmyLR.cs"), so scripts
    /// with the same file name in different folders keep separate profiles; the full path for a script outside it.
    /// </summary>
    public static string ScriptKey(string scriptPath)
    {
        if (string.IsNullOrWhiteSpace(scriptPath))
            return string.Empty;

        string fullPath = Path.GetFullPath(scriptPath);
        string relative = Path.GetRelativePath(Path.GetFullPath(ClientFileSources.SkuaScriptsDIR), fullPath);
        bool insideScripts = !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar);
        return (insideScripts ? relative : fullPath).Replace('\\', '/');
    }

    // File name -> key of the only script under the Scripts folder with that file name, or null when several
    // scripts share it. Walked once per file name per process; a failed walk is not cached.
    private static readonly ConcurrentDictionary<string, string?> LegacyOwners = new(StringComparer.OrdinalIgnoreCase);

    // Profiles and selections saved before keys held the folder used the file name alone ("Farm.cs"). Such an entry
    // has exactly one owner: the only script with that file name under the Scripts folder. Returns the legacy key
    // when this script is that owner, otherwise null; with several "Farm.cs" none of them claims it, so the entry
    // is never shared. (A script at the root of the Scripts folder has the legacy key as its own key.)
    private static string? LegacyKeyFor(string scriptKey)
    {
        string fileName = Path.GetFileName(scriptKey);
        if (fileName.Length == 0 || fileName == scriptKey)
            return null;
        string? owner = LegacyOwners.TryGetValue(fileName, out string? cached) ? cached : FindLegacyOwner(fileName);
        return string.Equals(owner, scriptKey, StringComparison.OrdinalIgnoreCase) ? fileName : null;
    }

    private static string? FindLegacyOwner(string fileName)
    {
        try
        {
            if (!Directory.Exists(ClientFileSources.SkuaScriptsDIR))
                return null;
            string[] matches = Directory.EnumerateFiles(ClientFileSources.SkuaScriptsDIR, fileName, SearchOption.AllDirectories)
                .Where(path => string.Equals(Path.GetFileName(path), fileName, StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .ToArray();
            string? owner = matches.Length == 1 ? ScriptKey(matches[0]) : null;
            LegacyOwners[fileName] = owner;
            return owner;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"[ScriptOptionProfiles] Could not look for scripts named {fileName}: {ex.Message}");
            return null;
        }
    }

    private static List<Profile>? FindProfiles(Data data, string scriptKey)
    {
        if (data.Scripts.TryGetValue(scriptKey, out List<Profile>? profiles))
            return profiles;
        return LegacyKeyFor(scriptKey) is { } legacyKey && data.Scripts.TryGetValue(legacyKey, out profiles) ? profiles : null;
    }

    public static List<Profile> GetProfiles(string scriptKey) =>
        FindProfiles(Read(), scriptKey)?.ToList() ?? new();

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
            FindProfiles(data, scriptKey)?.RemoveAll(p => p.Storage == storage);
            foreach (string key in data.Selections.Where(kv => kv.Value == storage).Select(kv => kv.Key).ToList())
                data.Selections.Remove(key);
        });

        string optionsFile = OptionsFile(storage);
        try
        {
            if (File.Exists(optionsFile))
                File.Delete(optionsFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The profile is already gone from the list; its unused options file is only left behind.
            Trace.WriteLine($"[ScriptOptionProfiles] Could not delete the options file {optionsFile}: {ex.Message}");
        }
    }

    /// <summary>The storage of the profile the account last chose for the script, or null for Default.</summary>
    public static string? GetSelection(string username, string scriptKey)
    {
        Data data = Read();
        if (!data.Selections.TryGetValue(SelectionKey(username, scriptKey), out string? storage)
            && !(LegacyKeyFor(scriptKey) is { } legacyKey && data.Selections.TryGetValue(SelectionKey(username, legacyKey), out storage)))
            return null;
        // A deleted profile falls back to Default.
        return FindProfiles(data, scriptKey)?.Any(p => p.Storage == storage) == true ? storage : null;
    }

    public static void SetSelection(string username, string scriptKey, string? storage)
    {
        Update(data =>
        {
            string key = SelectionKey(username, scriptKey);
            // This script owns the legacy selection: it moves to the script's own key
            if (LegacyKeyFor(scriptKey) is { } legacyKey)
                data.Selections.Remove(SelectionKey(username, legacyKey));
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

    // A legacy entry (file name only) moves to its owner's key (see LegacyKeyFor) the first time that script's
    // profiles change; after that no other script can reach it.
    private static List<Profile> GetOrAdd(Data data, string scriptKey)
    {
        if (data.Scripts.TryGetValue(scriptKey, out List<Profile>? profiles))
            return profiles;

        if (LegacyKeyFor(scriptKey) is { } legacyKey && data.Scripts.Remove(legacyKey, out profiles))
            data.Scripts[scriptKey] = profiles;
        else
            data.Scripts[scriptKey] = profiles = new();
        return profiles;
    }

    // The account name is stored hashed so the file doesn't list the user's logins.
    private static string SelectionKey(string username, string scriptKey) =>
        $"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(username.Trim().ToUpperInvariant())))[..16]}|{scriptKey}";

    // For display: a file that can't be read shows no profiles (Default only) rather than failing the caller.
    private static Data Read()
    {
        try
        {
            return ReadFile(out _);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[ScriptOptionProfiles] Could not read {FilePath}: {ex.Message}");
            return new();
        }
    }

    // Reads the profiles file; a missing file reads as empty, and so does an unparsable one (unparsable = true).
    // FileShare.Delete lets a writer replace the file while it is being read.
    private static Data ReadFile(out bool unparsable)
    {
        unparsable = false;
        if (!File.Exists(FilePath))
            return new();
        using FileStream stream = WithRetry(() => new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
        Data? data = Deserialize(stream);
        unparsable = data is null;
        return data ?? new();
    }

    // Writes the whole file to a temporary file first and then swaps it in, so a failure part way never leaves the
    // profiles file truncated or half written.
    private static void Update(Action<Data> change)
    {
        Directory.CreateDirectory(ClientFileSources.SkuaOptionsDIR);
        using FileStream lockStream = WithRetry(() => new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));

        Data data = ReadFile(out bool unparsable);
        if (unparsable)
        {
            // This change starts a new file; keep the old one so its profiles can still be recovered by hand.
            string backup = $"{FilePath}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(FilePath, backup, overwrite: true);
            Trace.WriteLine($"[ScriptOptionProfiles] {FilePath} could not be parsed; kept a copy at {backup}.");
        }
        change(data);

        using (FileStream temp = new(TempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(temp, data, JsonOptions);
            temp.Flush(flushToDisk: true);
        }
        WithRetry(() =>
        {
            File.Move(TempPath, FilePath, overwrite: true);
            return true;
        });
    }

    // Null when the stream is not valid profiles JSON.
    private static Data? Deserialize(Stream stream)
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
        catch (JsonException ex)
        {
            Trace.WriteLine($"[ScriptOptionProfiles] {FilePath} is not valid JSON: {ex.Message}");
            return null;
        }
    }

    // Another client may hold the file for a moment (reading, or swapping in its own change).
    private static T WithRetry<T>(Func<T> action)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 40)
            {
                Thread.Sleep(50);
            }
        }
    }
}
