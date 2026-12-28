using Microsoft.CodeAnalysis;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Skua.Core;

/// <summary>
/// Compiles scripts in a short-lived helper process. Loading the C# compiler costs a client over 100 MB that it
/// never gives back, so the helper pays it and exits a few seconds after the last compilation.
/// </summary>
/// <remarks>
/// The protocol is one JSON document per line: requests on the helper's standard input, results on its standard
/// output. Closing the input (or the client exiting) ends the helper.
/// </remarks>
public static class CompilerWorker
{
    public const string Argument = "--compile-worker";

    private static readonly TimeSpan _idleTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _compileTimeout = TimeSpan.FromMinutes(2);
    private static readonly object _lock = new();
    private static Session? _session;

    /// <summary>The program that runs <see cref="RunServer"/> when given <see cref="Argument"/>, or null to always compile in this process.</summary>
    public static string? ExecutablePath { get; set; }

    private static int _helperResults;

    /// <summary>How many compiles the helper answered, failed ones included; the client's own compiles don't count.</summary>
    public static int HelperResults => Volatile.Read(ref _helperResults);

    public sealed record Request(int Id, string Source, string OutputPath, bool Debug, string[] References);

    /// <param name="Error">The compiler errors, or null when the assembly was written.</param>
    public sealed record Result(int Id, string? Error);

    /// <summary>
    /// Compiles in the helper process.
    /// </summary>
    /// <returns>The result, or null when the helper could not do it and the caller has to compile by itself.</returns>
    internal static Result? TryCompile(string source, string outputPath, bool debug, IReadOnlyCollection<string> references)
    {
        if (ExecutablePath is not { } executable || !File.Exists(executable))
            return null;

        // The helper writes to a file of this attempt, and only this process moves it to outputPath. A helper that failed
        // may still be running (Kill only asks), and must not write over the assembly the client compiles next.
        // The name ends like outputPath's, as the assembly is named after it; "*.tmp" leftovers are deleted with the old cache files.
        string attemptPath = Path.Combine(Path.GetDirectoryName(outputPath) ?? string.Empty,
            $"{Guid.NewGuid():N}-{Path.GetFileNameWithoutExtension(outputPath)}.tmp");
        Session? session = null;
        try
        {
            lock (_lock)
            {
                if (_session is not { IsUsable: true })
                    _session = new Session(executable);
                session = _session;
                session.Enter();
            }

            Result result = session.Compile(source, attemptPath, debug, references);
            if (result.Error is null)
                File.Move(attemptPath, outputPath, true);
            Interlocked.Increment(ref _helperResults);
            return result;
        }
        catch (Exception e)
        {
            Trace.WriteLine($"Compiler helper failed, compiling in the client: {e.GetType().Name}: {e.Message}");
            session?.Close();
            DeleteAttempt(attemptPath);
            return null;
        }
        finally
        {
            session?.Leave();
        }
    }

