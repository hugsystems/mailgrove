namespace Mailgrove.Sources.Imap;

/// <summary>
/// A failed IMAP connection with a plain-language message (rejected sign-in, server not reachable). The library exception stays as
/// <see cref="Exception.InnerException"/> for the log.
/// </summary>
public sealed class ImapSourceException(string message, Exception inner) : InvalidOperationException(message, inner);
