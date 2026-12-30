using System.Text;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Cli;

/// <summary>
/// The one entry of the command line: finds the command, parses its options, loads the settings, sets the language, wires cancellation
/// (Ctrl+C and the app's cancel.request), runs the command and turns exceptions into errors. Nothing in here is specific to one command.
/// </summary>
public static class CliHost
{
    /// <summary>Set by <see cref="CliEntry"/> (Mailgrove.exe from a terminal): the console input belongs to the shell, so no prompts.</summary>
    internal static bool NoConsoleInput { get; set; }

    /// <summary>Replaceable in tests.</summary>
    public static ICliPlatform Platform { get; set; } = new WindowsCliPlatform();

    private static readonly UTF8Encoding Utf8 = new(false);

    public static async Task<int> RunAsync(string[] args, TextReader? input = null, TextWriter? output = null, TextWriter? error = null,
        bool? interactive = null, CancellationToken cancellation = default)
    {
        var real = output is null;
        if (real)
        {
            // Redirected output (the app or a test reads it) is UTF-8; otherwise umlauts arrive in the OEM code page.
            Console.OutputEncoding = Utf8;
            if (Console.IsInputRedirected) Console.InputEncoding = Utf8;
        }
        var @out = output ?? Console.Out;
        var err = error ?? Console.Error;
        var tokens = MoveLeadingGlobalOptions(args);

        // Language before anything is printed: --lang wins, then (later) ui.language from the settings, then Windows.
        if (LangOption(tokens) is { } early) Loc.Apply(early);

        if (tokens.Count == 0)
        {
            CliHelp.WriteTop(err);
            return ExitCodes.Usage;
        }
        if (tokens[0] is "--help" or "-h" or "-?" or "/?" or "help")
        {
            CliHelp.WriteTop(@out);
            return ExitCodes.Ok;
        }
        if (tokens[0] == "--version") tokens[0] = "version";

        var command = CliRegistry.Resolve(tokens);
        if (command is null)
        {
            var group = CliRegistry.GroupOf(tokens);
            if (group is not null)
            {
                var wantsHelp = tokens.Skip(1).Any(t => t is "--help" or "-h");
                CliHelp.WriteGroup(wantsHelp ? @out : err, group);
                return wantsHelp ? ExitCodes.Ok : ExitCodes.Usage;
            }
            var wantsJson = tokens.Contains("--json");
            var message = Loc.Format("Cli2.UnknownCommand", Short(tokens[0]));
            if (wantsJson) @out.WriteLine(CliContext.ToJsonLine(new { error = new { code = "usage", message } }));
            else { err.WriteLine(message); err.WriteLine(); CliHelp.WriteTop(err); }
            return ExitCodes.Usage;
        }

        var (inv, parseError) = CliArgs.Parse(command, tokens);
        if (inv is null)
        {
            if (tokens.Contains("--json")) @out.WriteLine(CliContext.ToJsonLine(new { error = new { code = "usage", message = parseError } }));
            else { err.WriteLine(parseError); err.WriteLine(); CliHelp.WriteCommand(err, command); }
            return ExitCodes.Usage;
        }
        if (inv.Help)
        {
            CliHelp.WriteCommand(@out, command);
            return ExitCodes.Ok;
        }

        var settingsFile = new SettingsService(inv.Get("settings"));
        var settings = new AppSettings();
        LegacyDataResult migration = new(LegacyDataOutcome.NotNeeded);
        if (command.NeedsSettings)
        {
            // First start after the rename Mailtresor to Mailgrove: take over the old local data folder (not with an explicit --settings file).
            if (inv.Get("settings") is null) migration = LegacyDataMigration.RunForCurrentUser();
            try { settings = settingsFile.Load(); }
            catch (InvalidDataException ex)
            {
                if (inv.Json) @out.WriteLine(CliContext.ToJsonLine(new { error = new { code = "settings-invalid", message = ex.Message } }));
                else err.WriteLine(ex.Message);
                return ExitCodes.Error;
            }
            Loc.Apply(inv.Get("lang") ?? settings.Ui.Language);
        }
        else if (inv.Get("lang") is null) Loc.Apply(null);

        ILog log = command.NeedsSettings ? new FileLog(Path.Combine(settings.LocalDataDir, "logs")) : NullLog.Instance;
        if (migration.Outcome != LegacyDataOutcome.NotNeeded)
        {
            var text = "Data taken over from Mailtresor: " + migration.Outcome + (migration.Message is null ? "" : " (" + migration.Message + ")");
            if (migration.Outcome == LegacyDataOutcome.Failed) { log.Warn(text); err.WriteLine(Loc.Format("Cli.Note", text)); } else log.Info(text);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var watchStop = new CancellationTokenSource();
        ConsoleCancelEventHandler? cancelHandler = null;
        if (real)
        {
            cancelHandler = (_, e) => { e.Cancel = true; cts.Cancel(); };
            Console.CancelKeyPress += cancelHandler;
        }

        // The app asks a running agent to stop through <localData>\cancel.request (a stale request is dropped first).
        if (command.Cancellable && command.NeedsSettings)
        {
            CancelRequest.Clear(settings.LocalDataDir);
            _ = CancelRequest.WatchAsync(settings.LocalDataDir, cts, TimeSpan.FromMilliseconds(500), watchStop.Token);
            // Outlook exports of a crashed earlier run (unencrypted mail content in %TEMP%): remove what is older than a day.
            Mailgrove.Sources.Launcher.MailTempFiles.DeleteOlderThan(TimeSpan.FromDays(1));
        }

        RealBackend.WarningSink = message =>
        {
            if (!inv.Json) err.WriteLine(Loc.Format("Cli.Note", message));
            log.Warn(message);
        };

        var ctx = new CliContext
        {
            Invocation = inv,
            Out = @out,
            Err = err,
            In = input ?? Console.In,
            Ct = cts.Token,
            Platform = Platform,
            Root = CompositionRoot.Current,
            SettingsFile = settingsFile,
            Log = log,
            Settings = settings,
            Interactive = interactive ?? (real && !NoConsoleInput && !Console.IsInputRedirected && !Console.IsOutputRedirected),
        };

        // An audit entry that could not be written never stops a command, but it is in the log.
        void AuditGap(Mailgrove.Engine.Gobd.AuditFailure f) => log.Warn(f.Text);
        Mailgrove.Engine.Gobd.AuditLog.Failed += AuditGap;
        try
        {
            return await command.RunAsync(ctx);
        }
        catch (OperationCanceledException)
        {
            return ctx.Fail("cancelled", Loc.Get("Cli.Cancelled"), ExitCodes.Cancelled);
        }
        catch (ConfigurationException ex)
        {
            return ctx.Fail(ex);
        }
        catch (Exception ex)
        {
            // Message only: never dump settings, URLs with credentials or stack data containing secrets.
            log.Error($"Command '{command.Path}' failed", ex);
            return ctx.Fail("failed", ex.Message);
        }
        finally
        {
            Mailgrove.Engine.Gobd.AuditLog.Failed -= AuditGap;
            watchStop.Cancel();
            if (cancelHandler is not null) Console.CancelKeyPress -= cancelHandler;
        }
    }

    /// <summary>"mailgrove --lang en --json status" works like "mailgrove status --lang en --json": global options before the command move behind it.</summary>
    internal static List<string> MoveLeadingGlobalOptions(IReadOnlyList<string> args)
    {
        var tokens = args.ToList();
        var moved = new List<string>();
        while (tokens.Count > 1 && tokens[0] is "--json" or "--yes" or "--lang" or "--settings")
        {
            var count = tokens[0] is "--lang" or "--settings" && tokens.Count > 2 ? 2 : 1;
            moved.AddRange(tokens.Take(count));
            tokens.RemoveRange(0, count);
        }
        tokens.AddRange(moved);
        return tokens;
    }

    private static string? LangOption(List<string> tokens)
    {
        var i = tokens.IndexOf("--lang");
        return i >= 0 && i + 1 < tokens.Count ? tokens[i + 1] : null;
    }

    private static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;
}