    private static void DeleteAttempt(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Compiler helper output not deleted: {e.Message}");
        }
    }

    /// <summary>Serves compile requests until the input ends. Runs in the helper process.</summary>
    public static void RunServer(Stream input, Stream output)
    {
        using StreamReader reader = new(input, new UTF8Encoding(false));
        using StreamWriter writer = new(output, new UTF8Encoding(false)) { AutoFlush = true };
        ConcurrentDictionary<string, Lazy<PortableExecutableReference>> references = new(StringComparer.OrdinalIgnoreCase);
        List<Task> running = [];

        while (reader.ReadLine() is { } line)
        {
            Request? request = JsonSerializer.Deserialize<Request>(line);
            if (request is null)
                continue;

            running.RemoveAll(task => task.IsCompleted);
            running.Add(Task.Run(() =>
            {
                string? error;
                try
                {
                    error = ScriptEmitter.Emit(request.Source, request.OutputPath, request.Debug,
                        ScriptEmitter.LoadReferences(request.References, references));
                }
                catch (Exception e)
                {
                    // Not a compiler error: leave the request without a result so the client compiles by itself.
                    Trace.WriteLine(e);
                    Environment.Exit(1);
                    return;
                }

                string result = JsonSerializer.Serialize(new Result(request.Id, error));
                lock (writer)
                    writer.WriteLine(result);
            }));
        }

        Task.WaitAll([.. running]);
    }

    /// <summary>How the helper is started. It is one large compile, not a client: the clients' memory-saving garbage
    /// collector settings that this process may have inherited are not passed on (a value the user set is kept).</summary>
    public static ProcessStartInfo CreateHelperStart(string executable)
    {
        ProcessStartInfo start = new(executable, Argument)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            WorkingDirectory = AppContext.BaseDirectory
        };
        ClientLauncher.RemoveClientSettings(start);
        return start;
    }

    private sealed class Session
    {
        private readonly Process _process;
        private readonly Timer _idleTimer;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<Result>> _pending = new();
        private readonly object _writeLock = new();
        private int _lastId;
        private int _active;
        private bool _closed;

        public Session(string executable)
        {
            _process = Process.Start(CreateHelperStart(executable)) ?? throw new InvalidOperationException("The compiler helper did not start.");
            _idleTimer = new Timer(_ => CloseIfIdle(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            new Thread(ReadResults) { IsBackground = true, Name = "Compiler helper results" }.Start();
        }

        public bool IsUsable => !Volatile.Read(ref _closed);

        // Enter runs under the owner's lock, as does the idle check, so a session in use is never closed as idle.
        public void Enter()
        {
            _active++;
            _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public void Leave()
        {
            lock (_lock)
            {
                if (--_active == 0 && IsUsable)
                    _idleTimer.Change(_idleTimeout, Timeout.InfiniteTimeSpan);
            }
        }

        public Result Compile(string source, string outputPath, bool debug, IReadOnlyCollection<string> references)
        {
            int id = Interlocked.Increment(ref _lastId);
            TaskCompletionSource<Result> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = completion;
            try
            {
                string request = JsonSerializer.Serialize(new Request(id, source, outputPath, debug, [.. references]));
                lock (_writeLock)
                {
                    _process.StandardInput.WriteLine(request);
                    _process.StandardInput.Flush();
                }

                // The helper may have ended before this request was registered.
                if (!IsUsable)
                    throw new IOException("The compiler helper ended.");

                return completion.Task.WaitAsync(_compileTimeout).GetAwaiter().GetResult();
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, true))
                return;

            foreach (TaskCompletionSource<Result> completion in _pending.Values)
                completion.TrySetException(new IOException("The compiler helper ended."));

            try
            {
                _idleTimer.Dispose();
                if (!_process.HasExited)
                {
                    _process.Kill();
                    // Kill only asks. Nothing depends on the end: a helper still running writes only to its own attempt's file.
                    if (!_process.WaitForExit(5000))
                        Trace.WriteLine($"Compiler helper {_process.Id} is still running after it was stopped.");
                }
            }
            catch (Exception e)
            {
                Trace.WriteLine($"Compiler helper did not close: {e.Message}");
            }
        }

        private void CloseIfIdle()
        {
            lock (_lock)
            {
                if (_active > 0)
                    return;
                if (ReferenceEquals(_session, this))
                    _session = null;
            }
            Close();
        }

        private void ReadResults()
        {
            try
            {
                while (_process.StandardOutput.ReadLine() is { } line)
                {
                    if (JsonSerializer.Deserialize<Result>(line) is { } result && _pending.TryGetValue(result.Id, out TaskCompletionSource<Result>? completion))
                        completion.TrySetResult(result);
                }
            }
            catch (Exception e)
            {
                Trace.WriteLine($"Compiler helper output failed: {e.Message}");
            }
            Close();
            _process.Dispose();
        }
    }
}
