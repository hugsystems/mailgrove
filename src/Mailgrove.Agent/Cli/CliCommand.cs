namespace Mailgrove.Agent.Cli;

/// <summary>
/// One command of the grammar <c>mailgrove &lt;noun&gt; &lt;verb&gt;</c>, one class per file (folder Commands). A command holds no rules of its own that
/// the GUI lacks: validation and safety rules live in Composition/Engine (ConfigurationEdits, ConfigurationRetention, ...).
/// </summary>
public abstract class CliCommand
{
    /// <summary>The words that select the command, e.g. "account add pst".</summary>
    public abstract string Path { get; }

    /// <summary>Synopsis of the positional arguments, e.g. "&lt;id&gt;"; empty if there are none.</summary>
    public virtual string PositionalHint => "";

    public virtual IReadOnlyList<OptionSpec> Options => [];
    public virtual int MinPositionals => 0;
    public virtual int MaxPositionals => 0;

    /// <summary>Whether settings.json is read before the command runs (not for version, help, about).</summary>
    public virtual bool NeedsSettings => true;

    /// <summary>The command can run long and answers to cancel.request (the app's "Cancel" button, "mailgrove cancel").</summary>
    public virtual bool Cancellable => false;

    /// <summary>Not listed in the help; kept for scripts that call the old flat commands.</summary>
    public virtual bool Hidden => false;

    public string[] Segments => Path.Split(' ');
    public string HelpKey => "Help." + Path.Replace(' ', '.');

    public abstract Task<int> RunAsync(CliContext ctx);
}
