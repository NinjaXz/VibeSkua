namespace Skua.Core.Interfaces;

/// <summary>
/// Finds the options profile an account uses for a script, for starts that don't go through the Script Loader
/// (remote control, automatic restarts).
/// </summary>
public interface IScriptOptionProfileResolver
{
    /// <summary>The account in use: the one logged in, else the one the client logs in with; null when unknown.</summary>
    string? CurrentAccount { get; }

    /// <summary>
    /// The options storage the current account last chose for the script, or null for the script's own (Default) options.
    /// </summary>
    string? GetStorage(string scriptPath);

    /// <summary>The name the user gave the profile with this storage; the storage itself when it isn't a profile.</summary>
    string GetName(string scriptPath, string storage);

    /// <summary>
    /// Whether the script may be started with this storage: true for one of its options profiles and for storages that
    /// aren't profiles (a queue's own options), false for a profile that no longer exists for the script, null when the
    /// profiles can't be read, so nothing says whose it is.
    /// </summary>
    bool? CanUse(string scriptPath, string storage);
}
