using Mailgrove.Contracts;
using Mailgrove.Sources.Launcher;

namespace Mailgrove.Sources.Outlook;

/// <summary>Detection and store listing for classic Outlook (the new Outlook has no COM interface).</summary>
public static class ClassicOutlook
{
    /// <summary>True when classic Outlook (Outlook.Application ProgID and OUTLOOK.EXE) is installed. Registry check only; does not start Outlook.</summary>
    public static bool IsInstalled => new WindowsLauncherPlatform().IsClassicOutlookAvailable;

    /// <summary>
    /// EVERY store of the Outlook profile (PST, OST/IMAP, Exchange primary/additional, public folders), with kind, file path (if
    /// any) and the account that delivers into it. Metadata only: no folder contents, no mail. Starts Outlook in the background
    /// if needed (60 s timeout per call). Throws when classic Outlook is missing; callers check <see cref="IsInstalled"/> first.
    /// </summary>
    public static IReadOnlyList<OutlookStoreDescriptor> ListStores()
    {
        using var session = new OutlookComSession();
        return session.ListStoreDescriptors();
    }

    /// <summary>Only the stores that are files (PST/OST with a path), as before Sources v2. Prefer <see cref="ListStores"/>.</summary>
    public static IReadOnlyList<OutlookStoreEntry> ListFileStores() =>
        ListStores().Where(s => !string.IsNullOrWhiteSpace(s.FilePath)).Select(s => new OutlookStoreEntry(s.DisplayName, s.FilePath!)).ToList();
}

/// <summary>A PST/OST file store in the Outlook profile.</summary>
public sealed record OutlookStoreEntry(string DisplayName, string FilePath);
