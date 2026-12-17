using System.Globalization;
using Mailgrove.Agent.Cli;
using Mailgrove.Contracts;
using Mailgrove.Engine.Gobd;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Commands;

/// <summary>Shared by the GoBD commands: the same rules as the settings page (<see cref="GobdService"/>).</summary>
internal static class GobdCli
{
    public static object View(AppSettings s) => new
    {
        enabled = s.GobdMode.Enabled,
        retentionYears = s.GobdMode.RetentionYears,
        enabledAt = s.GobdMode.EnabledAt,
        disabledAt = s.GobdMode.DisabledAt,
        locksActive = s.GobdMode.LockActive,
    };

    public static string State(GobdSettings g) => g.Enabled ? Loc.Get("Gobd.On") : g.LockActive ? Loc.Get("Gobd.OffLocksStay") : Loc.Get("Gobd.Off");

    public static bool TryDate(string? text, bool endOfDay, out DateTimeOffset? value)
    {
        value = null;
        if (text is null) return true;
        if (!DateTimeOffset.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)) return false;
        value = endOfDay ? d.AddDays(1).AddTicks(-1) : d;
        return true;
    }
}

/// <summary><c>mailgrove gobd on [--years 6|8|10]</c>: turns GoBD mode on. Asks for the period at a terminal (default 10).</summary>
public sealed class GobdOnCommand : CliCommand
{
    public override string Path => "gobd on";
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("years", "6|8|10"), new("dry-run")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        int? years = null;
        if (ctx.Opt("years") is { } text)
        {
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var y)) return Task.FromResult(ctx.Usage(Loc.Get("Gobd.BadYears")));
            years = y;
        }
        else if (!ctx.Settings.GobdMode.LockActive && ctx.Interactive && !ctx.Json && !ctx.Flag("yes"))
        {
            ctx.Err.Write(Loc.Format("Gobd.AskYears", GobdSettings.DefaultRetentionYears) + " ");
            var answer = ctx.In.ReadLine()?.Trim();
            if (!string.IsNullOrEmpty(answer))
            {
                if (!int.TryParse(answer, NumberStyles.None, CultureInfo.InvariantCulture, out var y)) return Task.FromResult(ctx.Usage(Loc.Get("Gobd.BadYears")));
                years = y;
            }
        }

        AppSettings after;
        try { after = GobdService.TurnOn(ctx.Settings, years, DateTimeOffset.UtcNow); }
        catch (GobdException ex) { return Task.FromResult(ctx.Fail(ex.Code, ex.Message, ExitCodes.Usage)); }

        if (ctx.Flag("dry-run"))
            return Task.FromResult(ctx.Emit(new { dryRun = true, gobd = GobdCli.View(after) }, o => { o.WriteLine(Loc.Get("Cli2.DryRunNothingSaved")); o.WriteLine(Loc.Format("Gobd.TurnedOn", after.GobdMode.RetentionYears)); }));
        if (!ctx.Settings.GobdMode.Enabled && ctx.RequireConfirmation(Loc.Format("Gobd.ConfirmOn", after.GobdMode.RetentionYears)) is { } refused) return Task.FromResult(refused);

        ctx.Save(after);
        var activation = GobdService.Activate(after);
        return Task.FromResult(ctx.Emit(new { gobd = GobdCli.View(after), anchored = activation.Anchored, notAnchoredYet = activation.Skipped }, o =>
        {
            o.WriteLine(Loc.Format("Gobd.TurnedOn", after.GobdMode.RetentionYears));
            foreach (var p in activation.Skipped) o.WriteLine(Loc.Format("Gobd.AnchorLater", p));
            o.WriteLine(Loc.Get("Gobd.NotCertified"));
        }));
    }
}

/// <summary><c>mailgrove gobd off</c>: stops new protection. Existing locks stay (docs/gobd.md).</summary>
public sealed class GobdOffCommand : CliCommand
{
    public override string Path => "gobd off";
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("reason", "text"), new("dry-run")];

    public override Task<int> RunAsync(CliContext ctx)
    {
        var before = ctx.Settings;
        if (!before.GobdMode.Enabled)
            return Task.FromResult(ctx.Emit(new { gobd = GobdCli.View(before), changed = false }, o => o.WriteLine(Loc.Get("Gobd.AlreadyOff"))));
        var after = GobdService.TurnOff(before, DateTimeOffset.UtcNow);
        if (ctx.Flag("dry-run"))
            return Task.FromResult(ctx.Emit(new { dryRun = true, gobd = GobdCli.View(after) }, o => { o.WriteLine(Loc.Get("Cli2.DryRunNothingSaved")); o.WriteLine(Loc.Get("Gobd.TurnedOff")); }));
        if (ctx.RequireConfirmation(Loc.Get("Gobd.ConfirmOff")) is { } refused) return Task.FromResult(refused);
        GobdService.RecordOff(before, ctx.Opt("reason"));   // never throws: a location that cannot be written is skipped
        ctx.Save(after);
        return Task.FromResult(ctx.Emit(new { gobd = GobdCli.View(after), changed = true }, o => { o.WriteLine(Loc.Get("Gobd.TurnedOff")); o.WriteLine(Loc.Get("Gobd.LocksStay")); }));
    }
}

