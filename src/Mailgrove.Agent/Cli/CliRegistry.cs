using Mailgrove.Agent.Commands;

namespace Mailgrove.Agent.Cli;

/// <summary>All commands. The order is the order of the help.</summary>
public static class CliRegistry
{
    public static IReadOnlyList<CliCommand> All { get; } = Create();

    private static List<CliCommand> Create() =>
    [
        new SetupCommand(),
        new RestoreCommand(),
        new AccountListCommand(), new AccountShowCommand(), new AccountAddImapCommand(), new AccountAddPstCommand(), new AccountAddOutlookCommand(),
        new AccountSetCommand(), new AccountRemoveCommand(), new AccountTestCommand(), new AccountDiscoverCommand(),
        new AccountGroupMergeCommand(), new AccountGroupUnmergeCommand(), new AccountGroupRenameCommand(),
        new ImportListCommand(), new ImportRemoveCommand(), new ImportQueueCommand(), new ImportCancelCommand(), new ImportPauseCommand(), new ImportResumeCommand(), new ImportSetCommand(), new ImportWorkerCommand(),
        new StorageListCommand(), new StorageAddCommand(), new StorageSetCommand(), new StorageRemoveCommand(), new StorageTestCommand(),
        new StorageAnalyzeCommand(), new StorageRefillCommand(), new StorageStatusCommand(),
        new ScheduleShowCommand(), new ScheduleSetCommand(), new ScheduleRepairCommand(),
        new RetentionShowCommand(), new RetentionSetCommand(),
        new GobdOnCommand(), new GobdOffCommand(), new GobdStatusCommand(), new GobdExportCommand(), new GobdProcedureDocCommand(),
        new ConfigShowCommand(), new ConfigGetCommand(), new ConfigSetCommand(), new ConfigExportCommand(), new ConfigImportCommand(), new ConfigValidateCommand(),
        new CredentialSetCommand(), new CredentialRemoveCommand(), new CredentialTestCommand(),
        new RunCliCommand(), new CancelCommand(), new StatusCliCommand(), new RunsListCommand(), new RunsShowCommand(), new LogTailCommand(),
        new SearchCliCommand(), new PreviewCliCommand(), new ExtractCliCommand(), new OpenCommand(),
        new VerifyCliCommand(), new DedupCommand(), new DedupUndoCommand(), new DedupRunsCommand(), new IndexRebuildCommand(), new IndexStatusCommand(),
        new AddinCommand("status"), new AddinCommand("enable"), new AddinCommand("disable"), new AddinCommand("register"), new AddinCommand("unregister"),
        new AutostartCommand(true), new AutostartCommand(false),
        new HotkeySetCommand(), new LanguageSetCommand(),
        new UpdateCheckCommand(), new UpdateApplyCommand(),
        new VersionCommand(), new AboutCommand(),
        // The first flat commands of the agent (scripts, the app, the Outlook add-in and the scheduled task call them): unchanged.
        new LegacyAccountsCommand(), new LegacyImportPstCommand(), new LegacyRebuildIndexCommand(), new LegacyTestStorageCommand(), new LegacySyncCommand(),
    ];

    /// <summary>The command whose path is the longest prefix of the tokens, or null.</summary>
    public static CliCommand? Resolve(IReadOnlyList<string> tokens) =>
        All.Where(c => Matches(c, tokens)).OrderByDescending(c => c.Segments.Length).FirstOrDefault();

    private static bool Matches(CliCommand c, IReadOnlyList<string> tokens)
    {
        var s = c.Segments;
        if (tokens.Count < s.Length) return false;
        for (var i = 0; i < s.Length; i++)
            if (!string.Equals(tokens[i], s[i], StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>The group (first word, or first two words) the tokens start, if the verb is missing or wrong: "account", "account group".</summary>
    public static string? GroupOf(IReadOnlyList<string> tokens)
    {
        if (tokens.Count == 0) return null;
        if (tokens.Count > 1 && All.Any(c => c.Segments.Length > 2 && string.Equals(c.Segments[0], tokens[0], StringComparison.OrdinalIgnoreCase)
                                             && string.Equals(c.Segments[1], tokens[1], StringComparison.OrdinalIgnoreCase)))
            return (tokens[0] + " " + tokens[1]).ToLowerInvariant();
        return All.Any(c => c.Segments.Length > 1 && string.Equals(c.Segments[0], tokens[0], StringComparison.OrdinalIgnoreCase)) ? tokens[0].ToLowerInvariant() : null;
    }
}
