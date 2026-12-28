using System.Diagnostics;

namespace Skua.Core.Services;

/// <summary>
/// The "Save All Logs" exchange between a host window and its clients. The host writes a request file naming the
/// target folder and posts its token to each client; each client answers with one file in that folder: its log, or
/// a failure note. Every export has its own token and its own new folder, so simultaneous exports never mix and a
/// file left by an earlier one is never counted.
/// </summary>
public static class ScriptLogExport
{
    private const string FailedExtension = ".failed";
    private static readonly TimeSpan StaleRequestAge = TimeSpan.FromHours(1);

    private static string RequestDir => Path.Combine(Path.GetTempPath(), "VibeSkuaLogExport");

    private static string RequestFile(int token) => Path.Combine(RequestDir, $"{token}.req");

    /// <summary>A client asked to export. <paramref name="IsAlive"/> says whether it can still answer.</summary>
    public sealed record Target(int Position, Func<bool> IsAlive);

    /// <summary>How many clients saved their log, out of how many asked.</summary>
    public sealed record Result(int Saved, int Total)
    {
        public bool IsComplete => Saved == Total;
    }

    /// <summary>
    /// Creates "Logs_&lt;date time&gt;_&lt;guid&gt;" in <paramref name="baseFolder"/>. The GUID makes the name unique
    /// by itself: CreateDirectory succeeds on an existing folder, so two exports could otherwise end up sharing one.
    /// </summary>
    public static string CreateExportFolder(string baseFolder)
    {
        string folder = Path.Combine(baseFolder, $"Logs_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>Writes the request file for an export and returns its token; pass that to <see cref="DeleteRequest"/> when done.</summary>
    public static int CreateRequest(string exportFolder)
    {
        Directory.CreateDirectory(RequestDir);
        DeleteStaleRequests();
        while (true)
        {
            int token = Random.Shared.Next(1, int.MaxValue);
            try
            {
                using FileStream stream = new(RequestFile(token), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using StreamWriter writer = new(stream);
                writer.Write(exportFolder);
                return token;
            }
            catch (IOException) when (File.Exists(RequestFile(token)))
            {
                // Token already in use by another export: draw again
            }
        }
    }

    public static void DeleteRequest(int token)
    {
        try
        {
            File.Delete(RequestFile(token));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Save All Logs: could not delete the request file of export {token}: {ex.Message}");
        }
    }

    // Left by a host that was closed or crashed during an export.
    private static void DeleteStaleRequests()
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(RequestDir, "*.req"))
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > StaleRequestAge)
                    File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Save All Logs: could not clean up old request files: {ex.Message}");
        }
    }

    /// <summary>
    /// Client side: writes <paramref name="getLogs"/>'s lines as "&lt;script&gt;-P&lt;position&gt;.txt" into the folder
    /// of the request. False when the request is gone (the host gave up) or the log couldn't be written; the host is
    /// told about the latter.
    /// </summary>
    public static bool WriteLog(int token, int position, string? scriptPath, Func<IEnumerable<string>> getLogs)
    {
        string? folder = null;
        string? temp = null;
        try
        {
            string requestFile = RequestFile(token);
            if (!File.Exists(requestFile))
                return false;
            folder = File.ReadAllText(requestFile).Trim();
            if (folder.Length == 0 || !Directory.Exists(folder))
                return false;

            string scriptName = string.IsNullOrWhiteSpace(scriptPath) ? "NoScript" : Path.GetFileNameWithoutExtension(scriptPath);
            foreach (char invalid in Path.GetInvalidFileNameChars())
                scriptName = scriptName.Replace(invalid, '_');

            // Written under a temporary name and then renamed: the host counts a client as done once its .txt exists,
            // so the file must only appear complete.
            string target = Path.Combine(folder, $"{scriptName}-P{position}.txt");
            temp = target + ".part";
            File.WriteAllLines(temp, getLogs());
            File.Move(temp, target, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Army Control log export failed: {ex.GetType().Name}: {ex.Message}");
            TryDelete(temp);
            try
            {
                if (folder is not null)
                    File.WriteAllText(Path.Combine(folder, $"P{position}{FailedExtension}"), string.Empty);
            }
            catch (Exception noteEx)
            {
                // The host then gives up on this client at its timeout.
                Trace.WriteLine($"Army Control log export: could not report the failure: {noteEx.Message}");
            }
            return false;
        }
    }

    /// <summary>
    /// Host side: waits until every client has answered or can't any more (it closed, or reported a failure), at most
    /// <paramref name="timeout"/>. Only complete logs are counted; unfinished files are removed from the folder.
    /// </summary>
    public static async Task<Result> WaitAsync(string exportFolder, IReadOnlyCollection<Target> targets, TimeSpan timeout, TimeSpan? pollInterval = null)
    {
        TimeSpan interval = pollInterval ?? TimeSpan.FromMilliseconds(200);
        Stopwatch elapsed = Stopwatch.StartNew();
        List<Target> pending = targets.ToList();
        while (pending.Count > 0 && elapsed.Elapsed < timeout)
        {
            // Asked before looking for the file: a client that saved its log and closed right after still counts.
            List<Target> closed = pending.Where(t => !t.IsAlive()).ToList();
            pending.RemoveAll(t => IsSaved(exportFolder, t.Position)
                || File.Exists(Path.Combine(exportFolder, $"P{t.Position}{FailedExtension}"))
                || closed.Contains(t));
            if (pending.Count > 0)
                await Task.Delay(interval);
        }

        int saved = targets.Count(t => IsSaved(exportFolder, t.Position));
        foreach (string leftover in Directory.EnumerateFiles(exportFolder, "*.part").Concat(Directory.EnumerateFiles(exportFolder, $"*{FailedExtension}")).ToList())
            TryDelete(leftover);
        return new Result(saved, targets.Count);
    }

    private static bool IsSaved(string exportFolder, int position) =>
        Directory.EnumerateFiles(exportFolder, $"*-P{position}.txt").Any();

    private static void TryDelete(string? file)
    {
        try
        {
            if (file is not null)
                File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Save All Logs: could not delete {file}: {ex.Message}");
        }
    }
}
