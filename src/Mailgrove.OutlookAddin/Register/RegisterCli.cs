using System;
using System.IO;
using Microsoft.Win32;
using Mailgrove.Links;

namespace Mailgrove.OutlookAddin.Register
{
    /// <summary>
    /// install   [--dll &lt;path&gt;] [--app &lt;App.exe&gt;] [--no-outlook-key]   registers the add-in (and, with --app, the link protocol) for the current user
    /// uninstall [--with-protocol]                    removes the add-in (and optionally the link protocol)
    /// status                                         shows what is registered
    /// Hidden: --registry-root &lt;HKCU-path&gt; (must start with Software\MailgroveTest_) for tests.
    /// Exit codes: 0 ok, 1 error, 2 wrong usage.
    /// </summary>
    public static class RegisterCli
    {
        private const string TestRootPrefix = @"Software\MailgroveTest_";

        public static int Run(string[] args, TextWriter output)
        {
            if (args == null || args.Length == 0) return Usage(output);
            var command = args[0].ToLowerInvariant();
            if (command != "install" && command != "uninstall" && command != "status") return Usage(output);

            string? dll = null, app = null, root = null;
            var withProtocol = false; var noOutlookKey = false;
            for (var i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--dll": if (++i >= args.Length) return Usage(output); dll = args[i]; break;
                    case "--app": if (++i >= args.Length) return Usage(output); app = args[i]; break;
                    case "--registry-root": if (++i >= args.Length) return Usage(output); root = args[i]; break;
                    case "--with-protocol": withProtocol = true; break;
                    case "--no-outlook-key": noOutlookKey = true; break;
                    default: return Usage(output);
                }
            }

            RegistryKey software;
            if (root == null) software = AddinRegistration.OpenUserSoftware64();
            else
            {
                if (!root.StartsWith(TestRootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    output.WriteLine("Error: --registry-root is only allowed for test keys under HKCU\\" + TestRootPrefix + "*.");
                    return 2;
                }
                using (var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64)) software = hkcu.CreateSubKey(root)!;
            }

            using (software)
            {
                var addin = new AddinRegistration(software);
                var protocol = new ProtocolRegistration(software);
                var legacy = new LegacyRegistrationCleanup(software);
                try
                {
                    switch (command)
                    {
                        case "install": return Install(addin, protocol, legacy, dll, app, !noOutlookKey, output);
                        case "uninstall": return Uninstall(addin, protocol, withProtocol, output);
                        default: return Status(addin, protocol, legacy, output);
                    }
                }
                catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
                {
                    output.WriteLine("Error: " + ex.Message);
                    return 1;
                }
            }
        }

        private static int Install(AddinRegistration addin, ProtocolRegistration protocol, LegacyRegistrationCleanup legacy, string? dll, string? app, bool writeOutlookKey, TextWriter output)
        {
            var dllPath = Path.GetFullPath(dll ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Mailgrove.OutlookAddin.dll"));
            if (!File.Exists(dllPath))
            {
                output.WriteLine("Error: add-in file not found: " + dllPath);
                return 1;
            }
            addin.Install(dllPath, writeOutlookKey);
            output.WriteLine("Outlook add-in registered (current user only" + (writeOutlookKey ? "" : ", without Outlook entry") + "): " + dllPath);
            if (app != null)
            {
                protocol.Register(Path.GetFullPath(app));
                output.WriteLine("Protocol " + AppIdentity.ProtocolScheme + ":// registered: " + app);
            }
            // Registrations of the previous product name (Mailtresor): only those that point to a Mailtresor program.
            foreach (var item in legacy.RemoveAll()) output.WriteLine("Old Mailtresor registration removed: " + item);
            output.WriteLine("Outlook must be restarted to load the add-in.");
            return 0;
        }

        private static int Uninstall(AddinRegistration addin, ProtocolRegistration protocol, bool withProtocol, TextWriter output)
        {
            addin.Uninstall();
            output.WriteLine("Outlook add-in removed.");
            if (withProtocol)
            {
                protocol.Unregister();
                output.WriteLine("Protocol " + AppIdentity.ProtocolScheme + ":// removed.");
            }
            return 0;
        }

        private static int Status(AddinRegistration addin, ProtocolRegistration protocol, LegacyRegistrationCleanup legacy, TextWriter output)
        {
            var s = addin.GetStatus();
            if (!s.AnythingPresent) output.WriteLine("Outlook add-in: not registered.");
            else
            {
                output.WriteLine("Outlook add-in: " + (s.IsComplete ? "registered" : "incompletely registered"));
                output.WriteLine("  COM class: " + (s.ClsidRegistered ? "yes" : "no"));
                output.WriteLine("  ProgID: " + (s.ProgIdRegistered ? "yes" : "no"));
                output.WriteLine("  Search pane (task pane): " + (s.PaneRegistered ? "yes" : "no (reinstall)"));
                output.WriteLine("  Outlook entry: " + (s.OutlookKeyPresent ? "yes" : "no") + (s.LoadBehavior.HasValue ? " (LoadBehavior " + s.LoadBehavior + ")" : ""));
                if (s.AssemblyPath != null) output.WriteLine("  File: " + s.AssemblyPath + (File.Exists(s.AssemblyPath) ? "" : " (MISSING)"));
            }
            var p = protocol.GetStatus();
            output.WriteLine(p.IsRegistered ? "Protocol " + AppIdentity.ProtocolScheme + "://: registered (" + p.ExecutablePath + ")" : "Protocol " + AppIdentity.ProtocolScheme + "://: not registered");
            if (legacy.AnythingPresent()) output.WriteLine("Old Mailtresor registration: present (removed by \"install\" or at app start)");
            return 0;
        }

        private static int Usage(TextWriter output)
        {
            output.WriteLine("Usage:");
            output.WriteLine("  Mailgrove.OutlookAddin.Register.exe install [--dll <path>] [--app <App.exe>] [--no-outlook-key]");
            output.WriteLine("  Mailgrove.OutlookAddin.Register.exe uninstall [--with-protocol]");
            output.WriteLine("  Mailgrove.OutlookAddin.Register.exe status");
            return 2;
        }
    }
}
