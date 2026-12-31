namespace Mailgrove.Composition;

/// <summary>One row of the parity table: what the GUI can do and the CLI command for it.</summary>
public sealed record ParityEntry(string GuiAction, string Cli, string Note = "");

/// <summary>
/// "GUI action → CLI command". The same table is in docs/cli.md; a test keeps both in step and fails when a command of a
/// ViewModel (<c>[RelayCommand]</c>) has no row. A new GUI command therefore needs a CLI command first (or a documented reason).
/// </summary>
public static class ParityMap
{
    public static IReadOnlyList<ParityEntry> Entries { get; } =
    [
        // Commands of the ViewModels ([RelayCommand]): the names are those of the generated command properties without the suffix.
        new("StartRun", "mailgrove run"),
        new("CancelRun", "mailgrove cancel"),
        new("RebuildIndex", "mailgrove index rebuild", "Writes the whole index; local only."),
        new("VerifyArchive", "mailgrove verify [--deep|--sample]"),
        new("RefreshStorageStatus", "mailgrove storage status"),
        new("CancelSync", "mailgrove cancel"),
        new("CancelStorageTest", "Ctrl+C", "A running command is cancelled with Ctrl+C or by 'mailgrove cancel'."),
        new("UseSuggestedHotkey", "mailgrove hotkey set <keys>"),
        new("ResetHotkey", "mailgrove hotkey set Win+Shift+F"),
        new("FixSchedule", "mailgrove schedule repair", "The [Fix] button of the status bar: creates the Windows task again."),
        new("TurnOn", "mailgrove gobd on [--years 6|8|10]", "GoBD mode (Settings). Asks for the retention period."),
        new("TurnOff", "mailgrove gobd off", "GoBD mode. Only stops new protection; existing locks stay."),

        // Further actions of the windows (public methods of the ViewModels, buttons, menus).
        new("Setup assistant", "mailgrove setup"),
        new("Restore after losing the PC", "mailgrove restore <path>"),
        new("Search", "mailgrove search"),
        new("Hide duplicate emails", "mailgrove dedup [--apply]", "Not in the window yet. Without --apply it only counts; 'dedup undo <run-id>' takes a run back."),
        new("Advanced search", "mailgrove search", "The panel writes operators (from:, to:, cc:, subject:, body:, attachment:, folder:, after:, before:, has:attachment) into the search box; the command takes the same text."),
        new("Open message preview", "mailgrove preview"),
        new("Save message as file", "mailgrove extract"),
        new("Open message in Outlook", "mailgrove open"),
        new("List accounts", "mailgrove account list"),
        new("Show account details", "mailgrove account show"),
        new("Add account", "mailgrove account add"),
        new("Edit account", "mailgrove account set"),
        new("Remove account", "mailgrove account remove", "Needs --yes."),
        new("Check account connection", "mailgrove account test"),
        new("Find Outlook accounts", "mailgrove account discover"),
        new("Merge accounts", "mailgrove account group merge"),
        new("Unmerge account", "mailgrove account group unmerge"),
        new("Rename account group", "mailgrove account group rename"),
        new("Import PST once", "mailgrove import-pst", "--analyze shows mails, size, folders and time first; --address (several times for several addresses) sets the address; --from and --to take only a time range."),
        new("Put an import in the queue", "mailgrove import-pst --queue", "Returns at once. The import runs in the background, one after the other."),
        new("Show the import queue", "mailgrove import queue"),
        new("Pause or resume import", "mailgrove import pause|resume", "A paused import continues where it stopped."),
        new("Cancel import", "mailgrove import cancel", "Also takes a waiting import out of the queue. What was archived stays."),
        new("List imports", "mailgrove import list"),
        new("Change the address of an import", "mailgrove import set", "--address (several times for several addresses), --address none for no address. The address view follows."),
        new("Remove import entry", "mailgrove import remove", "Needs --yes. Emails stay, the PST file is not changed."),
        new("Archive view (sources or addresses)", "mailgrove config set", "Key ui.archiveView: sources or addresses."),
        new("List storage locations", "mailgrove storage list"),
        new("Add storage location", "mailgrove storage add"),
        new("Edit storage location", "mailgrove storage set"),
        new("Remove storage location", "mailgrove storage remove", "Needs --yes."),
        new("Test storage location", "mailgrove storage test"),
        new("Analyze new storage location", "mailgrove storage analyze"),
        new("Refill storage location", "mailgrove storage refill"),
        new("Show schedule", "mailgrove schedule show"),
        new("Change schedule", "mailgrove schedule set"),
        new("Show retention", "mailgrove retention show"),
        new("Change retention", "mailgrove retention set"),
        new("Show GoBD status", "mailgrove gobd status", "Mode, earliest unlock day, chain check per storage location."),
        new("Export for a tax audit (GoBD)", "mailgrove gobd export <folder>", "--from and --to filter by mail date."),
        new("Procedure documentation template (GoBD)", "mailgrove gobd procedure-doc <file.md>", "Filled with the real settings, English or German (--lang)."),
        new("Audit log (Runs page, filter Audit)", "mailgrove gobd status", "The window shows audit.jsonl; the export holds the file."),
        new("Show or edit settings", "mailgrove config show|get|set"),
        new("Export or import settings", "mailgrove config export|import|validate"),
        new("Store or remove a password", "mailgrove credential set|remove|test"),
        new("Show runs", "mailgrove runs list|show"),
        new("Show status", "mailgrove status"),
        new("Show log", "mailgrove log tail"),
        new("Check search index", "mailgrove index status"),
        new("Outlook add-in", "mailgrove addin status|enable|disable|register|unregister"),
        new("Autostart", "mailgrove autostart on|off"),
        new("Language", "mailgrove language set"),
        new("Check for updates", "mailgrove update check|apply"),
        new("About and licenses", "mailgrove about [--licenses]"),
    ];
}
