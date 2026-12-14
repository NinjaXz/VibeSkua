using System.ComponentModel;
using System.Threading;

namespace Skua.Core.Interfaces;

/// <summary>
/// Defines the contract for managing script execution, compilation, and configuration within an application.
/// </summary>
/// <remarks>Implementations of this interface provide mechanisms to start, compile, and manage scripts, as well
/// as to monitor script status and respond to property changes. This interface extends both <see cref="IScriptStatus"/> for script
/// state information and <see cref="INotifyPropertyChanged"/> to support data binding scenarios.</remarks>
public interface IScriptManager : IScriptStatus, INotifyPropertyChanged
{
    /// <summary>
    /// Gets the cancellation token source used to signal cancellation for the script operation.
    /// </summary>
    CancellationTokenSource? ScriptCts { get; }

    /// <summary>
    /// Gets the applied pause state. The setter requests a transition; use SetPausedAsync to await resume.
    /// </summary>
    bool ScriptPaused { get; set; }

    /// <summary>
    /// Applies a pause or awaits completed resume. Returns false on failure or when superseded by pause/shutdown.
    /// </summary>
    Task<bool> SetPausedAsync(bool paused);

    /// <summary>
    /// Event used to pause and resume the script execution thread.
    /// </summary>
    ManualResetEventSlim ScriptPauseEvent { get; }

    /// <summary>
    /// The container for the current script's options.
    /// </summary>
    IScriptOptionContainer? Config { get; set; }

    /// <summary>
    /// Options storage the loaded script uses instead of its own (null = its own). Cleared when another script is
    /// loaded, so set it after <see cref="SetLoadedScript"/>.
    /// </summary>
    string? OverrideStorage { get; set; }
    bool SilentConfig { get; set; }

    /// <summary>
    /// The options storage the last run was started with (null for the script's own options). Unlike
    /// <see cref="OverrideStorage"/>, it stays set after the run ends. A start that failed never shows up here.
    /// </summary>
    string? RunOverrideStorage { get; }

    /// <summary>
    /// Asynchronously starts the script and returns any exception that occurs during execution.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation. The task result contains an exception if the script fails;
    /// otherwise, null if the script completes successfully.</returns>
    Task<Exception?> StartScript();

    /// <summary>
    /// Starts the loaded script with <see cref="OverrideStorage"/> when set, otherwise with the options profile the
    /// account last chose for it. For starts that don't go through the Script Loader (e.g. remote control).
    /// </summary>
    Task<Exception?> StartScriptWithAccountOptions();

    /// <summary>
    /// Starts the loaded script again with the options its last run used, e.g. after a re-login. If another script has
    /// been loaded or another account logged in since, resolves the options as
    /// <see cref="StartScriptWithAccountOptions"/> does. Never shows the options window: these starts are unattended.
    /// </summary>
    Task<Exception?> StartScriptWithLastOptions();

    /// <summary>
    /// Compiles the specified source code and returns the resulting object representation.
    /// </summary>
    /// <param name="source">The source code to compile. Cannot be null or empty.</param>
    /// <returns>An object representing the compiled form of the source code, or null if compilation fails.</returns>
    object? Compile(string source);

    /// <summary>
    /// Loads the specified script configuration into the current context.
    /// </summary>
    /// <param name="script">An object representing the script configuration to load. Can be null to clear the current configuration.</param>
    void LoadScriptConfig(object? script);

    /// <summary>
    /// Sets the path of the currently loaded script. Loading another script clears <see cref="OverrideStorage"/>.
    /// </summary>
    /// <param name="path">The file system path to the script to be marked as loaded. Cannot be null or empty.</param>
    void SetLoadedScript(string path);
}