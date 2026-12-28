namespace Skua.Core.Utils;

/// <summary>
/// Writes a small status file off the calling thread (a slow disk or a virus scan must not freeze the game), through
/// a temporary file so readers never see half of it. Once closed, no write still going can bring the file back.
/// </summary>
public sealed class StatusFileWriter(string path, Action<string, string>? writeText = null)
{
    private readonly object _gate = new();
    private readonly Action<string, string> _writeText = writeText ?? File.WriteAllText;
    private Task? _write;
    private bool _closed;

    public string Path => path;
    private string TemporaryPath => path + ".tmp";

    /// <summary>The write still going, if any.</summary>
    public Task? PendingWrite => _write;

    /// <summary>Writes <paramref name="text"/> unless a write is still going (that one is skipped) or the writer is closed.</summary>
    public void Write(string text)
    {
        lock (_gate)
        {
            if (_closed || _write is { IsCompleted: false })
                return;
            _write = Task.Run(() =>
            {
                try
                {
                    _writeText(TemporaryPath, text);
                    // Under the same lock as Close: a closed writer never moves its file into place afterwards.
                    lock (_gate)
                    {
                        if (_closed)
                            File.Delete(TemporaryPath);
                        else
                            File.Move(TemporaryPath, path, true);
                    }
                }
                catch { }
            });
        }
    }

    /// <summary>Stops writing, waits up to <paramref name="wait"/> for a write still going, and deletes the files.</summary>
    public void Close(TimeSpan wait)
    {
        Task? write;
        lock (_gate)
        {
            _closed = true;
            write = _write;
        }
        try { write?.Wait(wait); }
        catch { }
        lock (_gate)
        {
            try { File.Delete(path); } catch { }
            try { File.Delete(TemporaryPath); } catch { }
        }
    }
}
