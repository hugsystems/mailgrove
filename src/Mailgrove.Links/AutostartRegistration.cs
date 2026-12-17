using System;
using System.IO;
using Microsoft.Win32;

namespace Mailgrove.Links
{
    /// <summary>
    /// "Start with Windows": one value below HKCU\Software\Microsoft\Windows\CurrentVersion\Run that starts the app hidden in the
    /// notification area. The registry root is injected (the key that stands for HKCU\Software) so tests use their own sub key.
    /// Only the own value is ever written or removed.
    /// </summary>
    public sealed class AutostartRegistration
    {
        private readonly RegistryKey _softwareRoot;

        public AutostartRegistration(RegistryKey softwareRoot)
        {
            _softwareRoot = softwareRoot ?? throw new ArgumentNullException(nameof(softwareRoot));
        }

        public static AutostartRegistration ForCurrentUser()
        {
            return new AutostartRegistration(Registry.CurrentUser.CreateSubKey("Software")!);
        }

        public static string BuildCommand(string executablePath)
        {
            // Same path rules as the protocol registration.
            var protocolCommand = ProtocolRegistration.BuildCommand(executablePath);
            return protocolCommand.Substring(0, protocolCommand.Length - " \"%1\"".Length) + " " + AppIdentity.AutostartTrayArgument;
        }

        /// <summary>The command line stored in the Run value, or null.</summary>
        public string? GetCommand()
        {
            using (var run = _softwareRoot.OpenSubKey(AppIdentity.AutostartSubKey))
                return run?.GetValue(AppIdentity.AutostartValueName) as string;
        }

        public bool IsEnabled { get { return !string.IsNullOrWhiteSpace(GetCommand()); } }

        /// <summary>True if the value exists and starts exactly this exe.</summary>
        public bool IsEnabledFor(string executablePath)
        {
            return string.Equals(GetCommand(), BuildCommand(executablePath), StringComparison.OrdinalIgnoreCase);
        }

        public void Enable(string executablePath)
        {
            var command = BuildCommand(executablePath);
            using (var run = _softwareRoot.CreateSubKey(AppIdentity.AutostartSubKey)!)
                run.SetValue(AppIdentity.AutostartValueName, command, RegistryValueKind.String);
        }

        /// <summary>Removes the own value. Idempotent; does not create the Run key.</summary>
        public void Disable()
        {
            using (var run = _softwareRoot.OpenSubKey(AppIdentity.AutostartSubKey, true))
                run?.DeleteValue(AppIdentity.AutostartValueName, false);
        }
    }
}
