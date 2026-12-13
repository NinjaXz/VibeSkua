using Skua.Core.Interfaces;
using Skua.Shared.Avalonia.Services;
using System;
using System.Linq;

namespace Skua.App.Avalonia.Services;

public class ScriptOptionProfileResolver : IScriptOptionProfileResolver
{
    private readonly Lazy<IScriptServers> _servers;

    public ScriptOptionProfileResolver(Lazy<IScriptServers> servers)
    {
        _servers = servers;
    }

    public string? GetStorage(string scriptPath)
    {
        // The cached login, so the account is still known while it is disconnected.
        string? username = _servers.Value.CachedUsername;
        return string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(scriptPath)
            ? null
            : ScriptOptionProfiles.GetSelection(username, ScriptOptionProfiles.ScriptKey(scriptPath));
    }

    public string GetName(string scriptPath, string storage) =>
        ScriptOptionProfiles.GetProfiles(ScriptOptionProfiles.ScriptKey(scriptPath)).FirstOrDefault(p => p.Storage == storage)?.Name ?? storage;
}
