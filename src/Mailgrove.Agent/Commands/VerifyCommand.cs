using Mailgrove.Localization;
using System.Globalization;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Store;

namespace Mailgrove.Agent
{
    // "sync", "verify" and "status" with one entry per storage target (package S2).
    public static partial class AgentProgram
    {
        // ---------------------------------------------------------------- verify

        /// <summary>
        /// "verify": with several targets one entry per target plus the number of different mails ("local: 1 archive file, 124 messages, ok ·
        /// nas: 1 archive file, 124 messages, ok · distinct: 124 messages"): the sum over the copies looks like duplicates and is never shown.
        /// </summary>
        public static async Task<int> VerifyCommand(ParsedCommand cmd, IArchiveStore store, CancellationToken ct, TextWriter output, TextWriter error)
        {
            var deep = cmd.Flag("deep");
            if (store is IReplicaStore replica)
            {
                var report = await replica.VerifyPerTargetAsync(deep, ct);
                var parts = report.Targets.Select(VerifyEntry).Append(Loc.Format("Cli.Unique", Plural(report.UniqueMessages, "Unit.Mail")));
                output.WriteLine(Loc.Format("Cli.Checked", string.Join(" · ", parts)));
                var problems = report.Targets.SelectMany(t => t.Problems.Select(p => $"[{t.Target.DisplayName}] {p}")).ToList();
                output.WriteLine(Loc.Format("Cli.Problems", problems.Count));
                foreach (var p in problems.Take(100)) error.WriteLine(Loc.Format("Cli.Problem", p));
                return report.Ok ? 0 : 1;
            }

            var plain = await store.VerifyAsync(deep, ct);
            output.WriteLine(Loc.Format("Cli.Checked", Plural(plain.PacksChecked, "Unit.File") + ", " + Plural(plain.MessagesChecked, "Unit.Mail")));
            output.WriteLine(Loc.Format("Cli.Problems", plain.Problems.Count));
            foreach (var p in plain.Problems.Take(100)) error.WriteLine(Loc.Format("Cli.Problem", p));
            return plain.Ok ? 0 : 1;
        }

        private static string VerifyEntry(TargetVerifyResult t)
        {
            if (!t.Reachable) return Loc.Format("Cli.NotReachable", t.Target.DisplayName);
            var state = t.Problems.Count == 0 ? "ok" : Plural(t.Problems.Count, "Unit.Problem");
            // IMAP target (A3): "Packs" are the folders checked, "Messages" the mail copies.
            if (t.Target.IsImap) return $"{t.Target.DisplayName}: {Plural(t.Packs, "Unit.Folder")}, {Plural(t.Messages, "Unit.Mail")}, {state}";
            return $"{t.Target.DisplayName}: {Plural(t.Packs, "Unit.File")}, {Plural(t.Messages, "Unit.Mail")}, {state}";
        }

    }
}

namespace Mailgrove.Agent.Commands
{
    /// <summary>Checks the archive per storage location. Default and --sample: quick check; --deep: reads and hashes everything.</summary>
    public sealed class VerifyCliCommand : Cli.CliCommand
    {
        public override string Path => "verify";
        public override bool Cancellable => true;
        public override IReadOnlyList<Cli.OptionSpec> Options { get; } = [new("deep"), new("sample")];

        public override async Task<int> RunAsync(Cli.CliContext ctx)
        {
            if (ctx.Flag("deep") && ctx.Flag("sample")) return ctx.Usage(Loc.Get("Cli2.DeepSample"));
            var cmd = ctx.Invocation.ToParsed("verify");
            await using var store = ctx.Root.CreateStore(ctx.Settings);
            if (!ctx.Json) return await AgentProgram.VerifyCommand(cmd, store, ctx.Ct, ctx.Out, ctx.Err);

            var deep = ctx.Flag("deep");
            if (store is IReplicaStore replica)
            {
                var report = await replica.VerifyPerTargetAsync(deep, ctx.Ct);
                return ctx.Emit(new
                {
                    ok = report.Ok, deep, uniqueMessages = report.UniqueMessages,
                    targets = report.Targets.Select(t => new { id = t.Target.Id, name = t.Target.DisplayName, reachable = t.Reachable, packs = t.Packs, messages = t.Messages, problems = t.Problems }).ToList(),
                }, _ => { }, report.Ok ? 0 : 1);
            }
            var plain = await store.VerifyAsync(deep, ctx.Ct);
            return ctx.Emit(new { ok = plain.Ok, deep, packs = plain.PacksChecked, messages = plain.MessagesChecked, problems = plain.Problems }, _ => { }, plain.Ok ? 0 : 1);
        }
    }
}
