using System.Globalization;
using Newtonsoft.Json;
using Skua.Core.Models;

namespace Skua.Plugin.AuraTracker;

/// <summary>
/// The tracker's own settings (overlay on or off, panel positions, filters, pins, group order), kept in
/// plugins/options/AuraTracker.json so the plugin adds nothing to the client's settings.
/// </summary>
public sealed class AuraTrackerSettings
{
    private readonly string _file = Path.Combine(ClientFileSources.SkuaPluginsDIR, "options", "AuraTracker.json");
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _values;

    public AuraTrackerSettings()
    {
        Dictionary<string, string>? loaded = null;
        try
        {
            if (File.Exists(_file))
                loaded = JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(_file));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // An unreadable file starts over with the defaults.
        }
        _values = loaded ?? new Dictionary<string, string>();
    }

    public T Get<T>(string key, T defaultValue)
    {
        string? raw;
        lock (_gate)
        {
            if (!_values.TryGetValue(key, out raw) || raw is null)
                return defaultValue;
        }
        try
        {
            return (T)Convert.ChangeType(raw, typeof(T), CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
        {
            return defaultValue;
        }
    }

    public void Set<T>(string key, T value)
    {
        lock (_gate)
        {
            _values[key] = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                // Written beside the file and swapped in whole: a write cut short never leaves half a file.
                string temp = _file + ".tmp";
                File.WriteAllText(temp, JsonConvert.SerializeObject(_values, Formatting.Indented));
                File.Move(temp, _file, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Kept for this session; the next change tries the file again.
            }
        }
    }
}
