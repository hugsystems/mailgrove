using Mailgrove.Agent;

// The agent also runs from the install folder (scheduled task, command line). "update check|apply" need Velopack to know that
// folder; this does nothing else (the hooks belong to the app) and never applies an update by itself.
Velopack.VelopackApp.Build().SetAutoApplyOnStartup(false).Run();

return await AgentProgram.RunAsync(args);

namespace Mailgrove.Agent
{
    /// <summary>
    /// Entry of mailgrove.exe / Mailgrove.Agent.exe. The commands live one per file in Commands/, the grammar and the output rules in Cli/.
    /// Exit codes: 0 ok, 1 error, 2 usage, 3 partly done or another run holds the lock, 4 archive not reachable, 130 cancelled.
    /// </summary>
    public static partial class AgentProgram
    {
        public static Task<int> RunAsync(string[] args) => Cli.CliHost.RunAsync(args);
    }
}
