using Skua.Core.Models;
using System.Collections.Specialized;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Skua.Core.Services;

public class UnifiedSettingsService
{
    private readonly string _clientSettingsFile;
    private readonly string _managerSettingsFile;
    private readonly object _lock = new();
    private SettingsRoot _root = SettingsRoot.CreateDefaults();
    private AppRole _currentRole;
    private bool _initialized = false;
    private readonly Mutex _fileMutex;

    public UnifiedSettingsService()
    {
        ClientFileSources.EnsureInitialized();
        _clientSettingsFile = Path.Combine(ClientFileSources.SkuaDIR, "ClientSettings.json");
        _managerSettingsFile = Path.Combine(ClientFileSources.SkuaDIR, "ManagerSettings.json");

        Directory.CreateDirectory(ClientFileSources.SkuaDIR);

        _fileMutex = new Mutex(false, ClientFileSources.GlobalName("VibeSkua.Settings.IO"));
    }

    public void Initialize(AppRole role)
    {
        lock (_lock)
        {
            if (_initialized)
                return;

            _currentRole = role;

            bool mutexAcquired = false;
            try
            {
                mutexAcquired = AcquireFileMutex();
                DeleteLeftoverTempFiles();

                if (!File.Exists(ClientFileSources.SkuaSettingsDIR))
                {
                    if (!MigrateOldSettings())
                    {
                        _root = SettingsRoot.CreateDefaults();
                    }
                }
                else
                {
                    LoadSettings();
                }

                EnsureRoleDefaults();
                _initialized = true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error initializing settings: {ex.Message}");
                _root = SettingsRoot.CreateDefaults();
                _initialized = true;
            }
            finally
            {
                if (mutexAcquired)
                    _fileMutex.ReleaseMutex();
            }
        }
    }

    public bool TryGet<T>(string key, out T? value)
    {
        lock (_lock)
        {
            try
            {
                PropertyInfo? sharedProp = FindPropertyByJsonName(_root.Shared.GetType(), key);
                if (sharedProp != null)
                {
                    object? sharedVal = sharedProp.GetValue(_root.Shared);
                    if (sharedVal is not null && !IsDefaultOrEmpty(sharedVal))
                    {
                        if (typeof(T).IsAssignableFrom(sharedVal.GetType()))
                        {
                            value = (T)sharedVal;
                            return true;
                        }
                    }
                }

                if (_currentRole == AppRole.Manager)
                {
                    PropertyInfo? managerProp = FindPropertyByJsonName(_root.Manager.GetType(), key);
                    if (managerProp != null)
                    {
                        object? managerVal = managerProp.GetValue(_root.Manager);
                        if (managerVal is not null && !IsDefaultOrEmpty(managerVal))
                        {
                            if (typeof(T).IsAssignableFrom(managerVal.GetType()))
                            {
                                value = (T)managerVal;
                                return true;
                            }
                        }
                    }

                    PropertyInfo? clientProp = FindPropertyByJsonName(_root.Client.GetType(), key);
                    if (clientProp != null)
                    {
                        object? clientVal = clientProp.GetValue(_root.Client);
                        if (clientVal is not null && !IsDefaultOrEmpty(clientVal))
                        {
                            if (typeof(T).IsAssignableFrom(clientVal.GetType()))
                            {
                                value = (T)clientVal;
                                return true;
                            }
                        }
                    }
                }
                else
                {
                    PropertyInfo? clientProp = FindPropertyByJsonName(_root.Client.GetType(), key);
                    if (clientProp != null)
                    {
                        object? clientVal = clientProp.GetValue(_root.Client);
                        if (clientVal is not null && !IsDefaultOrEmpty(clientVal))
                        {
                            if (typeof(T).IsAssignableFrom(clientVal.GetType()))
                            {
                                value = (T)clientVal;
                                return true;
                            }
                        }
                    }

                    PropertyInfo? managerProp = FindPropertyByJsonName(_root.Manager.GetType(), key);
                    if (managerProp != null)
                    {
                        object? managerVal = managerProp.GetValue(_root.Manager);
                        if (managerVal is not null && !IsDefaultOrEmpty(managerVal))
                        {
                            if (typeof(T).IsAssignableFrom(managerVal.GetType()))
                            {
                                value = (T)managerVal;
                                return true;
                            }
                        }
                    }
                }

                if (sharedProp != null)
                {
                    object? sVal = sharedProp.GetValue(_root.Shared);
                    if (sVal is not null && typeof(T).IsAssignableFrom(sVal.GetType()))
                    {
                        value = (T)sVal;
                        return true;
                    }
                }
            }
            catch (Exception)
            {
            }

            value = default;
            return false;
        }
    }

