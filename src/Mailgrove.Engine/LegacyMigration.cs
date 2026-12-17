using Mailgrove.Localization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mailgrove.Contracts;
using Mailgrove.Links;

namespace Mailgrove.Engine;

public enum LegacyDataOutcome
{
    /// <summary>No old data folder (no settings.json), or the new folder already exists: nothing to do.</summary>
    NotNeeded,
    /// <summary>The old folder was moved.</summary>
    Moved,
    /// <summary>Moving failed (files in use, other volume ...); the data was copied, the old folder stays as it is.</summary>
    Copied,
    /// <summary>Neither moving nor copying worked. The new folder was not left half-filled; the old data is untouched.</summary>
    Failed,
}

public sealed record LegacyDataResult(LegacyDataOutcome Outcome, string? Message = null);

/// <summary>
/// Takes over the local data folder of the previous product name (%LOCALAPPDATA%\Mailtresor: settings, index, staging, cursors,
/// logs) into %LOCALAPPDATA%\Mailgrove at the first start of the app or the agent. Archives (packs, journal, format.json) are not
/// part of it and are never touched: they live in the storage targets, whose paths stay in settings.json.
/// Legacy (Mailtresor): removable after 2.0, together with its tests.
/// </summary>
public static class LegacyDataMigration
{
    private const string MutexName = @"Local\Mailgrove.DataMigration";

    /// <summary>
    /// Runs for the real default folders. Does nothing when MAILGROVE_DATA_DIR is set (test, demo and screenshot runs never
    /// touch the user's real folders).
    /// </summary>
    public static LegacyDataResult RunForCurrentUser()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable)))
            return new LegacyDataResult(LegacyDataOutcome.NotNeeded);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Run(Path.Combine(local, LegacyIdentity.DataFolderName), Path.Combine(local, AppIdentity.DataFolderName));
    }

    /// <summary>
    /// Migrates oldDir to newDir if oldDir\settings.json exists and newDir does not exist yet. A newDir that holds nothing but a
    /// "logs" folder (the Outlook add-in writes its log there, possibly before the first start of the app) counts as not existing:
    /// the old content is merged into it. Never throws.
    /// </summary>
    public static LegacyDataResult Run(string oldDir, string newDir)
    {
        try
        {
            if (!NeedsMigration(oldDir, newDir)) return new LegacyDataResult(LegacyDataOutcome.NotNeeded);
            using var mutex = new Mutex(false, MutexName);
            var locked = false;
            try { locked = mutex.WaitOne(TimeSpan.FromSeconds(20)); } catch (AbandonedMutexException) { locked = true; }
            if (!locked) return new LegacyDataResult(LegacyDataOutcome.Failed, "Taking over the old data: timed out while waiting for another start.");
            try
            {
                if (!NeedsMigration(oldDir, newDir)) return new LegacyDataResult(LegacyDataOutcome.NotNeeded);   // the other start was faster
                return Migrate(oldDir, newDir);
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception ex)
        {
            return new LegacyDataResult(LegacyDataOutcome.Failed, "Taking over the old data failed: " + ex.Message);
        }
    }

    private static bool NeedsMigration(string oldDir, string newDir)
    {
        if (!File.Exists(Path.Combine(oldDir, "settings.json"))) return false;
        if (!Directory.Exists(newDir)) return true;
        return HoldsOnlyLogs(newDir);
    }

    private static bool HoldsOnlyLogs(string dir)
    {
        var entries = Directory.GetFileSystemEntries(dir);
        return entries.All(e => Directory.Exists(e) && string.Equals(Path.GetFileName(e), "logs", StringComparison.OrdinalIgnoreCase));
    }

    private static LegacyDataResult Migrate(string oldDir, string newDir)
    {
        LegacyDataOutcome outcome;
        string? note = null;
        if (!Directory.Exists(newDir))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(newDir))!);
                Directory.Move(oldDir, newDir);
                outcome = LegacyDataOutcome.Moved;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Nothing was moved (Directory.Move is atomic on one volume). Copy instead; never leave a half-filled new folder behind.
                try
                {
                    CopyTree(oldDir, newDir, moveFiles: false);
                    outcome = LegacyDataOutcome.Copied;
                    note = "Moving was not possible (" + ex.Message + "), the data was copied.";
                }
                catch (Exception copyEx)
                {
                    try { Directory.Delete(newDir, recursive: true); } catch (Exception) { /* best effort */ }
                    return new LegacyDataResult(LegacyDataOutcome.Failed, "Taking over the old data failed: " + copyEx.Message);
                }
            }
        }
        else
        {
            // Only a "logs" folder exists in the new place: merge file by file (move, copy if that fails; existing files win).
            try
            {
                var anyCopied = CopyTree(oldDir, newDir, moveFiles: true);
                outcome = anyCopied ? LegacyDataOutcome.Copied : LegacyDataOutcome.Moved;
                if (anyCopied) note = "Some files could not be moved and were copied.";
            }
            catch (Exception ex)
            {
                return new LegacyDataResult(LegacyDataOutcome.Failed, "Taking over the old data failed: " + ex.Message);
            }
        }

        RewriteDataDirInSettings(oldDir, newDir);
        WriteMarker(oldDir, newDir);
        return new LegacyDataResult(outcome, note);
    }

    /// <summary>Copies (or moves, per file) the tree; existing target files are kept. Returns true if a file had to be copied although moving was wanted.</summary>
    private static bool CopyTree(string src, string dst, bool moveFiles)
    {
        var copiedInsteadOfMoved = false;
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src))
        {
            var target = Path.Combine(dst, Path.GetFileName(file));
            if (File.Exists(target)) continue;
            if (moveFiles)
            {
                try { File.Move(file, target); continue; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { copiedInsteadOfMoved = true; }
            }
            try { File.Copy(file, target, overwrite: false); }
            catch (IOException) when (IsRegenerable(file)) { /* browser cache of the old app in use: not worth a failure */ }
        }
        foreach (var dir in Directory.GetDirectories(src))
            if (CopyTree(dir, Path.Combine(dst, Path.GetFileName(dir)), moveFiles)) copiedInsteadOfMoved = true;
        return copiedInsteadOfMoved;
    }

    /// <summary>The WebView2 profile is a cache that the app rebuilds; a locked file in it must not fail the migration.</summary>
    private static bool IsRegenerable(string file) => file.Contains(Path.DirectorySeparatorChar + "WebView2" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>settings.json holds "localDataDir" (the old default): point it to the new folder, otherwise the index and staging would be looked for in the old place.</summary>
    private static void RewriteDataDirInSettings(string oldDir, string newDir)
    {
        try
        {
            var path = Path.Combine(newDir, "settings.json");
            if (!File.Exists(path)) return;
            var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject;
            if (root is null) return;
            var key = root.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, "localDataDir", StringComparison.OrdinalIgnoreCase));
            if (key is null || root[key] is not JsonValue value || !value.TryGetValue<string>(out var current)) return;
            if (!SamePath(current, oldDir)) return;   // a folder the user chose stays
            root[key] = newDir;
            AtomicFile.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
        catch (Exception) { /* the file stays as copied; LocalDataDir then still names the old folder, which still exists */ }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static void WriteMarker(string oldDir, string newDir)
    {
        try
        {
            Directory.CreateDirectory(oldDir);
            File.WriteAllText(Path.Combine(oldDir, LegacyIdentity.MovedMarkerFileName),
                "The data of Mailtresor (now Mailgrove) was taken over. New location: " + newDir + Environment.NewLine +
                "This folder is no longer used. You can delete it once Mailgrove runs as usual." + Environment.NewLine,
                new UTF8Encoding(false));
        }
        catch (Exception) { /* cosmetic */ }
    }
}

