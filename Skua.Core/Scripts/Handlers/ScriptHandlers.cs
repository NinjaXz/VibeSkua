using Skua.Core.Interfaces;

namespace Skua.Core.Scripts;

public class ScriptHandlers : IScriptHandlers
{
    // Scripts register handlers on their own thread while the timer thread runs them: every access is locked and
    // CurrentHandlers hands out a copy, so a registration mid-run no longer breaks the loop.
    private readonly List<IHandler> _currentHandlers = new();
    private readonly object _lock = new();
    public IEnumerable<IHandler> CurrentHandlers { get { lock (_lock) return _currentHandlers.Count == 0 ? Array.Empty<IHandler>() : _currentHandlers.ToArray(); } }
    private volatile int _iHandler;

    public IHandler RegisterHandler(int ticks, Func<IScriptInterface, bool> function, string? name = null!)
    {
        string hName = name ?? _iHandler++.ToString();
        Handler handler = new(hName, ticks, function);
        lock (_lock) _currentHandlers.Add(handler);
        return handler;
    }

    public bool Remove(string name)
    {
        lock (_lock) return _currentHandlers.RemoveAll(h => h.Name == name) > 0;
    }

    public bool Remove(IHandler handler)
    {
        lock (_lock) return _currentHandlers.Remove(handler);
    }

    public bool Remove(List<IHandler> handlers)
    {
        lock (_lock) return _currentHandlers.RemoveAll(h => handlers.Contains(h)) == handlers.Count;
    }

    public void Clear()
    {
        lock (_lock) _currentHandlers.Clear();
    }
}