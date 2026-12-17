using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>Adds a storage location. A new location starts empty: "storage refill" copies the archive to it (the GUI offers the same after "Add").</summary>
public sealed class StorageAddCommand : CliCommand
{
    public override string Path => "storage add";
    public override string PositionalHint => "[<path>]";
    public override int MaxPositionals => 1;

    public override IReadOnlyList<OptionSpec> Options { get; } =
    [
        new("kind", "local|smb|imap"), new("path", "folder"), new("name", "text"), new("id", "slug"), new("optional"),
        new("host", "name"), new("port", "number"), new("no-ssl"), new("base-folder", "folder"),
        new("user", "login"), new("password-stdin"), new("password-env", "NAME"),
    ];

    public override Task<int> RunAsync(CliContext ctx)
    {
        var path = ctx.Opt("path") ?? (ctx.Invocation.Positionals.Count > 0 ? ctx.Positional(0) : null);
        var kind = ctx.Opt("kind")?.ToLowerInvariant() switch
        {
            "local" => StorageKind.LocalFolder, "smb" => StorageKind.SmbShare, "imap" => StorageKind.Imap,
            null => ctx.Opt("host") is not null ? StorageKind.Imap : path is not null && path.TrimStart().StartsWith(@"\\", StringComparison.Ordinal) ? StorageKind.SmbShare : StorageKind.LocalFolder,
            _ => (StorageKind?)null,
        };
        if (kind is null) return Task.FromResult(ctx.Usage(Loc.Get("Cli2.KindValue")));
        if (!AccountAddImapCommand.TryInt(ctx.Opt("port"), StorageTarget.DefaultImapPort, out var port)) return Task.FromResult(ctx.Usage(Loc.Format("Cli2.NumberExpected", "--port")));
        var secret = ctx.ReadSecret();
        var user = ctx.Opt("user");
        if (secret is not null && string.IsNullOrWhiteSpace(user) && kind != StorageKind.LocalFolder) return Task.FromResult(ctx.Usage(Loc.Format("Cli2.OptionRequired", "--user")));
        var name = ctx.Opt("name") ?? (kind == StorageKind.Imap ? ctx.Opt("host") : path is null ? null : System.IO.Path.GetFileName(path.TrimEnd('\\', '/')) is { Length: > 0 } f ? f : path);
        if (name is null) return Task.FromResult(ctx.Usage(Loc.Format("Cli2.OptionRequired", "--name")));

        var change = ConfigurationEdits.AddStorage(ctx.Settings, new StorageRequest(kind.Value, name, path, ctx.Opt("id"), !ctx.Flag("optional"), ctx.Opt("host"), port,
            !ctx.Flag("no-ssl"), user, ctx.Opt("base-folder") ?? StorageTarget.DefaultImapBaseFolder, HasCredential: secret is not null));
        var target = change.Settings.Storages[^1];
        if (secret is not null && target.CredentialTarget is { Length: > 0 } credential)
            new CredentialService(ctx.Credentials).Set(credential, user ?? "", secret);
        return Task.FromResult(ctx.Apply(change, new { storage = CliViews.Storage(target, null) }, o =>
        {
            o.WriteLine(Loc.Format("Cli2.StorageAdded", target.Id));
            o.WriteLine(Loc.Format("Cli2.StorageRefillHint", target.Id));
        }));
    }
}
