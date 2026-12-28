using System.Diagnostics;
using Skua.Core.Interfaces;

namespace Skua.Core.Utils;

/// <summary>
/// The login, logout and server-change requests a client window receives (Login All, Army Control, the scheduler, the
/// per-tab login). They run off the window thread: logouts one after another, and a login after the logouts sent before it.
/// </summary>
public sealed class SessionCommands
{
    private readonly object _logoutLock = new();
    // The end of the logout chain: done only when every logout sent so far is. Logins are never part of it.
    private Task _lastLogout = Task.CompletedTask;

    /// <summary>
    /// Logs out off the window thread, after the logouts sent before it, failed or not. It never waits for a login: it
    /// may be what stops one that hangs.
    /// </summary>
    public Task RunLogout(Action logout)
    {
        lock (_logoutLock)
            return _lastLogout = _lastLogout.ContinueWith(_ => RunLogged(logout), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private static void RunLogged(Action logout)
    {
        try
        {
            logout();
        }
        catch (Exception e)
        {
            Trace.WriteLine($"Logout failed: {e.GetType().Name}: {e.Message}");
            throw;
        }
    }

    /// <summary>
    /// Runs a login or server change once the logouts sent before it have finished: a logout sent just before a login
    /// must not run after it and end the new session. Logouts sent later do not wait for it.
    /// </summary>
    public Task RunLogin(Action login)
    {
        Task logoutsBefore;
        lock (_logoutLock)
            logoutsBefore = _lastLogout;
        return logoutsBefore.ContinueWith(_ => login(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>
    /// A Login All or Army login request. Login All is for the accounts that are out: logging in again ends the
    /// session of one that plays, and the server may refuse it for a while after that. <c>LoggedIn</c>, not
    /// <c>Playing</c>: a dead character, or one still entering the world, is in the game too.
    /// </summary>
    /// <param name="again">Log in again also when already in the game (the per-tab login).</param>
    /// <returns>Whether a login was started.</returns>
    public static bool LoginFromRequest(IScriptServers servers, IScriptPlayer player, IScriptOption options, Action<string> log, bool again)
    {
        if (servers.IsReloginInProgress)
        {
            log("Login All: already logging in.");
            return false;
        }
        if (!again && player.LoggedIn)
        {
            log("Login All: already in the game.");
            return false;
        }
        string targetServer = string.IsNullOrWhiteSpace(options.ReloginServer) ? "Twilly" : options.ReloginServer;
        servers.Relogin(targetServer);
        return true;
    }
}
