using Newtonsoft.Json;
using Skua.Core.Models.Items;
using Skua.Core.Models.Quests;

namespace Skua.Core.Services;

/// <summary>
/// Reads quest data files. The file is around 20 MB, so it is parsed once and kept until it changes.
/// </summary>
/// <remarks>
/// Ownership: every load returns its own quests (and their requirement and reward lists and items), so a reader may
/// change what it got without changing what other readers, or the next load, see. Only the strings are shared: they
/// are most of the memory and cannot be changed.
/// </remarks>
internal static class QuestDataFile
{
    private static readonly object _lock = new();
    private static (string Path, DateTime Modified, long Length, List<QuestData> Quests)? _last;

    /// <returns>The caller's own copy of the quests, empty when the file holds none.</returns>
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

            return last.Quests.ConvertAll(Copy);
        }
    }

    private static readonly Func<object, object> _memberwiseClone = typeof(object)
        .GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .CreateDelegate<Func<object, object>>();

    // Quests and items hold only numbers and strings besides these lists, so a field-by-field copy of each is enough.
    private static QuestData Copy(QuestData quest)
    {
        QuestData copy = (QuestData)_memberwiseClone(quest);
        copy.AcceptRequirements = quest.AcceptRequirements?.ConvertAll(CopyItem)!;
        copy.Requirements = quest.Requirements?.ConvertAll(CopyItem)!;
        copy.Rewards = quest.Rewards?.ConvertAll(CopyItem)!;
        copy.SimpleRewards = quest.SimpleRewards?.ConvertAll(r => (SimpleReward)_memberwiseClone(r))!;
        return copy;
    }

    private static ItemBase CopyItem(ItemBase item) => (ItemBase)_memberwiseClone(item);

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
