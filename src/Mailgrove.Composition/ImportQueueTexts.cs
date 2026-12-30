using System.Diagnostics;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Composition;

/// <summary>U6: the texts of the import queue (status bar, queue view, command line) and the start of the import worker.</summary>
public static class ImportQueueTexts
{
    public static int Percent(ImportQueueEntry e) =>
        e.TotalMails > 0 ? (int)Math.Clamp(Math.Floor(100.0 * e.Processed / e.TotalMails), 0, 100) : 0;

    /// <summary>
    /// "Import 1 of 3 · 42 %" (the number is the place in this batch: finished ones count, so it goes on as 2 of 3). Null when nothing is queued.
    /// Only paused entries: "Imports paused: 2".
    /// </summary>
    public static string? StatusLine(ImportQueueSnapshot s)
    {
        if (s.Entries.Count == 0) return s.DamagedCopy is { } copy ? Loc.Format("Queue.Damaged", copy) : null;
        if (s.Running is { } run)
            return Loc.Format("Queue.Status", s.BatchPosition, s.BatchTotal, Percent(run));
        if (s.Entries.Any(e => e.State == ImportQueueState.Waiting))
            return Loc.Format("Queue.StatusWaiting", s.BatchPosition, s.BatchTotal);
        return Loc.Format("Queue.StatusPaused", s.Entries.Count);
    }

    public static string StateText(ImportQueueState state) => state switch
    {
        ImportQueueState.Running => Loc.Get("Queue.State.Running"),
        ImportQueueState.Paused => Loc.Get("Queue.State.Paused"),
        _ => Loc.Get("Queue.State.Waiting"),
    };

    /// <summary>"1,240 of 12,480 emails" for a running import, "12,480 emails, 1.2 GB" for one that waits (empty without a count).</summary>
    public static string Counts(ImportQueueEntry e)
    {
        var n = Loc.Culture;
        if (e.State == ImportQueueState.Waiting || e.TotalMails <= 0 || e.Processed == 0 && e.State != ImportQueueState.Running)
            return e.TotalMails > 0 ? Loc.Format("Queue.Detail.Waiting", e.TotalMails.ToString("N0", n), ImportTexts.Size(e.TotalBytes)) : "";
        return Loc.Format("Queue.Detail.Mails", e.Processed.ToString("N0", n), e.TotalMails.ToString("N0", n));
    }

    /// <summary>"120 MB of 1.2 GB": the share of mails done times the file size (the run reports mails, not bytes).</summary>
    public static string SizeText(ImportQueueEntry e) =>
        e.TotalMails > 0 && e.TotalBytes > 0
            ? Loc.Format("Queue.Detail.Size", ImportTexts.Size((long)(e.TotalBytes * Math.Min(1.0, (double)e.Processed / e.TotalMails))), ImportTexts.Size(e.TotalBytes))
            : "";

    /// <summary>"about 12:30 left", from the speed of this run segment; "working it out" until two reports are in.</summary>
    public static string Remaining(ImportQueueEntry e, DateTimeOffset now)
    {
        if (e.SegmentStartedAt is { } start && e.Processed > e.SegmentStartProcessed && e.TotalMails > e.Processed && now > start)
        {
            var seconds = (now - start).TotalSeconds * (e.TotalMails - e.Processed) / (e.Processed - e.SegmentStartProcessed);
            return Loc.Format("Queue.Detail.Remaining", ImportTexts.Clock(TimeSpan.FromSeconds(seconds)));
        }
        return Loc.Get("Queue.Detail.RemainingUnknown");
    }

    /// <summary>The detail line of a running import: "1,240 of 12,480 emails · 120 MB of 1.2 GB · about 12:30 left".</summary>
    public static string DetailLine(ImportQueueEntry e, DateTimeOffset now)
    {
        if (e.State != ImportQueueState.Running) return e.State == ImportQueueState.Paused && !string.IsNullOrEmpty(e.Message) ? e.Message! : Counts(e);
        return string.Join(" · ", new[] { Counts(e), SizeText(e), Remaining(e, now) }.Where(x => x.Length > 0));
    }
}

/// <summary>Starts <c>Mailgrove.Agent.exe import worker</c> in the background when the queue has work and no worker runs.</summary>
public static class ImportWorkerLauncher
{
    /// <summary>
    /// True when a worker was started. Does nothing when one is already running, there is nothing to do, or the agent is not found. An entry that is
    /// marked as running without a living worker was left behind by a crash or a reboot and is work, too. Called when the app starts, after
    /// a scheduled run, and by everything that puts an import in the queue.
    /// The worker outlives the caller (the app can close; the import goes on). It has no window.
    /// </summary>
    public static bool EnsureRunning(string localDataDir, string? settingsFile = null, string? agentExe = null)
    {
        if (ImportWorkerLock.IsHeld(localDataDir)) return false;
        try { if (!new ImportQueueStore(localDataDir).HasWorkForNewWorker) return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* locked right now: start one, it waits for the file */ }
        var exe = agentExe ?? AgentProcess.Locate();
        if (exe is null) return false;
        var args = new List<string> { "import", "worker" };
        if (settingsFile is not null) { args.Add("--settings"); args.Add(settingsFile); }
        try
        {
            var psi = AgentProcess.CreateStartInfo(exe, args, redirectOutput: false);
            using var p = Process.Start(psi);
            return p is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return false; }
    }
}
