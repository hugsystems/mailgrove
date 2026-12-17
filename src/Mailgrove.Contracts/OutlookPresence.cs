namespace Mailgrove.Contracts;

/// <summary>Which Outlook is on this PC. Only classic Outlook can be used as a source or hosts the add-in.</summary>
public enum OutlookPresenceState
{
    /// <summary>Classic Outlook (OUTLOOK.EXE with the Outlook.Application COM class) is installed.</summary>
    Classic,
    /// <summary>Only the new Outlook (olk.exe, Microsoft.OutlookForWindows) is installed. It has no COM interface and no add-ins, so Mailgrove cannot use it.</summary>
    NewOnly,
    /// <summary>No Outlook at all.</summary>
    None,
}

/// <summary>
/// Tells the app whether to offer anything that needs classic Outlook (account discovery, Outlook data files, the add-in, reading PST files through Outlook).
/// The answer comes from the registry and the file system only: Outlook is never started. It never throws, and it is cached after the first call.
/// </summary>
public interface IOutlookPresence
{
    OutlookPresenceState State { get; }
}

/// <summary>Always "classic Outlook": the default of view models that are created without a presence check (and in tests of the Outlook paths).</summary>
public sealed class AssumeClassicOutlook : IOutlookPresence
{
    public static AssumeClassicOutlook Instance { get; } = new();
    public OutlookPresenceState State => OutlookPresenceState.Classic;
}

/// <summary>A fixed answer: for the demo mode (<c>--no-outlook</c>) and for tests.</summary>
public sealed class FixedOutlookPresence(OutlookPresenceState state) : IOutlookPresence
{
    public OutlookPresenceState State { get; } = state;
}
