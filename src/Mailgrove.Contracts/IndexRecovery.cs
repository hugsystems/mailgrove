namespace Mailgrove.Contracts;

/// <summary>
/// Optional for a search index: it found its file damaged when opening, moved the file aside and started empty.
/// The archive runner then rebuilds the index from the journal and reports it (the index is only a cache of the archive).
/// </summary>
public interface IIndexRecovery
{
    /// <summary>True from the moment the damaged file was replaced until <see cref="AcknowledgeRecovery"/> is called.</summary>
    bool RecoveredFromCorruption { get; }

    /// <summary>Where the damaged file was moved (index.db.corrupt-&lt;timestamp&gt;), or null.</summary>
    string? CorruptCopyPath { get; }

    /// <summary>Called after the rebuild succeeded.</summary>
    void AcknowledgeRecovery();
}
