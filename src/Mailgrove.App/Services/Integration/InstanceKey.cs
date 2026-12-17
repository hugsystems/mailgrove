using System.Security.Cryptography;
using System.Text;
using Mailgrove.Links;

namespace Mailgrove.App.Services.Integration;

/// <summary>
/// Which running instance a start belongs to (Windows App SDK AppInstance key). The demo mode and runs with their own data
/// directory (tests, screenshots) get separate keys, so they never hand their start over to a real user instance and
/// never receive the links meant for it.
/// </summary>
public static class InstanceKey
{
    public const string DataDirPrefix = "mailgrove-data-";
    public const string CapturePrefix = "mailgrove-capture-";

    public static string For(bool demo, string? dataDir, bool capture = false, int processId = 0)
    {
        // A screenshot run (--capture) must never redirect to another instance: it renders its own window and exits.
        if (capture) return CapturePrefix + processId;
        if (demo) return AppIdentity.InstanceKeyDemo;
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            var normalized = dataDir.Trim().TrimEnd('\\', '/').ToUpperInvariant();
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
            return DataDirPrefix + Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
        }
        return AppIdentity.InstanceKeyMain;
    }

    /// <summary>
    /// True for the demo mode and for runs with MAILGROVE_DATA_DIR: they must not change the user's registry
    /// (protocol, autostart, jump list).
    /// </summary>
    public static bool IsIsolatedRun(bool demo, string? dataDir) => demo || !string.IsNullOrWhiteSpace(dataDir);
}
