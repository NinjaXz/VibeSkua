using System.Text.Json;

namespace Skua.Core.Models;

/// <summary>
/// Reads one value straight from Skua.settings.json, without the settings service: for choices needed before the
/// services start (how windows are drawn, which client to launch) and for choices another VibeSkua process may have
/// changed since this one loaded its settings.
/// </summary>
public static class SettingsFileReader
{
    /// <summary>The value of <paramref name="key"/> in <paramref name="section"/> ("shared", "client" or "manager"), or <paramref name="defaultValue"/> when it is missing or unreadable.</summary>
    public static bool ReadBool(string section, string key, bool defaultValue = false)
    {
        try
        {
            string path = ClientFileSources.SkuaSettingsDIR;
            if (!File.Exists(path))
                return defaultValue;
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using JsonDocument document = JsonDocument.Parse(stream);
            // TryGetProperty throws on anything but an object, and a damaged file must not stop the app from starting
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty(section, out JsonElement part)
                && part.ValueKind == JsonValueKind.Object
                && part.TryGetProperty(key, out JsonElement value)
                && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return value.GetBoolean();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return defaultValue;
    }
}
