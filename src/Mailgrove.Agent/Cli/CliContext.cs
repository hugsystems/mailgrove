using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Localization;

namespace Mailgrove.Agent.Cli;

/// <summary>Exit codes of the CLI. 3 and 4 are inherited from the first agent commands and stay as they are.</summary>
public static class ExitCodes
{
    public const int Ok = 0;
    public const int Error = 1;
    public const int Usage = 2;
    /// <summary>Partly done (some items failed), or another run holds the run lock.</summary>
    public const int Partial = 3;
    /// <summary>The archive storage is not reachable.</summary>
    public const int StorageUnreachable = 4;
    public const int Cancelled = 130;
}

/// <summary>Everything a command needs: the parsed line, the streams, the loaded settings, the seams to the system, and the output helpers.</summary>
public sealed class CliContext
{
    public const int JsonVersion = 1;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,   // umlauts stay readable; still valid JSON
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public required CliInvocation Invocation { get; init; }
    public required TextWriter Out { get; init; }
    public required TextWriter Err { get; init; }
    public required TextReader In { get; init; }
    public required CancellationToken Ct { get; init; }
    public required ICliPlatform Platform { get; init; }
    public required CompositionRoot Root { get; init; }
    public required SettingsService SettingsFile { get; init; }
    public required ILog Log { get; init; }

    /// <summary>A person sits at a terminal (input and output are not redirected): confirmations may be asked.</summary>
    public bool Interactive { get; init; }

    public Func<string, string?> GetEnvironment { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>The settings as loaded at the start. After a change use <see cref="Save"/>.</summary>
    public AppSettings Settings { get; set; } = new();

    public bool Json => Invocation.Json;
    public string? Opt(string name) => Invocation.Get(name);
    public bool Flag(string name) => Invocation.Has(name);
    public string Positional(int index) => Invocation.Positionals[index];
    public ICredentialStore Credentials => Root.CreateCredentials();

    // ---------------------------------------------------------------------------------------------------------- output

    /// <summary>
    /// Writes the result: with --json one object <c>{"version":1, ...data}</c> on one line, otherwise <paramref name="human"/>.
    /// <paramref name="data"/> must serialize to a JSON object.
    /// </summary>
    public int Emit(object data, Action<TextWriter> human, int exit = ExitCodes.Ok)
    {
        if (Json) Out.WriteLine(ToJsonLine(data));
        else human(Out);
        return exit;
    }

    public static string ToJsonLine(object data, IReadOnlyList<string>? warnings = null, bool dryRun = false)
    {
        var node = JsonSerializer.SerializeToNode(data, JsonOptions) as JsonObject ?? new JsonObject();
        var result = new JsonObject { ["version"] = JsonVersion };
        foreach (var p in node.ToList())
        {
            node.Remove(p.Key);
            result[p.Key] = p.Value;
        }
        if (dryRun) result["dryRun"] = true;
        if (warnings is { Count: > 0 }) result["warnings"] = JsonSerializer.SerializeToNode(warnings, JsonOptions);
        return result.ToJsonString(JsonOptions);
    }

    /// <summary>An error as <c>{"version":1,"error":{"code","message"}}</c> on stdout (--json) or as text on stderr.</summary>
    public int Fail(string code, string message, int exit = ExitCodes.Error)
    {
        if (Json) Out.WriteLine(ToJsonLine(new { error = new { code, message } }));
        else Err.WriteLine(Loc.Format("Cli.Error", message));
        return exit;
    }

    public int Usage(string message) => Fail("usage", message, ExitCodes.Usage);

    /// <summary>Maps a refused configuration change to an error. "Confirmation required" is a usage problem (exit 2).</summary>
    public int Fail(ConfigurationException ex) =>
        Fail(ex.Code, ex.Message, ex.Code == ConfigurationCodes.ConfirmationRequired ? ExitCodes.Usage : ExitCodes.Error);

    public void Warn(string text)
    {
        if (!Json) Err.WriteLine(Loc.Format("Cli.Note", text));
    }

    // ------------------------------------------------------------------------------------------------ safety and secrets

    /// <summary>
    /// Dangerous actions (delete, overwrite) need <c>--yes</c>. At a terminal without it the question is asked; without a terminal the command
    /// refuses with exit 2. Returns null when it may go on, otherwise the exit code to return.
    /// </summary>
    public int? RequireConfirmation(string reason)
    {
        if (Invocation.Yes) return null;
        if (Interactive && !Json)
        {
            Err.Write(Loc.Format("Cli2.AskContinue", reason) + " ");
            var answer = In.ReadLine()?.Trim();
            if (answer is not null && (answer.Equals("y", StringComparison.OrdinalIgnoreCase) || answer.Equals("yes", StringComparison.OrdinalIgnoreCase)
                || answer.Equals("j", StringComparison.OrdinalIgnoreCase) || answer.Equals("ja", StringComparison.OrdinalIgnoreCase)))   // L10N-DATA: "j"/"ja" are accepted input for "yes" (the answer is typed, not shown); everything else cancels
                return null;
            return Fail("cancelled", Loc.Get("Cli.Cancelled"), ExitCodes.Cancelled);
        }
        return Fail(ConfigurationCodes.ConfirmationRequired, Loc.Format("Cli2.NeedYes", reason), ExitCodes.Usage);
    }

    /// <summary>
    /// The secret of a command: one line from standard input (<c>--password-stdin</c>) or the value of the environment variable named by
    /// <c>--password-env NAME</c>. A password is never an argument value: it would show up in the process list and in shell history.
    /// Returns null if neither was given; throws <see cref="ConfigurationException"/> if the source is empty.
    /// </summary>
    public string? ReadSecret()
    {
        if (Flag("password-stdin"))
        {
            var line = In.ReadLine();
            if (string.IsNullOrEmpty(line)) throw new ConfigurationException(ConfigurationCodes.Invalid, Loc.Get("Cli2.StdinEmpty"));
            return line;
        }
        if (Opt("password-env") is { } name)
        {
            var value = GetEnvironment(name);
            if (string.IsNullOrEmpty(value)) throw new ConfigurationException(ConfigurationCodes.Invalid, Loc.Format("Cli2.EnvEmpty", name));
            return value;
        }
        return null;
    }

    // ------------------------------------------------------------------------------------------------------- settings

    /// <summary>Validates and saves. The settings file is written atomically; the new settings become <see cref="Settings"/>.</summary>
    public void Save(AppSettings settings)
    {
        SettingsFile.Save(settings);
        Settings = settings;
    }

    /// <summary>Applies a configuration change (shared service): shows warnings, asks for the confirmation of destructive changes, saves.</summary>
    public int Apply(ConfigurationChange change, object data, Action<TextWriter> human)
    {
        // --dry-run: the same checks and the same output, but nothing is saved and nothing is asked.
        var dryRun = Flag("dry-run");
        if (!dryRun && change.Destructive && RequireConfirmation(change.DestructiveReason ?? "") is { } refused) return refused;
        foreach (var w in change.Warnings) Warn(w);
        if (!dryRun) Save(change.Settings);
        if (Json) Out.WriteLine(ToJsonLine(data, change.Warnings, dryRun));
        else
        {
            if (dryRun) Out.WriteLine(Loc.Get("Cli2.DryRunNothingSaved"));
            human(Out);
        }
        return ExitCodes.Ok;
    }
}
