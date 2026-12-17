using Mailgrove.Composition;
using Mailgrove.Engine;
using Mailgrove.Localization;
using Mailgrove.Store;

namespace Mailgrove.App.Helpers;

/// <summary>Texts of the copy state of a storage location, of a running sync and of the remove dialog (current UI language).</summary>
public static class StorageTexts
{
    /// <summary>"1 archive file" / "2 archive files": <paramref name="unit"/> is a key of Messages.resx (<c>Unit.File</c>, <c>Unit.Mail</c>, <c>Unit.Folder</c>, <c>Unit.Problem</c>).</summary>
    public static string Plural(long n, string unit) => Loc.Plural(unit, n);

    /// <summary>"124 of 124 messages · 2 of 2 archive files · 476 KB".</summary>
    public static string CopyLine(TargetCopyState s)
    {
        if (!s.Reachable) return L10n.Get("Storage.CopyUnavailableUnreachable");
        if (s.Error is not null) return L10n.Format("Storage.CopyUnavailable", s.Error);
        if (s.ForeignArchive) return L10n.Get("Storage.ForeignFolder");
        // An IMAP server holds the messages themselves (appended unchanged), not archive files.
        if (s.Target.IsImap) return L10n.Format("Storage.CopyLineImap", Formatting.Count(s.Messages), Formatting.Count(s.TotalMessages), Formatting.Bytes(s.Bytes));
        return L10n.Format("Storage.CopyLine", Formatting.Count(s.Messages), Formatting.Count(s.TotalMessages),
            Formatting.Count(s.Packs), Formatting.Count(s.TotalPacks), Formatting.Bytes(s.Bytes));
    }

    /// <summary>"complete", "1 archive file missing" or "5 archive files missing".</summary>
    public static string CopyStatus(TargetCopyState s)
    {
        if (s.ForeignArchive) return L10n.Get("Storage.StatusForeign");
        if (!s.Reachable) return L10n.Get("Storage.StatusUnreachable");
        if (s.Error is not null) return L10n.Get("Storage.StatusUnreadable");
        if (s.Target.IsImap)
            return s.MissingMessages == 0 && s.MissingPacks == 0 ? L10n.Get("Storage.StatusComplete") : L10n.Plural("Storage.MailsMissing", s.MissingMessages);
        return s.MissingPacks == 0 ? L10n.Get("Storage.StatusComplete") : L10n.Plural("Storage.FilesMissing", s.MissingPacks);
    }

    /// <summary>"used 476 KB · free 970.2 GB of 3,566.4 GB".</summary>
    public static string SpaceLine(StorageCopyInfo i)
    {
        // An IMAP server has no folder whose free space could be read: nothing is shown.
        if (i.State.Target.IsImap) return "";
        var free = i.Space is { } sp ? L10n.Format("Storage.FreeOf", Formatting.Bytes(sp.FreeBytes), Formatting.Bytes(sp.TotalBytes)) : L10n.Get("Storage.FreeUnknown");
        return L10n.Format("Storage.Used", Formatting.Bytes(i.State.Bytes), free);
    }

    /// <summary>"12.4 of 61.0 GB · 20 % · 38 MB/s · 21 min left".</summary>
    public static string ProgressLine(SyncProgressInfo p)
    {
        var (done, total) = Formatting.BytesPair(p.BytesDone, p.BytesTotal);
        var parts = new List<string> { L10n.Format("Storage.ProgressOf", done, total), L10n.Format("Storage.Percent", (p.BytesTotal > 0 ? p.BytesDone * 100.0 / p.BytesTotal : 0).ToString("0", Loc.Culture)) };
        if (p.BytesPerSecond > 0)
        {
            var mb = p.BytesPerSecond / (1024.0 * 1024);
            parts.Add($"{mb.ToString(mb < 10 ? "0.#" : "0", Loc.Culture)} MB/s");
            if (p.SecondsRemaining is { } s) parts.Add(Eta(s));
        }
        else
        {
            parts.Add(L10n.Get("Storage.Measuring"));
        }
        return string.Join(" · ", parts);
    }

    /// <summary>"20 s left", "21 min left", "2 h 10 min left".</summary>
    public static string Eta(double seconds)
    {
        if (seconds < 60) return L10n.Format("Storage.EtaSeconds", Math.Max(1, Math.Round(seconds)).ToString("0", Loc.Culture));
        if (seconds < 3600) return L10n.Format("Storage.EtaMinutes", Math.Round(seconds / 60).ToString("0", Loc.Culture));
        if (seconds > 24 * 3600) return L10n.Get("Storage.EtaOverDay");
        var minutes = (int)Math.Round(seconds / 60);
        return L10n.Format("Storage.EtaHours", minutes / 60, minutes % 60);
    }

    /// <summary>"last sync yesterday 02:14" or "never synced".</summary>
    public static string LastSync(DateTimeOffset? at, DateTimeOffset? now = null) =>
        at is { } t ? L10n.Format("Storage.LastSync", Formatting.RelativeDay(t, now)) : L10n.Get("Storage.NeverSynced");

    /// <summary>"Local: 1 archive file, 124 messages, ok · NAS: 1 archive file, 124 messages, ok · distinct: 124 messages" (one entry per copy, never the sum).</summary>
    public static string VerifyLine(ReplicaVerifyReport r)
    {
        var parts = r.Targets.Select(t => !t.Reachable ? Loc.Format("Cli.NotReachable", t.Target.DisplayName)
            : $"{t.Target.DisplayName}: {(t.Target.IsImap ? Plural(t.Packs, "Unit.Folder") : Plural(t.Packs, "Unit.File"))}, {Plural(t.Messages, "Unit.Mail")}, " +
              (t.Problems.Count == 0 ? "ok" : Plural(t.Problems.Count, "Unit.Problem")))
            .Append(Loc.Format("Cli.Unique", Plural(r.UniqueMessages, "Unit.Mail")));
        return string.Join(" · ", parts);
    }

    public static string RemoveTitle => L10n.Get("Storage.RemoveTitle");

    public static string RemoveText(string name, bool hasCredentials) =>
        L10n.Format(hasCredentials ? "Storage.RemoveTextCredentials" : "Storage.RemoveText", name);
}
