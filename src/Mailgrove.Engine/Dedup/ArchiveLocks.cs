namespace Mailgrove.Engine;

/// <summary>
/// Who may work with the archive at the same time. Archive run, import, refill and index rebuild exclude each other with the run lock
/// (<see cref="SingleInstance"/>). A check of the archive (<c>verify</c>) never took that lock and still does not, so that it works during a run; it
/// excludes only a deduplication.
/// </summary>
public static class ArchiveLocks
{
    private const string VerifyName = @"Global\Mailgrove.Verify", DedupName = @"Global\Mailgrove.Dedup";

    /// <summary>All locks a deduplication needs, or null when something else works with the archive.</summary>
    public static IDisposable? TryForDedup()
    {
        var held = new Held();
        foreach (var name in new[] { SingleInstance.DefaultName, DedupName, VerifyName })
        {
            if (SingleInstance.TryAcquire(name) is { } one) { held.Locks.Add(one); continue; }
            held.Dispose();
            return null;
        }
        return held;
    }

    /// <summary>For a check of the archive: null while a deduplication runs. Two checks do not disturb each other.</summary>
    public static IDisposable? TryForVerify()
    {
        if (SingleInstance.TryAcquire(VerifyName) is { } own) return own;
        using var probe = SingleInstance.TryAcquire(DedupName);
        return probe is null ? null : new Held();
    }

    private sealed class Held : IDisposable
    {
        public List<SingleInstance> Locks { get; } = [];
        public void Dispose() { foreach (var l in Locks.AsEnumerable().Reverse()) l.Dispose(); Locks.Clear(); }
    }
}
