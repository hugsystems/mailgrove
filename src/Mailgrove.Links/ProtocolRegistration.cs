using System;
using System.IO;
using Microsoft.Win32;

namespace Mailgrove.Links
{
    public sealed class ProtocolStatus
    {
        public ProtocolStatus(bool isRegistered, string? command, string? executablePath)
        {
            IsRegistered = isRegistered; Command = command; ExecutablePath = executablePath;
        }
        public bool IsRegistered { get; }
        public string? Command { get; }
        public string? ExecutablePath { get; }
    }

    public enum ProtocolSyncResult { AlreadyCurrent, Registered, Updated }

    /// <summary>
    /// Registers the URL protocol for the current user (HKCU\Software\Classes\&lt;scheme&gt;), no admin rights needed.
    /// The registry root is injected: it is the key that stands for HKCU\Software, so tests can use their own sub key.
    /// </summary>
    public sealed class ProtocolRegistration
    {
        private readonly RegistryKey _softwareRoot;
        private readonly string _scheme;

        public ProtocolRegistration(RegistryKey softwareRoot, string? scheme = null)
        {
            _softwareRoot = softwareRoot ?? throw new ArgumentNullException(nameof(softwareRoot));
            _scheme = scheme ?? AppIdentity.ProtocolScheme;
        }

        /// <summary>Registration below the real HKCU\Software.</summary>
        public static ProtocolRegistration ForCurrentUser()
        {
            return new ProtocolRegistration(Registry.CurrentUser.CreateSubKey("Software")!);
        }

        private string SchemePath { get { return AppIdentity.ClassesSubKey + "\\" + _scheme; } }

        /// <summary>Writes the protocol with the command <c>"exe" "%1"</c>. Overwrites an existing registration.</summary>
        public void Register(string executablePath)
        {
            var command = BuildCommand(executablePath);

            using (var key = _softwareRoot.CreateSubKey(SchemePath)!)
            {
                key.SetValue("", AppIdentity.ProtocolDisplayName);
                key.SetValue("URL Protocol", "");
                using (var icon = key.CreateSubKey("DefaultIcon")!)
                    icon.SetValue("", "\"" + executablePath + "\",0");
                using (var cmd = key.CreateSubKey(@"shell\open\command")!)
                    cmd.SetValue("", command);
            }
        }

        /// <summary>
        /// Registers the protocol if it is missing, or rewrites it if it points to another exe (or has a broken command).
        /// Leaves a correct registration untouched. Used at app start.
        /// </summary>
        public ProtocolSyncResult EnsureCurrent(string executablePath)
        {
            var wanted = BuildCommand(executablePath); // validates the path
            var status = GetStatus();
            if (!status.IsRegistered)
            {
                Register(executablePath);
                return ProtocolSyncResult.Registered;
            }
            if (string.Equals(status.Command, wanted, StringComparison.OrdinalIgnoreCase)) return ProtocolSyncResult.AlreadyCurrent;
            Register(executablePath);
            return ProtocolSyncResult.Updated;
        }

        internal static string BuildCommand(string executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath)) throw new ArgumentException("Path is empty.", nameof(executablePath));
            if (executablePath.IndexOf('"') >= 0) throw new ArgumentException("Path contains a quote.", nameof(executablePath));
            if (!Path.IsPathRooted(executablePath) || executablePath.StartsWith("\\", StringComparison.Ordinal) && !executablePath.StartsWith("\\\\", StringComparison.Ordinal))
                throw new ArgumentException("Path must be absolute.", nameof(executablePath));
            return "\"" + executablePath + "\" \"%1\"";
        }

        /// <summary>Removes the protocol, but only if it is a URL protocol key (has the "URL Protocol" value). Idempotent.</summary>
        public void Unregister()
        {
            using (var key = _softwareRoot.OpenSubKey(SchemePath))
            {
                if (key == null) return;
                if (key.GetValue("URL Protocol") == null) return; // not a protocol registration: leave it
            }
            _softwareRoot.DeleteSubKeyTree(SchemePath, false);
        }

        public ProtocolStatus GetStatus()
        {
            using (var key = _softwareRoot.OpenSubKey(SchemePath))
            {
                if (key == null || key.GetValue("URL Protocol") == null) return new ProtocolStatus(false, null, null);
                using (var cmd = key.OpenSubKey(@"shell\open\command"))
                {
                    var command = cmd?.GetValue("") as string;
                    if (string.IsNullOrWhiteSpace(command)) return new ProtocolStatus(false, null, null);
                    return new ProtocolStatus(true, command, ExtractExecutable(command!));
                }
            }
        }

        /// <summary>
        /// True if the scheme is registered for this user or the machine (merged view HKEY_CLASSES_ROOT).
        /// This is what the shell uses, so it answers "will Process.Start on a link work?".
        /// </summary>
        public static bool IsSchemeKnownToShell(string? scheme = null)
        {
            var s = scheme ?? AppIdentity.ProtocolScheme;
            using (var key = Registry.ClassesRoot.OpenSubKey(s))
            {
                if (key == null || key.GetValue("URL Protocol") == null) return false;
                using (var cmd = key.OpenSubKey(@"shell\open\command"))
                    return !string.IsNullOrWhiteSpace(cmd?.GetValue("") as string);
            }
        }

        internal static string? ExtractExecutable(string command)
        {
            command = command.Trim();
            if (command.StartsWith("\"", StringComparison.Ordinal))
            {
                var end = command.IndexOf('"', 1);
                return end > 1 ? command.Substring(1, end - 1) : null;
            }
            var space = command.IndexOf(' ');
            return space > 0 ? command.Substring(0, space) : command;
        }
    }
}
