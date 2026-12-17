using Mailgrove.App.Helpers;
using Mailgrove.Localization;
using Mailgrove.Contracts;
using Mailgrove.Links;

namespace Mailgrove.App.Services.Integration;

/// <summary>
/// Applies the per-user Windows integration from the settings: link protocol (at start) and autostart (on save).
/// The registrations are injected; null means "do not touch the registry" (demo mode, test data directory).
/// </summary>
public sealed class ShellIntegration
{
    private readonly ProtocolRegistration? _protocol;
    private readonly AutostartRegistration? _autostart;
    private readonly string _exePath;

    public ShellIntegration(ProtocolRegistration? protocol, AutostartRegistration? autostart, string exePath)
    {
        _protocol = protocol; _autostart = autostart; _exePath = exePath;
    }

    /// <summary>Registers or updates the protocol when the setting is on. Returns null when nothing was done (off or no registry).</summary>
    public ProtocolSyncResult? ApplyProtocol(IntegrationSettings settings)
    {
        if (_protocol is null || !settings.RegisterProtocolOnStart) return null;
        return _protocol.EnsureCurrent(_exePath);
    }

    /// <summary>Sets or removes the autostart entry to match the setting. Returns an error text, or null.</summary>
    public string? ApplyAutostart(IntegrationSettings settings)
    {
        if (_autostart is null) return null;
        try
        {
            if (settings.AutostartInTray)
            {
                if (!_autostart.IsEnabledFor(_exePath)) _autostart.Enable(_exePath);
            }
            else if (_autostart.IsEnabled) _autostart.Disable();
            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException)
        {
            return L10n.Format("Shell.AutostartFailed", ex.Message);
        }
    }
}
