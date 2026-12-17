using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

public sealed class AccountAddImapCommand : CliCommand
{
    public override string Path => "account add imap";

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new("host", "name"), new("port", "number"), new("no-ssl"), new("name", "text"), new("id", "slug"), new("email", "address"),
        new("user", "login"), new("password-stdin"), new("password-env", "NAME"),
    ];

    public override Task<int> RunAsync(CliContext ctx)
    {
        if (ctx.Opt("host") is not { } host) return Task.FromResult(ctx.Usage(Loc.Format("Cli2.OptionRequired", "--host")));
        if (!TryInt(ctx.Opt("port"), 993, out var port)) return Task.FromResult(ctx.Usage(Loc.Format("Cli2.NumberExpected", "--port")));
        var secret = ctx.ReadSecret();
        var user = ctx.Opt("user");
        if (secret is not null && string.IsNullOrWhiteSpace(user)) return Task.FromResult(ctx.Usage(Loc.Format("Cli2.OptionRequired", "--user")));
        if (secret is null && !string.IsNullOrWhiteSpace(user)) ctx.Warn(Loc.Get("Cli2.UserNeedsPassword"));

        var change = ConfigurationEdits.AddImapAccount(ctx.Settings, new ImapAccountRequest(host, ctx.Opt("id"), ctx.Opt("name"), port, !ctx.Flag("no-ssl"), ctx.Opt("email")));
        var account = change.Settings.Accounts[^1];
        // The credential first: an account without its password is useless, a password without its account is only a stray entry.
        if (secret is not null) new CredentialService(ctx.Credentials).Set(account.CredentialTarget!, user!, secret);
        return Task.FromResult(ctx.Apply(change, new { account = CliViews.Account(change.Settings, account, null), credentialStored = secret is not null }, o =>
        {
            o.WriteLine(Loc.Format("Cli2.AccountAdded", account.Id));
            if (secret is null) o.WriteLine(Loc.Format("Cli2.NeedPassword", account.CredentialTarget));
        }));
    }

    internal static bool TryInt(string? text, int fallback, out int value)
    {
        value = fallback;
        return text is null || int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value);
    }
}