    public T? Get<T>(string key)
    {
        TryGet<T>(key, out T? value);
        return value;
    }

    private static bool IsDefaultOrEmpty(object val)
    {
        if (val is string s)
            return string.IsNullOrEmpty(s);
        if (val is StringCollection sc)
            return sc.Count == 0;
        return false;
    }

    public T Get<T>(string key, T defaultValue)
    {
        if (TryGet<T>(key, out T? value) && value is not null)
        {
            if (value is string s && string.IsNullOrEmpty(s) && defaultValue is string defaultStr && !string.IsNullOrEmpty(defaultStr))
                return defaultValue;

            return value;
        }
        return defaultValue;
    }

    /// <summary>
    /// Changes one setting and saves it on top of what is in the file now, so settings other VibeSkua processes
    /// saved are kept. Throws when the file cannot be read or written; the file then keeps its old content.
    /// </summary>
    public void Set<T>(string key, T value)
    {
        lock (_lock)
        {
            bool mutexAcquired = false;
            try
            {
                mutexAcquired = AcquireFileMutex();
                RefreshFromFile();
                SetAndSave(key, value);
            }
            catch (Exception ex) when (IsFileAccessError(ex))
            {
                Console.WriteLine($"Error setting value for key '{key}': {ex.Message}");
                throw new InvalidOperationException($"Failed to save setting '{key}'.", ex);
            }
            finally
            {
                if (mutexAcquired)
                    _fileMutex.ReleaseMutex();
            }
        }
    }

    private void SetAndSave<T>(string key, T value)
    {
        PropertyInfo? sharedProp = FindPropertyByJsonName(_root.Shared.GetType(), key);
        PropertyInfo? clientProp = FindPropertyByJsonName(_root.Client.GetType(), key);
        PropertyInfo? managerProp = FindPropertyByJsonName(_root.Manager.GetType(), key);

        object? previousSharedValue = sharedProp?.GetValue(_root.Shared);
        object? previousClientValue = clientProp?.GetValue(_root.Client);
        object? previousManagerValue = managerProp?.GetValue(_root.Manager);

        try
        {
            sharedProp?.SetValue(_root.Shared, value);
            clientProp?.SetValue(_root.Client, value);
            managerProp?.SetValue(_root.Manager, value);

            SaveSettings();
        }
        catch (Exception ex)
        {
            // Keep the in-memory settings consistent with the last successfully persisted state.
            sharedProp?.SetValue(_root.Shared, previousSharedValue);
            clientProp?.SetValue(_root.Client, previousClientValue);
            managerProp?.SetValue(_root.Manager, previousManagerValue);

            Console.WriteLine($"Error setting value for key '{key}': {ex.Message}");
            throw new InvalidOperationException($"Failed to save setting '{key}'.", ex);
        }
    }

    public SharedSettings GetShared()
    {
        return _root.Shared;
    }

    public ClientSettings GetClient()
    {
        return _root.Client;
    }

    public ManagerSettings GetManager()
    {
        return _root.Manager;
    }

    private bool MigrateOldSettings()
    {
        try
        {
            bool clientExists = File.Exists(_clientSettingsFile);
            bool managerExists = File.Exists(_managerSettingsFile);

            if (!clientExists && !managerExists)
                return false;

            SettingsRoot newRoot = SettingsRoot.CreateDefaults();

            if (clientExists && managerExists)
            {
                Dictionary<string, object> clientData = LoadOldFile(_clientSettingsFile);
                Dictionary<string, object> managerData = LoadOldFile(_managerSettingsFile);

                MergeClientSettings(newRoot, clientData);
                MergeManagerSettings(newRoot, managerData);
                MergeSharedSettings(newRoot, managerData);
            }
            else if (clientExists)
            {
                Dictionary<string, object> clientData = LoadOldFile(_clientSettingsFile);
                MergeClientSettings(newRoot, clientData);
                MergeSharedSettings(newRoot, clientData);
            }
            else
            {
                Dictionary<string, object> managerData = LoadOldFile(_managerSettingsFile);
                MergeManagerSettings(newRoot, managerData);
                MergeSharedSettings(newRoot, managerData);
            }

            _root = newRoot;
            SaveSettings();

            string backupFile = ClientFileSources.SkuaSettingsDIR + ".bak";
            if (File.Exists(ClientFileSources.SkuaSettingsDIR) && !File.Exists(backupFile))
            {
                try { File.Copy(ClientFileSources.SkuaSettingsDIR, backupFile, overwrite: false); } catch { }
            }

            if (clientExists)
            {
                try { File.Delete(_clientSettingsFile); } catch { }
            }
            if (managerExists)
            {
                try { File.Delete(_managerSettingsFile); } catch { }
            }

            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Migration failed: {ex.Message}");
            return false;
        }
    }

