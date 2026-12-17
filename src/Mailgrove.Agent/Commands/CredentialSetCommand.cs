using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>
/// Stores a password in the Windows Credential Manager. The target is an account id, a storage location id, or the full target name.
/// The password comes from standard input (--password-stdin) or from an environment variable (--password-env NAME), never from an argument.
/// </summary>
public sealed class CredentialSetCommand : CliCommand
{
    public override string Path => "credential set";
    public override string PositionalHint => "<account-id|storage-id|target>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("user", "login"), new("password-stdin"), new("password-env", "NAME")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        var target = ResolveTarget(ctx.Settings, ctx.Positional(0));
        var secret = ctx.ReadSecret();
        if (secret is null) return Task.FromResult(ctx.Usage(Loc.Get("Cli2.PasswordSource")));
        var user = ctx.Opt("user");
        // Without --user the stored user stays (a password change); a new entry needs one.
        user ??= ctx.Credentials.Read(target)?.User;
        if (string.IsNullOrWhiteSpace(user)) return Task.FromResult(ctx.Usage(Loc.Format("Cli2.OptionRequired", "--user")));
        new CredentialService(ctx.Credentials).Set(target, user, secret);
        return Task.FromResult(ctx.Emit(new { target, user, stored = true }, o => o.WriteLine(Loc.Format("Cli2.CredentialStored", target))));
    }

    /// <summary>An account id or storage id selects its credential target; anything else is taken as the target name.</summary>
    internal static string ResolveTarget(Contracts.AppSettings s, string name)
    {
        var account = s.Accounts.FirstOrDefault(a => a.Id.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (account is not null) return account.CredentialTarget ?? CredentialTargets.ForAccount(account.Id);
        var storage = s.Storages.FirstOrDefault(t => t.Id.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (storage is not null)
            return storage.CredentialTarget ?? (storage.IsImap ? CredentialTargets.ForImapStorage(storage.Id) : CredentialTargets.ForStorage(storage.Id));
        return name;
    }
}
