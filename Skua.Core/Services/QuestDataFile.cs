using Newtonsoft.Json;
using Skua.Core.Models.Quests;

namespace Skua.Core.Services;

/// <summary>
/// Reads quest data files. The file is around 20 MB, so every reader in the client shares one copy of its quests
/// until the file changes.
/// </summary>
internal static class QuestDataFile
{
    private static readonly object _lock = new();
    private static (string Path, DateTime Modified, long Length, List<QuestData> Quests)? _last;

    /// <returns>A new list of the shared quests, empty when the file holds none.</returns>
    public static List<QuestData> Load(string path)
    {
        lock (_lock)
        {
            FileInfo file = new(path);
            DateTime modified = file.LastWriteTimeUtc;
            long length = file.Length;
            if (_last is not { } last || last.Path != path || last.Modified != modified || last.Length != length)
            {
                _last = null;
                last = (path, modified, length, Read(path));
                _last = last;
            }

            return [.. last.Quests];
        }
    }

    /// <summary>Makes the next load read the file again.</summary>
    public static void Forget()
    {
        lock (_lock)
            _last = null;
    }

    private static List<QuestData> Read(string path)
    {
        using StreamReader stream = new(path);
        using SharedStringReader reader = new(stream);
        return JsonSerializer.CreateDefault().Deserialize<List<QuestData>>(reader) ?? [];
    }

    // The same item names and descriptions repeat across thousands of quests: keep one string for each.
    private sealed class SharedStringReader(TextReader reader) : JsonTextReader(reader)
    {
        private readonly HashSet<string> _strings = new(StringComparer.Ordinal);

        public override object? Value
        {
            get
            {
                if (base.Value is not string text)
                    return base.Value;
                if (_strings.TryGetValue(text, out string? shared))
                    return shared;
                _strings.Add(text);
                return text;
            }
        }
    }
}
