using Mailgrove.Agent.Cli;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Agent
{
    public static partial class AgentProgram
    {
        /// <summary>
        /// "storage test" (formerly "test-storage"): checks the storage targets and prints a ✓/!/✗ list with the measured values. Passwords are never printed.
        /// --path tests one folder that is not configured (the Windows logon of the current user is used, nothing is saved).
        /// </summary>
        public static async Task<int> TestStorage(ParsedCommand cmd, AppSettings settings, CancellationToken ct, TextWriter? output = null)
        {
            var o = output ?? Console.Out;
            if (!TryTestOptions(cmd, out var options, out var optionError))
            {
                Console.Error.WriteLine(optionError);
                return 2;
            }
            var targets = SelectTestTargets(cmd, settings, out var selectError);
            if (targets is null)
            {
                Console.Error.WriteLine(selectError);
                return 1;
            }

            var credentials = RealBackend.CreateCredentialStore();
            var allOk = true;
            foreach (var target in targets)
            {
                o.WriteLine(Loc.Format("Cli.TestHeader", target.DisplayName, target.Kind switch { StorageKind.SmbShare => "SMB", StorageKind.Imap => "IMAP", _ => Loc.Get("Cli.KindLocal") }, target.Path));
                var progress = new StorageProgress();
                var report = await StorageTester.RunAsync(target, credentials, options, progress, ct);
                foreach (var step in report.Steps)
                    o.WriteLine($"  {step.Symbol} {step.Name}: {step.Detail}");
                if (report.Assessment is { Length: > 0 } a) o.WriteLine("  → " + a);
                o.WriteLine("  " + (report.Ok ? Loc.Get("Cli.ResultOk") : report.Cancelled ? Loc.Get("Cli.ResultCancelled") : Loc.Get("Cli.ResultProblems")));
                allOk &= report.Ok;
            }
            return allOk ? 0 : 1;
        }

        internal static bool TryTestOptions(ParsedCommand cmd, out StorageTestOptions options, out string? error)
        {
            options = new StorageTestOptions();
            error = null;
            if (cmd.Option("size-mb") is not { } size) return true;
            if (!int.TryParse(size, out var mb) || mb < 1 || mb > 100_000)
            {
                error = Loc.Get("Cli.SizeRange");
                return false;
            }
            options = options with { ThroughputMegabytes = mb };
            return true;
        }

        /// <summary>The targets a test runs against: --path (ad hoc), --id, or all active ones. Null with an error text if there is nothing to test.</summary>
        internal static List<StorageTarget>? SelectTestTargets(ParsedCommand cmd, AppSettings settings, out string? error)
        {
            error = null;
            if (cmd.Option("path") is { Length: > 0 } adHoc)
            {
                var unc = adHoc.TrimStart().StartsWith(@"\\", StringComparison.Ordinal);
                return [new StorageTarget { Id = "pfad", DisplayName = adHoc, Kind = unc ? StorageKind.SmbShare : StorageKind.LocalFolder, Path = adHoc }];
            }
            if (cmd.Option("id") is { } id)
            {
                var one = settings.Storages.FirstOrDefault(t => t.Id == id);
                if (one is null) { error = Loc.Format("Cli.StorageUnknownId", id); return null; }
                return [one];
            }
            var targets = settings.ActiveStorages().ToList();
            if (targets.Count == 0) { error = Loc.Get("Run.NoStorageActive"); return null; }
            return targets;
        }
    }
}

namespace Mailgrove.Agent.Commands
{
    public sealed class StorageTestCommand : CliCommand
    {
        public override string Path => "storage test";
        public override string PositionalHint => "[<id>]";
        public override int MaxPositionals => 1;
        public override bool Cancellable => true;
        public override IReadOnlyList<OptionSpec> Options { get; } = [new("path", "folder"), new("size-mb", "number")];

        public override async Task<int> RunAsync(CliContext ctx)
        {
            var cmd = ctx.Invocation.ToParsed("test-storage");
            if (ctx.Invocation.Positionals.Count == 1) cmd = cmd with { Options = new Dictionary<string, string?>(cmd.Options, StringComparer.OrdinalIgnoreCase) { ["id"] = ctx.Positional(0) }, Positional = null };
            return await Run(ctx, cmd);
        }

        internal static async Task<int> Run(CliContext ctx, ParsedCommand cmd)
        {
            if (!ctx.Json) return await AgentProgram.TestStorage(cmd, ctx.Settings, ctx.Ct, ctx.Out);
            if (!AgentProgram.TryTestOptions(cmd, out var options, out var optionError)) return ctx.Usage(optionError!);
            var targets = AgentProgram.SelectTestTargets(cmd, ctx.Settings, out var selectError);
            if (targets is null) return ctx.Fail("not-found", selectError!);
            var results = new List<object>();
            var allOk = true;
            foreach (var target in targets)
            {
                var report = await StorageTester.RunAsync(target, ctx.Credentials, options, null, ctx.Ct);
                allOk &= report.Ok;
                results.Add(new
                {
                    id = target.Id, name = target.DisplayName, kind = CliViews.KindName(target.Kind), ok = report.Ok, cancelled = report.Cancelled,
                    assessment = report.Assessment, steps = report.Steps.Select(s => new { name = s.Name, symbol = s.Symbol.ToString(), detail = s.Detail }).ToList(),
                });
            }
            return ctx.Emit(new { ok = allOk, results }, _ => { }, allOk ? ExitCodes.Ok : ExitCodes.Error);
        }
    }

    /// <summary>The old flat name "test-storage", unchanged for scripts.</summary>
    public sealed class LegacyTestStorageCommand : CliCommand
    {
        public override string Path => "test-storage";
        public override bool Hidden => true;
        public override bool Cancellable => true;
        public override IReadOnlyList<OptionSpec> Options { get; } = [new("id", "id"), new("path", "folder"), new("size-mb", "number")];
        public override Task<int> RunAsync(CliContext ctx) => StorageTestCommand.Run(ctx, ctx.Invocation.ToParsed("test-storage"));
    }
}
