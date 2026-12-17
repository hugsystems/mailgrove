using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>
/// The setup assistant without questions: storage location, IMAP account, PST file, schedule. Everything is optional; options that are left out keep
/// their default (--accept-defaults says so explicitly and is what a script passes when it sets nothing else). The password comes from stdin or an
/// environment variable. A PC that already has accounts needs --yes: setup replaces the storage locations and adds the account.
/// </summary>
public sealed class SetupCommand : CliCommand
{
    public override string Path => "setup";

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new("storage", "path"), new("imap-host", "name"), new("imap-port", "number"), new("no-ssl"), new("user", "login"), new("email", "address"),
        new("password-stdin"), new("password-env", "NAME"), new("pst", "file"), new("pst-once"), new("schedule", "hourly|daily|manual"), new("at", "HH:mm"),
        new("accept-defaults"), new("dry-run"),
    ];

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var given = new[] { "storage", "imap-host", "pst", "schedule" }.Any(ctx.Flag);
        if (!given && !ctx.Flag("accept-defaults")) return ctx.Usage(Loc.Get("Cli2.SetupNothing"));
        if (ctx.Flag("imap-host") && ctx.Flag("pst")) return ctx.Usage(Loc.Get("Cli2.SetupOneAccount"));

        var settings = ctx.Settings;
        var existing = settings.Accounts.Count > 0 || File.Exists(ctx.SettingsFile.FilePath);
        if (existing && !ctx.Flag("dry-run") && ctx.RequireConfirmation(Loc.Get("Cli2.SetupExisting")) is { } refused) return refused;

        var warnings = new List<string>();
        if (ctx.Opt("storage") is { } folder)
        {
            var unc = folder.TrimStart().StartsWith(@"\\", StringComparison.Ordinal);
            var target = new StorageTarget { Id = unc ? "share" : StorageTarget.DefaultLocalId, DisplayName = unc ? Loc.Get("Restore.Target.Share") : Loc.Get("Restore.Target.Local"),
                Kind = unc ? StorageKind.SmbShare : StorageKind.LocalFolder, Path = folder.Trim() };
            var problems = StorageValidation.ValidateSet([target]);
            if (problems.Count > 0) return ctx.Fail(ConfigurationCodes.Invalid, string.Join(" ", problems));
            settings = settings with { Storages = [target] };
        }
        else if (settings.Storages.Count == 0) settings = settings with { Storages = [StorageTarget.CreateDefaultLocal()] };

        string? secret = null;
        string? credentialTarget = null;
        string? user = ctx.Opt("user");
        if (ctx.Opt("imap-host") is { } host)
        {
            if (!AccountAddImapCommand.TryInt(ctx.Opt("imap-port"), 993, out var port)) return ctx.Usage(Loc.Format("Cli2.NumberExpected", "--imap-port"));
            secret = ctx.ReadSecret();
            if (secret is not null && string.IsNullOrWhiteSpace(user)) return ctx.Usage(Loc.Format("Cli2.OptionRequired", "--user"));
            var change = ConfigurationEdits.AddImapAccount(settings, new ImapAccountRequest(host, null, ctx.Opt("email") ?? user, port, !ctx.Flag("no-ssl"), ctx.Opt("email") ?? user));
            settings = change.Settings;
            credentialTarget = settings.Accounts[^1].CredentialTarget;
            if (secret is null) warnings.Add(Loc.Format("Cli2.NeedPassword", credentialTarget));
        }
        else if (ctx.Opt("pst") is { } pst)
        {
            settings = ConfigurationEdits.AddPstAccount(settings, pst, oneTime: ctx.Flag("pst-once")).Settings;
        }

        if (ctx.Opt("schedule") is { } mode) settings = ConfigurationEdits.SetSchedule(settings, mode, ctx.Opt("at")).Settings;

        var all = ConfigurationValidator.Validate(settings);
        // A new IMAP account without its password counts as incomplete only for "config validate"; setup tells and goes on.
        all = all.Where(p => !p.Contains(Loc.Get("Storage.Invalid.NoCredentials"), StringComparison.Ordinal)).ToList();
        if (all.Count > 0) return ctx.Fail(ConfigurationCodes.Invalid, string.Join(" ", all));

        if (!ctx.Flag("dry-run"))
        {
            if (secret is not null && credentialTarget is not null) new CredentialService(ctx.Credentials).Set(credentialTarget, user!, secret);
            ctx.Save(settings);
            if (ctx.Opt("schedule") is not null && await ctx.Platform.ApplyScheduleAsync(settings.Schedule, ctx.Ct) is { } note) warnings.Add(note);
        }
        foreach (var w in warnings) ctx.Warn(w);
        return ctx.Emit(new
        {
            dryRun = ctx.Flag("dry-run"), storages = settings.Storages.Select(t => CliViews.Storage(t, null)).ToList(),
            accounts = settings.Accounts.Select(a => CliViews.Account(settings, a, null)).ToList(), schedule = settings.Schedule.Mode.ToString().ToLowerInvariant(),
            credentialStored = secret is not null, warnings,
        }, o =>
        {
            o.WriteLine(Loc.Get(ctx.Flag("dry-run") ? "Cli2.SetupDry" : "Cli2.SetupDone"));
            o.WriteLine(Loc.Get("Cli2.SetupNext"));
        });
    }
}