    private Dictionary<string, object> LoadOldFile(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                string json = File.ReadAllText(filePath);
                JsonSerializerOptions options = GetJsonOptions();
                return JsonSerializer.Deserialize<Dictionary<string, object>>(json, options) ?? new();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error loading old settings file {filePath}: {ex.Message}");
        }

        return new();
    }

    private void MergeClientSettings(SettingsRoot newRoot, Dictionary<string, object> oldData)
    {
        if (oldData.TryGetValue("AnimationFrameRate", out object? val))
            if (int.TryParse(val?.ToString(), out int framerate))
                newRoot.Client.AnimationFrameRate = framerate;

        if (oldData.TryGetValue("CheckAdvanceSkillSetsUpdates", out val))
            if (bool.TryParse(val?.ToString(), out bool check))
                newRoot.Client.CheckAdvanceSkillSetsUpdates = check;

        if (oldData.TryGetValue("AutoUpdateAdvanceSkillSetsUpdates", out val))
            if (bool.TryParse(val?.ToString(), out bool autoUpdate))
                newRoot.Client.AutoUpdateAdvanceSkillSetsUpdates = autoUpdate;

        if (oldData.TryGetValue("AutoUpdateBotScripts", out val))
            if (bool.TryParse(val?.ToString(), out bool autoUpdateScripts))
                newRoot.Client.AutoUpdateBotScripts = autoUpdateScripts;

        if (oldData.TryGetValue("CheckJunkItemsUpdates", out val))
            if (bool.TryParse(val?.ToString(), out bool checkJunk))
                newRoot.Client.CheckJunkItemsUpdates = checkJunk;

        if (oldData.TryGetValue("AutoUpdateJunkItems", out val))
            if (bool.TryParse(val?.ToString(), out bool autoUpdateJunk))
                newRoot.Client.AutoUpdateJunkItems = autoUpdateJunk;

        if (oldData.TryGetValue("CheckBotScriptsUpdates", out val))
            if (bool.TryParse(val?.ToString(), out bool checkScripts))
                newRoot.Shared.CheckBotScriptsUpdates = checkScripts;

        if (oldData.TryGetValue("IgnoreGHAuth", out val))
            if (bool.TryParse(val?.ToString(), out bool ignoreAuth))
                newRoot.Client.IgnoreGHAuth = ignoreAuth;

        if (oldData.TryGetValue("UseLocalVSC", out val))
            if (bool.TryParse(val?.ToString(), out bool useLocal))
                newRoot.Client.UseLocalVSC = useLocal;

        if (oldData.TryGetValue("UserOptions", out val))
            newRoot.Client.UserOptions = ConvertToStringCollection(val);

        if (oldData.TryGetValue("FastTravels", out val))
            newRoot.Client.FastTravels = ConvertToStringCollection(val);

        if (oldData.TryGetValue("DefaultFastTravels", out val))
            newRoot.Client.DefaultFastTravels = ConvertToStringCollection(val);

        if (oldData.TryGetValue("HotKeys", out val))
            newRoot.Client.HotKeys = ConvertToStringCollection(val);

        if (oldData.TryGetValue("UpgradeRequired", out val))
            if (bool.TryParse(val?.ToString(), out bool upgrade))
                newRoot.Client.UpgradeRequired = upgrade;
    }

    private void MergeManagerSettings(SettingsRoot newRoot, Dictionary<string, object> oldData)
    {
        if (oldData.TryGetValue("CheckClientUpdates", out object? val))
            if (bool.TryParse(val?.ToString(), out bool check))
                newRoot.Manager.CheckClientUpdates = check;

        if (oldData.TryGetValue("ChangeLogActivated", out val))
            if (bool.TryParse(val?.ToString(), out bool changeLog))
                newRoot.Manager.ChangeLogActivated = changeLog;

        if (oldData.TryGetValue("syncTheme", out val))
            if (bool.TryParse(val?.ToString(), out bool syncTheme))
                newRoot.Manager.SyncTheme = syncTheme;

        if (oldData.TryGetValue("ManagedAccounts", out val))
            newRoot.Manager.ManagedAccounts = ConvertToAccountDataDictionary(val);

        if (oldData.TryGetValue("LastServer", out val))
            newRoot.Manager.LastServer = val?.ToString() ?? string.Empty;
    }

    private void MergeSharedSettings(SettingsRoot newRoot, Dictionary<string, object> oldData)
    {
        if (oldData.TryGetValue("DefaultBackground", out object? val))
            newRoot.Shared.sBG = val?.ToString() ?? "Generic2.swf";
        else if (oldData.TryGetValue("sBG", out val))
            newRoot.Shared.sBG = val?.ToString() ?? "Generic2.swf";

        if (oldData.TryGetValue("UserThemes", out val))
            newRoot.Shared.UserThemes = ConvertToStringCollection(val);

        if (oldData.TryGetValue("DefaultThemes", out val))
            newRoot.Shared.DefaultThemes = ConvertToStringCollection(val);

        if (oldData.TryGetValue("CurrentTheme", out val))
            newRoot.Shared.CurrentTheme = val?.ToString() ?? "Skua,Dark,#FF607D8B,#FF607D8B,#FF000000,#FF000000,true,4.5,Medium,All";

        if (oldData.TryGetValue("UserGitHubToken", out val))
            newRoot.Shared.UserGitHubToken = val?.ToString() ?? string.Empty;

        if (oldData.TryGetValue("ApplicationVersion", out val))
            newRoot.Shared.ApplicationVersion = val?.ToString() ?? ClientFileSources.AssemblyVersion;

        if (oldData.TryGetValue("CheckBotScriptsUpdates", out val))
            if (bool.TryParse(val?.ToString(), out bool checkScripts))
                newRoot.Shared.CheckBotScriptsUpdates = checkScripts;

        if (oldData.TryGetValue("CustomBackgroundPath", out val))
            newRoot.Shared.CustomBackgroundPath = val?.ToString();
    }

    private System.Collections.Specialized.StringCollection ConvertToStringCollection(object? value)
    {
        StringCollection collection = new();

        if (value == null)
            return collection;

        if (value is StringCollection sc)
            return sc;

        if (value is System.Collections.Specialized.StringCollection syssc)
        {
            foreach (string item in syssc)
                collection.Add(item);
            return collection;
        }

        if (value is JsonElement je)
        {
            try
            {
                List<string>? list = JsonSerializer.Deserialize<List<string>>(je.GetRawText());
                if (list != null)
                {
                    foreach (string item in list)
                        collection.Add(item);
                }
            }
            catch { /* ignored */ }
            return collection;
        }

        if (value is IEnumerable<string> enumerable)
        {
            foreach (string item in enumerable)
                collection.Add(item);
            return collection;
        }

        return collection;
    }

    private const string _legacySeparator = "{=}";
    private readonly string[] _legacyArrSeparator = { _legacySeparator };

    private Dictionary<string, AccountData> ConvertToAccountDataDictionary(object? value)
    {
        Dictionary<string, AccountData> dictionary = new(StringComparer.OrdinalIgnoreCase);

        if (value == null)
            return dictionary;

        if (value is Dictionary<string, AccountData> existing)
            return existing;

        if (value is JsonElement je)
        {
            try
            {
                if (je.ValueKind == JsonValueKind.Array)
                {
                    List<string>? list = JsonSerializer.Deserialize<List<string>>(je.GetRawText());
                    if (list != null)
                    {
                        foreach (string item in list)
                        {
                            if (item.Contains(_legacySeparator))
                            {
                                string[] info = item.Split(_legacyArrSeparator, StringSplitOptions.None);
                                if (info.Length >= 3)
                                {
                                    string displayName = info[0];
                                    string username = info[1];
                                    string password = info[2];
                                    dictionary[username] = new AccountData
                                    {
                                        DisplayName = displayName,
                                        Password = Skua.Core.Utils.CryptoUtils.Decrypt(password),
                                        Tags = new List<string>()
                                    };
                                }
                            }
                        }
                    }
                }
                else if (je.ValueKind == JsonValueKind.Object)
                {
                    JsonSerializerOptions options = GetJsonOptions();
                    Dictionary<string, AccountData>? dict = JsonSerializer.Deserialize<Dictionary<string, AccountData>>(je.GetRawText(), options);
                    if (dict != null)
                        return dict;
                }
            }
            catch { /* ignored */ }
            return dictionary;
        }

        if (value is StringCollection sc)
        {
            foreach (string item in sc)
            {
                if (item.Contains(_legacySeparator))
                {
                    string[] info = item.Split(_legacyArrSeparator, StringSplitOptions.None);
                    if (info.Length >= 3)
                    {
                        string displayName = info[0];
                        string username = info[1];
                        string password = info[2];
                        dictionary[username] = new AccountData
                        {
                            DisplayName = displayName,
                            Password = Skua.Core.Utils.CryptoUtils.Decrypt(password),
                            Tags = new List<string>()
                        };
                    }
                }
            }
            return dictionary;
        }

        return dictionary;
    }

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(ClientFileSources.SkuaSettingsDIR))
            {
                SettingsRoot? loaded = ReadSettingsFile();

                if (loaded != null)
                {
                    _root = loaded;
                    if (CleanupDeprecatedKeys())
                    {
                        // The loaded values are good either way; a failed cleanup save is retried by the next save.
                        try { SaveSettings(); }
                        catch (Exception ex) { Console.WriteLine($"Error saving settings cleanup: {ex.Message}"); }
                    }
                }
                else
                {
                    _root = SettingsRoot.CreateDefaults();
                }
            }
        }
        catch (Exception ex) when (IsFileAccessError(ex))
        {
            // The file is in use, not corrupt: leave it alone. Every save reads it again first, so these defaults
            // never replace it.
            Console.WriteLine($"Settings file could not be read, using defaults for now: {ex.Message}");
            _root = SettingsRoot.CreateDefaults();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error loading settings: {ex.Message}");
            BackupCorruptFile();
            _root = SettingsRoot.CreateDefaults();
        }
    }

    /// <summary>
    /// Takes over the file's current content before a save, so the save does not write back old values or defaults.
    /// Throws when the file cannot be read, or is corrupt and no copy of it could be kept. A corrupt file is set aside and the settings in memory are kept.
    /// Call with the file mutex held.
    /// </summary>
    private void RefreshFromFile()
    {
        if (!File.Exists(ClientFileSources.SkuaSettingsDIR))
            return;

        try
        {
            _root = ReadSettingsFile() ?? _root;
        }
        catch (Exception ex) when (!IsFileAccessError(ex))
        {
            Console.WriteLine($"Settings file is corrupt, kept the current settings: {ex.Message}");
            // The save that follows replaces the file, and it may be the only one holding the user's accounts.
            if (!BackupCorruptFile())
                throw new IOException("The settings file is corrupt and could not be backed up, so it was not replaced.", ex);
        }
    }

    private static bool IsFileAccessError(Exception ex) => ex is IOException or UnauthorizedAccessException;

    // Left by a process that was killed in the middle of a save. Call with the file mutex held: no save is under way then.
    private static void DeleteLeftoverTempFiles()
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(ClientFileSources.SkuaDIR, Path.GetFileName(ClientFileSources.SkuaSettingsDIR) + ".*.tmp"))
                File.Delete(file);
        }
        catch (Exception ex) when (IsFileAccessError(ex))
        {
            Console.WriteLine($"Could not delete leftover temporary settings files: {ex.Message}");
        }
    }

    // Antivirus, sync and backup tools can hold the file for a moment, so a failed access is retried for about a second.
    private static T RetryFileAccess<T>(Func<T> action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (IsFileAccessError(ex) && attempt < 10)
            {
                Thread.Sleep(100);
            }
        }
    }

    /// <summary>
    /// Reads and normalizes the settings file; null when it holds no settings object. Throws on a read or parse
    /// error. Call with the file mutex held.
    /// </summary>
    private SettingsRoot? ReadSettingsFile()
    {
        string json = RetryFileAccess(() => File.ReadAllText(ClientFileSources.SkuaSettingsDIR));
        SettingsRoot? loaded = JsonSerializer.Deserialize<SettingsRoot>(json, GetJsonOptions());
        if (loaded == null)
            return null;

        if (loaded.FormatVersion == 0)
            loaded.FormatVersion = 1;

        loaded.Shared ??= new SharedSettings();
        loaded.Client ??= new ClientSettings();
        loaded.Manager ??= new ManagerSettings();

        loaded.Shared.InitializeDefaults();
        loaded.Client.InitializeDefaults();
        loaded.Manager.InitializeDefaults();
        return loaded;
    }

    private void SaveSettings()
    {
        bool mutexAcquired = false;
        try
        {
            mutexAcquired = AcquireFileMutex();

            // A name of its own, so not even a process that doesn't hold the mutex (an older version, a leftover of
            // a crash) can have its content moved into place by this save.
            string tempFile = $"{ClientFileSources.SkuaSettingsDIR}.{Environment.ProcessId}-{Guid.NewGuid():N}.tmp";
            try
            {
                using (FileStream stream = new(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, _root, GetJsonOptions());
                    // On disk before it replaces the last good file, so a power cut can't leave an empty one.
                    stream.Flush(flushToDisk: true);
                }

                // Replace the destination directly so a failed write does not delete the last good settings file.
                RetryFileAccess(() =>
                {
                    File.Move(tempFile, ClientFileSources.SkuaSettingsDIR, overwrite: true);
                    return true;
                });
            }
            catch
            {
                try { File.Delete(tempFile); } catch { }
                throw;
            }

            // Signal cross-process settings change event
            try
            {
                using EventWaitHandle notifyEvent = new(false, EventResetMode.AutoReset, ClientFileSources.GlobalName("VibeSkua.Settings.Changed"));
                notifyEvent.Set();
            }
            catch { }
        }
        finally
        {
            if (mutexAcquired)
                _fileMutex.ReleaseMutex();
        }
    }

    private void EnsureRoleDefaults()
    {
        if (_currentRole == AppRole.Client)
        {
            _root.Client.InitializeDefaults();
        }
        else if (_currentRole == AppRole.Manager)
        {
            _root.Manager.InitializeDefaults();
        }

        _root.Shared.InitializeDefaults();
    }

    private bool CleanupDeprecatedKeys()
    {
        bool changed = false;

        if (_root.Shared.ExtensionData != null)
        {
            if (_root.Shared.ExtensionData.ContainsKey("DefaultBackground"))
            {
                if (_root.Shared.ExtensionData.TryGetValue("DefaultBackground", out object? oldValue))
                {
                    string? oldBg = oldValue?.ToString();
                    if (!string.IsNullOrEmpty(oldBg) && string.IsNullOrEmpty(_root.Shared.sBG))
                        _root.Shared.sBG = oldBg;
                }
                _root.Shared.ExtensionData.Remove("DefaultBackground");
                changed = true;
            }
        }

        if (_root.Client.ExtensionData != null)
        {
            if (_root.Client.ExtensionData.ContainsKey("CustomBackgroundPath"))
            {
                if (_root.Client.ExtensionData.TryGetValue("CustomBackgroundPath", out object? oldCustomPath))
                {
                    string? customPath = oldCustomPath?.ToString();
                    if (!string.IsNullOrEmpty(customPath) && string.IsNullOrEmpty(_root.Shared.CustomBackgroundPath))
                        _root.Shared.CustomBackgroundPath = customPath;
                }
                _root.Client.ExtensionData.Remove("CustomBackgroundPath");
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>Moves a corrupt settings file aside. False when that failed; the file is then still in place.</summary>
    private static bool BackupCorruptFile()
    {
        try
        {
            if (File.Exists(ClientFileSources.SkuaSettingsDIR))
            {
                // One copy per incident: an earlier copy may be the only one that still holds the user's accounts.
                string backupPath = $"{ClientFileSources.SkuaSettingsDIR}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss-fff}";
                RetryFileAccess(() =>
                {
                    File.Move(ClientFileSources.SkuaSettingsDIR, backupPath, overwrite: false);
                    return true;
                });
            }
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not back up the corrupt settings file: {ex.Message}");
            return false;
        }
    }

    private JsonSerializerOptions GetJsonOptions()
    {
        JsonSerializerOptions options = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = null,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        options.Converters.Add(new StringCollectionJsonConverter());
        options.Converters.Add(new JsonStringEnumConverter());

        return options;
    }

    private System.Reflection.PropertyInfo? FindPropertyByJsonName(Type type, string jsonName)
    {
        PropertyInfo[] properties = type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        foreach (PropertyInfo prop in properties)
        {
            if (prop.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonPropertyNameAttribute), false)
                .FirstOrDefault() is System.Text.Json.Serialization.JsonPropertyNameAttribute jsonAttr && jsonAttr.Name == jsonName)
                return prop;
        }
        return null;
    }

    public void SetApplicationVersion()
    {
        lock (_lock)
        {
            bool mutexAcquired = false;
            try
            {
                mutexAcquired = AcquireFileMutex();
                RefreshFromFile();
                _root.Shared.ApplicationVersion = ClientFileSources.AssemblyVersion;
                SaveSettings();
            }
            catch (Exception ex) when (IsFileAccessError(ex))
            {
                // Not worth failing the startup; the next start saves it again.
                Console.WriteLine($"Error saving the application version: {ex.Message}");
            }
            finally
            {
                if (mutexAcquired)
                    _fileMutex.ReleaseMutex();
            }
        }
    }

    public void ReloadSettings() => TryReloadSettings();

    /// <summary>
    /// Re-reads the settings file so changes other VibeSkua processes saved are seen. On a read or parse error the
    /// settings in memory are kept and false is returned: falling back to defaults here would let the next save
    /// write those defaults over the user's file. A missing file counts as success (memory is all there is).
    /// </summary>
    public bool TryReloadSettings()
    {
        lock (_lock)
        {
            bool mutexAcquired = false;
            try
            {
                mutexAcquired = AcquireFileMutex();
                if (!File.Exists(ClientFileSources.SkuaSettingsDIR))
                    return true;

                SettingsRoot? loaded = ReadSettingsFile();
                if (loaded == null)
                {
                    Console.WriteLine("Error reloading settings: the file holds no settings; kept the current ones.");
                    return false;
                }

                _root = loaded;
                if (CleanupDeprecatedKeys())
                {
                    // The loaded values are good either way; a failed cleanup save is retried by the next save.
                    try { SaveSettings(); }
                    catch (Exception ex) { Console.WriteLine($"Error saving settings cleanup: {ex.Message}"); }
                }
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error reloading settings, kept the current ones: {ex.Message}");
                return false;
            }
            finally
            {
                if (mutexAcquired)
                    _fileMutex.ReleaseMutex();
            }
        }
    }

    /// <summary>
    /// Reloads, changes and saves one setting as a single step under the cross-process file mutex, so a value
    /// several processes edit (a shared list) never loses another process's change made in between. Returns false,
    /// and writes nothing, when the reload fails; false too when the save fails (memory then keeps the old value).
    /// <paramref name="change"/> must return a new value rather than modify the one it is given.
    /// </summary>
    public bool TryUpdate<T>(string key, T defaultValue, Func<T, T> change, out T result)
    {
        result = defaultValue;
        lock (_lock)
        {
            bool mutexAcquired = false;
            try
            {
                mutexAcquired = AcquireFileMutex();
                if (!TryReloadSettings())
                    return false;

                T next = change(Get(key, defaultValue));
                Set(key, next);
                result = next;
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException || IsFileAccessError(ex))
            {
                Console.WriteLine($"Error updating setting '{key}': {ex.Message}");
                result = Get(key, defaultValue);
                return false;
            }
            finally
            {
                if (mutexAcquired)
                    _fileMutex.ReleaseMutex();
            }
        }
    }

    // Held only around reads and writes of one file, so a longer wait means another process is stuck.
    private static readonly TimeSpan FileMutexTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Takes the cross-process file mutex; pair each call with one ReleaseMutex on the same thread. The mutex counts
    /// nested calls of its owner, so a Set that calls SaveSettings never waits for itself. Always taken after _lock.
    /// Throws an IOException, as any other failure to reach the file, when another process does not let go of it.
    /// </summary>
    private bool AcquireFileMutex()
    {
        try
        {
            if (!_fileMutex.WaitOne(FileMutexTimeout))
                throw new IOException("Another VibeSkua process is holding the settings file.");
        }
        catch (AbandonedMutexException)
        {
            // A process exited while holding the mutex; this wait still acquired it. The file itself is whole:
            // saves replace it in one step.
        }
        return true;
    }

    public void Dispose()
    {
        _fileMutex?.Dispose();
    }
}
