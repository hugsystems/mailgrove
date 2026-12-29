namespace Mailgrove.Contracts;

/// <summary>
/// The source itself could not export the content of a message with <see cref="SourceMessage.IsRetry"/>, knows that and keeps the item on its
/// list. Every other error while the content is read (for example a full disk) is not known to the source: the engine must not save the
/// cursor then, or the item would count as archived.
/// </summary>
public sealed class SourceExportException : Exception
{
    public SourceExportException(string message, Exception? inner = null) : base(message, inner) { }
}
