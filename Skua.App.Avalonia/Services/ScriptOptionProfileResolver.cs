using Skua.Core.Interfaces;
using Skua.Shared.Avalonia.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Skua.App.Avalonia.Services;

public class ScriptOptionProfileResolver : IScriptOptionProfileResolver
{
    private readonly Lazy<IScriptServers> _servers;
    private readonly Lazy<IScriptPlayer> _player;

    public ScriptOptionProfileResolver(Lazy<IScriptServers> servers, Lazy<IScriptPlayer> player)
    {
        _servers = servers;
        _player = player;
    }

    public string? CurrentAccount
    {
        get
        {
            try
            {
                // The logged in account first: the cached login stays the one the client was launched with, even
                // after the user logs in with another account by hand. It still names the account while disconnected.
                IScriptPlayer player = _player.Value;
                if (player.LoggedIn && player.Username is { } username && !string.IsNullOrWhiteSpace(username) && username != "loginInfo.strUsername")
                    return username;
                return string.IsNullOrWhiteSpace(_servers.Value.CachedUsername) ? null : _servers.Value.CachedUsername;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[ScriptOptionProfiles] Could not read the current account: {ex.Message}");
                return null;
            }
        }
    }

    public string? GetStorage(string scriptPath)
    {
        string? username = CurrentAccount;
        return username is null || string.IsNullOrWhiteSpace(scriptPath)
            ? null
            : ScriptOptionProfiles.GetSelection(username, ScriptOptionProfiles.ScriptKey(scriptPath));
    }

    public bool? CanUse(string scriptPath, string storage)
    {
        if (!ScriptOptionProfiles.IsProfileStorage(storage))
            return true;
        if (!ScriptOptionProfiles.TryGetProfiles(ScriptOptionProfiles.ScriptKey(scriptPath), out List<ScriptOptionProfiles.Profile> profiles))
            return null;
        return profiles.Any(p => p.Storage.Equals(storage, StringComparison.OrdinalIgnoreCase));
    }

    public string GetName(string scriptPath, string storage) =>
        ScriptOptionProfiles.GetProfiles(ScriptOptionProfiles.ScriptKey(scriptPath)).FirstOrDefault(p => p.Storage == storage)?.Name ?? storage;
}
