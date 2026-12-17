using System.Reflection;
using System.Runtime.InteropServices;
using Mailgrove.Agent.Cli;

namespace Mailgrove.Agent.Commands;

public sealed class VersionCommand : CliCommand
{
    public override string Path => "version";
    public override bool NeedsSettings => false;

    public static string AppVersion =>
        (Assembly.GetEntryAssembly() ?? typeof(VersionCommand).Assembly).GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "1.0.0";

    public override Task<int> RunAsync(CliContext ctx) =>
        Task.FromResult(ctx.Emit(new { name = "Mailgrove", appVersion = AppVersion, runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription },
            o => o.WriteLine("Mailgrove " + AppVersion)));
}
