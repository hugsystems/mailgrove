namespace Mailgrove.Contracts;

/// <summary>
/// The source went away during the run and cannot be used any more (for example classic Outlook was closed or stopped responding).
/// <see cref="Exception.Message"/> is the text for the user (localized, no raw system text). The engine does not count it as a failure of one
/// item (no quarantine), saves the cursor up to the last archived item and ends the account; the next run continues from there.
/// </summary>
public sealed class SourceUnavailableException : Exception
{
    public SourceUnavailableException(string message, Exception? inner = null) : base(message, inner) { }
}
