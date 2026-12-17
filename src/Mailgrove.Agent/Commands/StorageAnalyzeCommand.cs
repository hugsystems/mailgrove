using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>Looks at a location before it is added (what it holds, what it lacks, free space). Writes nothing.</summary>
public sealed class StorageAnalyzeCommand : CliCommand
{
    public override string Path => "storage analyze";
    public override string PositionalHint => "[<id>]";
    public override int MaxPositionals => 1;
    public override bool Cancellable => true;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("path", "folder")];

    public override async Task<int> RunAsync(CliContext ctx)
    {
        StorageTarget candidate;
        if (ctx.Opt("path") is { Length: > 0 } path)
        {
            var unc = path.TrimStart().StartsWith(@"\\", StringComparison.Ordinal);
            candidate = new StorageTarget { Id = "candidate", DisplayName = path, Kind = unc ? StorageKind.SmbShare : StorageKind.LocalFolder, Path = path };
        }
        else if (ctx.Invocation.Positionals.Count == 1) candidate = ConfigurationEdits.FindStorage(ctx.Settings, ctx.Positional(0));
        else return ctx.Usage(Loc.Get("Cli2.IdOrPath"));

        var a = await StorageAnalyzer.AnalyzeAsync(candidate, ctx.Settings, ctx.Credentials, null, null, null, ctx.Ct);
        var data = new
        {
            state = a.State.ToString(), message = a.Message, canAdd = a.CanAdd, canCopy = a.CanCopy, requiresConfirmation = a.RequiresConfirmationToAdd,
            archive = new { packs = a.ArchivePacks, messages = a.ArchiveMessages, bytes = a.ArchiveBytes },
            missing = new { packs = a.MissingPacks, messages = a.MissingMessages, bytes = a.MissingBytes },
            space = new { freeBytes = a.FreeBytes, totalBytes = a.TotalBytes, requiredFreeBytes = a.RequiredFreeBytes, enough = a.EnoughSpace, warning = a.SpaceWarning },
            suggestedPath = a.SuggestedPath,
        };
        return ctx.Emit(data, o =>
        {
            o.WriteLine(a.Message ?? a.State.ToString());
            if (a.SpaceWarning is { Length: > 0 } w) o.WriteLine(w);
            if (a.SuggestedPath is { Length: > 0 } s) o.WriteLine(Loc.Format("Cli2.SuggestedPath", s));
        }, a.State == NewTargetState.Unreachable ? ExitCodes.StorageUnreachable : ExitCodes.Ok);
    }
}