/// <summary><c>mailgrove gobd status</c>: mode, period, earliest day a mail may be removed, and the chain check per storage location.</summary>
public sealed class GobdStatusCommand : CliCommand
{
    public override string Path => "gobd status";
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("probe")];

    public override async Task<int> RunAsync(CliContext ctx)
    {
        var s = ctx.Settings;
        var g = s.GobdMode;
        var earliest = GobdService.EarliestUnlock(s);
        var locations = new List<object>();
        var human = new List<string>();
        var allOk = true;
        foreach (var path in GobdService.Locations(s))
        {
            var check = await GobdChainCheck.Instance.CheckAsync(path, new IntegrityCheckOptions(g.Enabled), ctx.Ct);
            allOk &= check.Ok;
            var prot = ctx.Flag("probe") ? GobdStorageProbe.Probe(path) : null;
            locations.Add(new
            {
                path, chainChecked = check.Applicable, ok = check.Ok, journalLines = check.JournalLines, auditEntries = check.AuditLines,
                problems = check.Problems.Select(p => new { kind = p.Kind, file = p.File, line = p.Line, message = p.Message }).ToList(), notes = check.Notes,
                storage = prot is null ? null : new { kind = prot.Kind, readOnlyAttribute = prot.ReadOnlyAttribute },
            });
            human.Add($"{path}: " + (!check.Applicable ? Loc.Get("Gobd.NoChainYet") : check.Ok ? Loc.Format("Gobd.ChainOk", check.JournalLines, check.AuditLines) : Loc.Plural("Gobd.ChainBroken", check.Problems.Count)));
            foreach (var p in check.Problems.Take(20)) human.Add("  - " + p);
            if (prot is not null) human.Add("  " + Loc.Format("Gobd.StorageProbe", prot.Kind, prot.ReadOnlyAttribute is null ? Loc.Get("Gobd.Unknown") : Loc.Get(prot.ReadOnlyAttribute == true ? "Gobd.Yes" : "Gobd.No")));
        }
        return ctx.Emit(new { gobd = GobdCli.View(s), earliestUnlock = earliest, locations }, o =>
        {
            // The retention period is shown only while GoBD mode is on or its locks stay (a never-used "off" has no period to speak of).
            o.WriteLine(g.Enabled || g.LockActive ? Loc.Format("Gobd.StatusLine", GobdCli.State(g), g.RetentionYears) : Loc.Format("Gobd.StatusLineOff", GobdCli.State(g)));
            if (earliest is { } e) o.WriteLine(Loc.Format("Gobd.EarliestUnlock", e.ToLocalTime().ToString("d", Loc.Culture)));
            foreach (var l in human) o.WriteLine(l);
            o.WriteLine(Loc.Get("Gobd.NotCertified"));
        }, allOk ? ExitCodes.Ok : ExitCodes.Error);
    }
}

/// <summary><c>mailgrove gobd export &lt;folder&gt; [--from --to]</c>: the data handover for a tax audit (plain files and CSV).</summary>
public sealed class GobdExportCommand : CliCommand
{
    public override string Path => "gobd export";
    public override string PositionalHint => "<folder>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;
    public override bool Cancellable => true;
    public override IReadOnlyList<OptionSpec> Options { get; } = [new("from", "YYYY-MM-DD"), new("to", "YYYY-MM-DD")];

    public override async Task<int> RunAsync(CliContext ctx)
    {
        if (!GobdCli.TryDate(ctx.Opt("from"), false, out var from) || !GobdCli.TryDate(ctx.Opt("to"), true, out var to))
            return ctx.Usage(Loc.Get("Gobd.BadDate"));
        var location = GobdService.Locations(ctx.Settings).FirstOrDefault();
        if (location is null) return ctx.Fail("storage", Loc.Get("Gobd.NoLocation"), ExitCodes.StorageUnreachable);
        await using var store = ctx.Root.CreateStore(ctx.Settings);
        GobdExportResult result;
        try { result = await GobdExporter.ExportAsync(ctx.Settings, store, location, System.IO.Path.GetFullPath(ctx.Positional(0)), from, to, ctx.Ct); }
        catch (GobdException ex) { return ctx.Fail(ex.Code, ex.Message, ExitCodes.Usage); }
        var ok = result.Problems == 0;
        return ctx.Emit(new { ok, folder = result.Folder, mails = result.Mails, chainOk = result.ChainOk, problems = result.ProblemList.Take(100).ToList() }, o =>
        {
            o.WriteLine(Loc.Format("Gobd.Exported", result.Mails, result.Folder));
            o.WriteLine(ok ? Loc.Get("Gobd.ReportOk") : Loc.Plural("Gobd.ReportProblems", result.Problems));
            foreach (var p in result.ProblemList.Take(20)) ctx.Err.WriteLine("  - " + p);
        }, ok ? ExitCodes.Ok : ExitCodes.Error);
    }
}

/// <summary><c>mailgrove gobd procedure-doc &lt;file.md&gt;</c>: the procedure documentation template, filled with the real settings. Follows --lang.</summary>
public sealed class GobdProcedureDocCommand : CliCommand
{
    public override string Path => "gobd procedure-doc";
    public override string PositionalHint => "<file.md>";
    public override int MinPositionals => 1;
    public override int MaxPositionals => 1;

    public override Task<int> RunAsync(CliContext ctx)
    {
        var file = System.IO.Path.GetFullPath(ctx.Positional(0));
        if (File.Exists(file) && ctx.RequireConfirmation(Loc.Format("Gobd.ConfirmOverwrite", file)) is { } refused) return Task.FromResult(refused);
        var text = GobdProcedureDoc.Render(ctx.Settings, Loc.IsGerman, DateTimeOffset.UtcNow);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text, new System.Text.UTF8Encoding(false));
        var todos = text.Split(GobdProcedureDoc.Todo).Length - 1;
        return Task.FromResult(ctx.Emit(new { file, language = Loc.IsGerman ? "de" : "en", placeholders = todos }, o => o.WriteLine(Loc.Format("Gobd.ProcedureWritten", file, todos))));
    }
}