public enum LegacyTaskOutcome { NotPresent, ForeignTask, Removed, RemovedAndRecreated, Failed }

/// <summary>
/// The scheduled task "\Mailtresor\Archivlauf" (L10N-DATA: old German name) of the previous product name: removed when it starts a Mailtresor program; if the
/// schedule is enabled, the new task is created in its place so that the user's schedule does not stop.
/// Legacy (Mailtresor): removable after 2.0, together with its tests.
/// </summary>
public static class LegacyTaskMigration
{
    public static async Task<LegacyTaskOutcome> MigrateAsync(IProcessRunner runner, ScheduleSettings schedule, string? agentExePath, CancellationToken ct)
    {
        try
        {
            var query = await runner.RunAsync("schtasks.exe", ["/Query", "/TN", LegacyIdentity.TaskName, "/XML"], ct);
            if (query.ExitCode != 0) return LegacyTaskOutcome.NotPresent;
            if (!PointsToLegacyBinary(query.Output)) return LegacyTaskOutcome.ForeignTask;
            var delete = await runner.RunAsync("schtasks.exe", ["/Delete", "/TN", LegacyIdentity.TaskName, "/F"], ct);
            if (delete.ExitCode != 0) return LegacyTaskOutcome.Failed;
            if (schedule.IsActive && agentExePath is not null)
            {
                await new SchedulerService(runner).InstallAsync(schedule, agentExePath, ct);
                return LegacyTaskOutcome.RemovedAndRecreated;
            }
            return LegacyTaskOutcome.Removed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return LegacyTaskOutcome.Failed;
        }
    }

    /// <summary>True if every Exec action of the task XML starts an old Mailtresor program (and there is at least one).</summary>
    internal static bool PointsToLegacyBinary(string xml)
    {
        try
        {
            var start = xml.IndexOf('<');
            var doc = XDocument.Parse(start > 0 ? xml.Substring(start) : xml);
            var commands = doc.Descendants().Where(e => e.Name.LocalName == "Command").Select(e => e.Value.Trim()).ToList();
            return commands.Count > 0 && commands.All(LegacyIdentity.IsLegacyBinary);
        }
        catch (System.Xml.XmlException) { return false; }
    }
}
