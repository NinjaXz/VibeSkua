using Newtonsoft.Json;
using Skua.Core.Interfaces;

namespace Skua.Core.Flash;

/// <summary>
/// Reads a big game list (bank, inventory, quests) without making Flash write the whole list as JSON every time.
/// The game works out a short stamp of the list, on every read, and only sends the list when the stamp is not the one of
/// the copy kept here. So a read is never older than the game, and an unchanged list costs the game's UI thread almost nothing.
/// </summary>
internal sealed class FlashListReader
{
    private sealed record Copy(string Stamp, string Json);

    private readonly string _path;
    private readonly string _kind;
    // Swapped whole: reads come from several threads. The copy is only a hint for the game: a read returns it only after the
    // game confirmed that its stamp is the current one, so a copy that lost a race costs one full send, never a stale read.
    // No lock: Flash calls are handed to the UI thread, and a lock held across one could deadlock with a read made there.
    private Copy? _copy;

    /// <param name="path">Path of the list in the game.</param>
    /// <param name="kind">Which fields make the stamp: "items" or "quests" (see World.getListIfChanged in the AS3 client).</param>
    public FlashListReader(string path, string kind)
    {
        _path = path;
        _kind = kind;
    }

    /// <summary>The list as JSON, as current as a direct read; null or empty when the read failed.</summary>
    public string? ReadJson(IFlashUtil flash)
    {
        Copy? copy = Volatile.Read(ref _copy);
        string? result = flash.Call("getListIfChanged", _path, _kind, copy?.Stamp ?? string.Empty);
        if (result == "=" && copy is not null)
            return copy.Json;

        int split = result?.IndexOf('|') ?? -1;
        if (split <= 0)
            return flash.GetGameObject(_path); // the stamp could not be made: read the list the direct way

        string json = result![(split + 1)..];
        // Kept only if no other read replaced the copy meanwhile, so an answer that arrives late never replaces a newer one.
        Interlocked.CompareExchange(ref _copy, new Copy(result[..split], json), copy);
        return json;
    }

    /// <summary>
    /// Drops the kept copy when it holds <paramref name="json"/>, which the caller could not parse (a cut answer, say):
    /// otherwise every later read would get "=" and the same broken list. The next read then gets the full list again.
    /// </summary>
    public void Forget(string json)
    {
        Copy? copy = Volatile.Read(ref _copy);
        if (copy is not null && ReferenceEquals(copy.Json, json))
            Interlocked.CompareExchange(ref _copy, null, copy);
    }
}

/// <summary>
/// A <see cref="FlashListReader"/> that also keeps the parsed items. Every read gives its own list and its own items, as a
/// direct read does, so a script that changes them doesn't change what the next read returns.
/// </summary>
internal sealed class FlashItemsReader<T> where T : class
{
    private sealed record Parsed(string Json, List<T> Items);

    private readonly FlashListReader _reader;
    private readonly Func<T, T> _clone;
    private volatile Parsed? _parsed;

    public FlashItemsReader(string path, Func<T, T> clone)
    {
        _reader = new(path, "items");
        _clone = clone;
    }

    /// <summary>The items, or null when nothing came back. Throws when what came back can't be parsed.</summary>
    public List<T>? Read(IFlashUtil flash)
    {
        string? json = _reader.ReadJson(flash);
        if (string.IsNullOrWhiteSpace(json) || json is "null" or "undefined")
            return null;

        Parsed? parsed = _parsed;
        if (parsed is null || !ReferenceEquals(parsed.Json, json))
        {
            List<T> parsedItems;
            try
            {
                parsedItems = JsonConvert.DeserializeObject<List<T>>(json) ?? new();
            }
            catch
            {
                _reader.Forget(json);
                throw;
            }
            _parsed = parsed = new(json, parsedItems);
        }

        List<T> items = new(parsed.Items.Count);
        foreach (T item in parsed.Items)
            items.Add(item is null ? item! : _clone(item));
        return items;
    }
}
