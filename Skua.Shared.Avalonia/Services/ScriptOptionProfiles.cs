using CommunityToolkit.Mvvm.Messaging;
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

    /// <summary>Sent on <see cref="WeakReferenceMessenger.Default"/> after this process changed a script's profiles.</summary>
    public sealed record ProfilesChangedMessage(string ScriptKey);

    /// <summary>
    /// True when a saved value means "no profile chosen": the item keeps the options storage of its own (a queue
    /// item, squad, member or schedule step). Distinct from <see cref="DefaultValue"/>, the script's own options.
    /// </summary>
    public static bool IsOwnOptions(string? value) => string.IsNullOrWhiteSpace(value);

    /// <summary>
    /// The options storage a profile value stands for when used with <paramref name="scriptPath"/>: null for Default
    /// (the script's own options file), otherwise the storage of a profile that exists and belongs to that script.
    /// Any other value (a deleted profile, another script's, or anything else an imported playlist or queue may hold)
    /// also gives null, with <paramref name="problem"/> saying why; so does every profile while the list can't be read,
    /// because nothing else says which script a profile belongs to.
    /// </summary>
    public static string? Resolve(string scriptPath, string? value, out string? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(value) || value == DefaultValue)
            return null;
        if (!IsValidStorage(value))
        {
            problem = $"The options profile \"{value}\" is not a valid profile; using the Default options.";
            return null;
        }

        bool listKnown = TryGetProfiles(ScriptKey(scriptPath), out List<Profile> profiles);
        if (profiles.FirstOrDefault(p => p.Storage.Equals(value, StringComparison.OrdinalIgnoreCase)) is { } profile)
            return profile.Storage;
        problem = listKnown
            ? $"The options profile \"{value}\" does not exist for {Path.GetFileName(scriptPath)} (it may have been deleted); using the Default options."
            : $"The options profile \"{value}\" could not be checked for {Path.GetFileName(scriptPath)} (the profiles file can't be read); using the Default options.";
        return null;
    }

    /// <summary>As <see cref="Resolve(string, string?, out string?)"/>, writing the problem to the trace log.</summary>
    public static string? Resolve(string scriptPath, string? value)
    {
        string? storage = Resolve(scriptPath, value, out string? problem);
        if (problem is not null)
            Trace.WriteLine($"[ScriptOptionProfiles] {problem}");
        return storage;
    }

    /// <summary>True for a storage named by <see cref="Create"/>, as opposed to a queue's own options storage.</summary>
    public static bool IsProfileStorage(string storage) => storage.StartsWith("Profile_", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a plain file name, so "&lt;storage&gt;.cfg" always lands directly inside the options folder.</summary>
    public static bool IsValidStorage(string? storage) =>
        !string.IsNullOrWhiteSpace(storage)
        && storage.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && storage.Trim('.', ' ').Length > 0
        && string.Equals(Path.GetDirectoryName(Path.GetFullPath(OptionsPath(storage))), Path.GetFullPath(ClientFileSources.SkuaOptionsDIR), StringComparison.OrdinalIgnoreCase);

    // Only makes a new storage recognizable; scripts with the same file name share it, so it never says whose it is.
    private static string StoragePrefix(string script)
    {
        string baseName = Path.GetFileNameWithoutExtension(script);
        foreach (char invalid in Path.GetInvalidFileNameChars())
            baseName = baseName.Replace(invalid, '_');
        return $"Profile_{baseName}_";
    }

    /// <summary>
    /// Opens the options window of <paramref name="scriptPath"/> for a profile value (Default or a profile's
    /// storage). With <paramref name="copyFromValue"/>, a profile without an options file first gets a copy of that
    /// profile's file.
    /// </summary>
    public static Task ConfigureAsync(IScriptManager scriptManager, IDialogService dialogService, string scriptPath, string? value, string? copyFromValue = null) =>
        ConfigureStorageAsync(scriptManager, dialogService, scriptPath,
            Resolve(scriptPath, value),
            copyFromValue is not null,
            copyFromValue is null ? null : Resolve(scriptPath, copyFromValue));

    /// <summary>
    /// Opens the options window of <paramref name="scriptPath"/> for an options storage (null = the script's own).
    /// With <paramref name="copyFromSource"/>, a storage without an options file first gets a copy of
    /// <paramref name="sourceStorage"/>'s; an existing file is never overwritten. The manager's loaded script and
    /// OverrideStorage are put back afterwards, also when this fails.
    /// </summary>
    public static async Task ConfigureStorageAsync(IScriptManager scriptManager, IDialogService dialogService, string scriptPath, string? storage, bool copyFromSource = false, string? sourceStorage = null)
    {
        string previousScript = scriptManager.LoadedScript;
        string? previousOverride = scriptManager.OverrideStorage;
        bool switchScript = !string.Equals(previousScript, scriptPath, StringComparison.OrdinalIgnoreCase);
        try
        {
            // Compile resolves the script's includes relative to the loaded script.
            if (switchScript)
                scriptManager.SetLoadedScript(scriptPath);
            object? compiled = await Task.Run(() => scriptManager.Compile(File.ReadAllText(scriptPath)));
            if (compiled is null)
            {
                dialogService.ShowMessageBox("Failed to compile script for configuration.", "Script Error");
                return;
            }

            if (copyFromSource && storage is not null && !File.Exists(OptionsFile(storage)))
            {
                scriptManager.OverrideStorage = sourceStorage;
                scriptManager.LoadScriptConfig(compiled);
                string? source = scriptManager.Config?.OptionsFile;
                if (!string.IsNullOrWhiteSpace(source) && File.Exists(source))
                    File.Copy(source, OptionsFile(storage), overwrite: false);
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
            // The script first: loading another script drops the override (see IScriptManager.SetLoadedScript).
            // A script something else loaded meanwhile is left alone, and so is its override.
            if (string.Equals(scriptManager.LoadedScript, scriptPath, StringComparison.OrdinalIgnoreCase))
            {
                if (switchScript)
                    scriptManager.SetLoadedScript(previousScript);
                scriptManager.OverrideStorage = previousOverride;
            }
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

    // File name -> key of the only script under the Scripts folder with that file name, or NoLegacyOwner when none or
    // several have it. Walked once per file name per process; a failed walk is not cached.
    private static readonly ConcurrentDictionary<string, string> LegacyOwners = new(StringComparer.OrdinalIgnoreCase);

    // Never a script's key.
    private const string NoLegacyOwner = "";

    // Profiles and selections saved before keys held the folder used the file name alone ("Farm.cs"). Such an entry
    // has exactly one owner: the only script with that file name under the Scripts folder. Returns the legacy key
    // when this script is that owner, otherwise null; with several "Farm.cs" none of them claims it, so the entry
    // is never shared. (A script at the root of the Scripts folder has the legacy key as its own key.)
    private static string? LegacyKeyFor(string scriptKey)
    {
        string fileName = Path.GetFileName(scriptKey);
        if (fileName.Length == 0 || fileName == scriptKey)
            return null;
        string owner = LegacyOwners.TryGetValue(fileName, out string? cached) ? cached : FindLegacyOwner(fileName);
        return string.Equals(owner, scriptKey, StringComparison.OrdinalIgnoreCase) ? fileName : null;
    }

    private static string FindLegacyOwner(string fileName)
    {
        try
        {
            if (!Directory.Exists(ClientFileSources.SkuaScriptsDIR))
                return NoLegacyOwner;
            string[] matches = Directory.EnumerateFiles(ClientFileSources.SkuaScriptsDIR, fileName, SearchOption.AllDirectories)
                .Where(path => string.Equals(Path.GetFileName(path), fileName, StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .ToArray();
            string owner = matches.Length == 1 ? ScriptKey(matches[0]) : NoLegacyOwner;
            LegacyOwners[fileName] = owner;
            return owner;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"[ScriptOptionProfiles] Could not look for scripts named {fileName}: {ex.Message}");
            return NoLegacyOwner;
        }
    }

    private static List<Profile>? FindProfiles(Data data, string scriptKey)
    {
        if (data.Scripts.TryGetValue(scriptKey, out List<Profile>? profiles))
            return profiles;
        return LegacyKeyFor(scriptKey) is { } legacyKey && data.Scripts.TryGetValue(legacyKey, out profiles) ? profiles : null;
    }

    public static List<Profile> GetProfiles(string scriptKey)
    {
        TryGetProfiles(scriptKey, out List<Profile> profiles);
        return profiles;
    }

    /// <summary>
    /// The script's profiles. False (and an empty list) when the profiles file can't be read or parsed, which says
    /// nothing about which profiles exist.
    /// </summary>
    public static bool TryGetProfiles(string scriptKey, out List<Profile> profiles)
    {
        bool readable = TryRead(out Data data);
        profiles = FindProfiles(data, scriptKey)?.ToList() ?? new();
        return readable;
    }

    public static Profile? Create(string scriptKey, string name)
    {
        Profile? created = null;
        Update(data =>
        {
            List<Profile> profiles = GetOrAdd(data, scriptKey);
            if (IsTaken(profiles, name, null))
                return;

            // The storage names the profile's options file, so it must not be one another profile already uses.
            string storage;
            do
                storage = StoragePrefix(scriptKey) + Guid.NewGuid().ToString("N")[..8];
            while (data.Scripts.Values.Any(list => list.Any(p => p.Storage.Equals(storage, StringComparison.OrdinalIgnoreCase)))
                   || File.Exists(OptionsFile(storage)));
            created = new Profile { Name = name, Storage = storage };
            profiles.Add(created);
        });
        if (created is not null)
            NotifyChanged(scriptKey);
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
        if (renamed)
            NotifyChanged(scriptKey);
        return renamed;
    }

    private static void NotifyChanged(string scriptKey) =>
        WeakReferenceMessenger.Default.Send(new ProfilesChangedMessage(scriptKey));

    public static void Delete(string scriptKey, string storage)
    {
        bool deleted = false;
        Update(data =>
        {
            deleted = FindProfiles(data, scriptKey)?.RemoveAll(p => p.Storage == storage) > 0;
            if (!deleted)
                return;
            foreach (string key in data.Selections.Where(kv => kv.Value == storage).Select(kv => kv.Key).ToList())
                data.Selections.Remove(key);
        });
        // Only a file that belonged to one of this script's profiles may be removed.
        if (!deleted)
            return;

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
        NotifyChanged(scriptKey);
    }

    /// <summary>The storage of the profile the account last chose for the script, or null for Default.</summary>
    public static string? GetSelection(string username, string scriptKey)
    {
        TryRead(out Data data);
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

    /// <summary>The options file of a storage. Throws for a storage that would be a file outside the options folder.</summary>
    public static string OptionsFile(string storage) =>
        IsValidStorage(storage) ? OptionsPath(storage) : throw new ArgumentException($"\"{storage}\" is not a valid options storage name.", nameof(storage));

    private static string OptionsPath(string storage) => Path.Combine(ClientFileSources.SkuaOptionsDIR, $"{storage}.cfg");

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

    // False when the file exists but can't be read or parsed; data is then empty, so callers show Default only
    // rather than fail.
    private static bool TryRead(out Data data)
    {
        try
        {
            data = ReadFile(out bool unparsable);
            return !unparsable;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[ScriptOptionProfiles] Could not read {FilePath}: {ex.Message}");
            data = new();
            return false;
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
        // The lock can be held through several other clients' changes in a row (each one flushed to disk), as when many
        // clients start a script at once, so it is waited for longer than a single file operation.
        using FileStream lockStream = WithRetry(() => new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None), LockAttempts);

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

    // Restores the case-insensitive keys, which deserialization doesn't keep (merging keys that differ only in
    // case), and leaves out entries nothing can use: nulls, and storages that aren't a file in the options folder.
    private static Data Normalize(Data loaded)
    {
        Data data = new();
        foreach ((string key, List<Profile>? profiles) in loaded.Scripts ?? new())
        {
            if (!data.Scripts.TryGetValue(key, out List<Profile>? merged))
                data.Scripts[key] = merged = new();
            foreach (Profile? profile in profiles ?? new())
            {
                if (profile is null || !IsValidStorage(profile.Storage))
                {
                    Trace.WriteLine($"[ScriptOptionProfiles] Ignored an invalid profile of {key} in {FilePath}.");
                    continue;
                }
                if (merged.Any(p => p.Storage.Equals(profile.Storage, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (string.IsNullOrWhiteSpace(profile.Name))
                    profile.Name = profile.Storage;
                merged.Add(profile);
            }
        }
        foreach ((string key, string? storage) in loaded.Selections ?? new())
        {
            if (!string.IsNullOrEmpty(storage))
                data.Selections[key] = storage;
        }
        return data;
    }

    // Null when the stream is not valid profiles JSON.
    private static Data? Deserialize(Stream stream)
    {
        try
        {
            Data? data = JsonSerializer.Deserialize<Data>(stream);
            if (data is null)
                return new();
            return Normalize(data);
        }
        catch (JsonException ex)
        {
            Trace.WriteLine($"[ScriptOptionProfiles] {FilePath} is not valid JSON: {ex.Message}");
            return null;
        }
    }

    // Retries 50 ms apart: about 2 s for one file operation, about 10 s for the lock.
    private const int FileAttempts = 40;
    private const int LockAttempts = 200;

    // Another client may hold the file for a moment (reading, or swapping in its own change).
    private static T WithRetry<T>(Func<T> action, int attempts = FileAttempts)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < attempts)
            {
                Thread.Sleep(50);
            }
        }
    }
}
