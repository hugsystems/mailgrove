using System.Runtime.CompilerServices;
using Mailgrove.Contracts;

namespace Mailgrove.Composition;

/// <summary>
/// Wraps a source whose cursor format depends on how a PST is read (Outlook vs. reconstruction). The cursor state is
/// prefixed with the mode; a cursor written by the other mode is ignored (start from the beginning: the store
/// de-duplicates by hash) instead of failing to parse.
/// <para>
/// This class never announces <see cref="IDeletableSource"/>. Use <see cref="Create"/>: it returns the deletable variant only
/// when the inner source can delete, so the engine does not try (and fail per batch) on sources that cannot. The same for <see cref="IChangingSource"/>:
/// without it nothing is deleted in Outlook, because no email can be read again before.
/// </para>
/// </summary>
public class ModeTaggedSource(string mode, IMailSource inner) : IMailSource, ISourceNotes, ISourceCoverage, IAsyncDisposable
{
    private readonly string _prefix = mode + ":";

    public IReadOnlyList<string> Notes => inner is ISourceNotes n ? n.Notes : [];

    public bool SawEverything => inner is not ISourceCoverage c || c.SawEverything;

    protected IMailSource Inner => inner;

    public static IMailSource Create(string mode, IMailSource inner) =>
        inner is not IDeletableSource ? new ModeTaggedSource(mode, inner)
        : inner is IChangingSource ? new ChangingModeTaggedSource(mode, inner) : new DeletableModeTaggedSource(mode, inner);

    public SourceKind Kind => inner.Kind;

    public SourceCursor CurrentCursor
    {
        get
        {
            var c = inner.CurrentCursor;
            return c with { State = _prefix + c.State };
        }
    }

    public async IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var own = cursor is not null && cursor.State.StartsWith(_prefix, StringComparison.Ordinal)
            ? cursor with { State = cursor.State[_prefix.Length..] }
            : null;
        await foreach (var m in inner.EnumerateAsync(own, filter, ct).WithCancellation(ct).ConfigureAwait(false))
            yield return m;
    }

    public async ValueTask DisposeAsync()
    {
        if (inner is IAsyncDisposable a) await a.DisposeAsync();
        else if (inner is IDisposable d) d.Dispose();
    }
}

/// <summary>Variant for an inner source that can delete.</summary>
public class DeletableModeTaggedSource(string mode, IMailSource inner) : ModeTaggedSource(mode, inner), IDeletableSource
{
    public Task DeleteAsync(IReadOnlyList<MessageEnvelope> items, bool permanent, CancellationToken ct) =>
        ((IDeletableSource)Inner).DeleteAsync(items, permanent, ct);
}

/// <summary>Variant for an inner source that can delete and whose items can change (Outlook).</summary>
public sealed class ChangingModeTaggedSource(string mode, IMailSource inner) : DeletableModeTaggedSource(mode, inner), IChangingSource
{
    private IChangingSource Changing => (IChangingSource)Inner;
    public Task EnsureDeletableAsync(CancellationToken ct) => Changing.EnsureDeletableAsync(ct);
    public Task<SourceMessage?> FindAsync(MessageEnvelope item, CancellationToken ct) => Changing.FindAsync(item, ct);
    public Task<bool?> ExistsAsync(string sourceItemId, CancellationToken ct) => Changing.ExistsAsync(sourceItemId, ct);
    public IReadOnlySet<string> LeftAlone => Changing.LeftAlone;
}
