using Mailgrove.App.Helpers;
using Mailgrove.Localization;
using Mailgrove.App.Services.Integration;

namespace Mailgrove.App.Services.Fakes;

/// <summary>
/// In-memory stand-in for Mailgrove.OutlookAddin.Register.exe with the same output lines and exit codes
/// (0 ok, 1 error, 2 wrong usage). Used by the demo mode and by tests: nothing is written to the registry.
/// </summary>
public sealed class FakeAddinRunner : IAddinRunner
{
    public bool IsAvailable { get; set; } = true;
    public bool Installed { get; set; }
    /// <summary>Simulated run time (demo mode shows the switch working).</summary>
    public TimeSpan Delay { get; set; } = TimeSpan.Zero;
    /// <summary>Every call, in order.</summary>
    public List<string[]> Calls { get; } = [];
    /// <summary>Returns a result to replace the default behaviour of a call; null keeps the default.</summary>
    public Func<string[], AddinRunResult?>? Override { get; set; }

    public async Task<AddinRunResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var args = arguments.ToArray();
        Calls.Add(args);
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
        if (Override?.Invoke(args) is { } replaced) return replaced;
        switch (args.FirstOrDefault())
        {
            case "status":
                return new AddinRunResult(true, 0, Installed
                    ? "Outlook add-in: registered\r\n  COM class: yes\r\n  ProgID: yes\r\n  Outlook entry: yes (LoadBehavior 3)\r\n  File: C:\\Demo\\Mailgrove.OutlookAddin.dll\r\nProtocol mailgrove://: registered (C:\\Demo\\Mailgrove.App.exe)"
                    : "Outlook add-in: not registered.\r\nProtocol mailgrove://: not registered");
            case "install":
                Installed = true;
                return new AddinRunResult(true, 0, "Outlook add-in registered (current user only): C:\\Demo\\Mailgrove.OutlookAddin.dll\r\nOutlook must be restarted to load the add-in.");
            case "uninstall":
                Installed = false;
                return new AddinRunResult(true, 0, "Outlook add-in removed.");
            default:
                return new AddinRunResult(true, 2, "Usage:");
        }
    }
}
