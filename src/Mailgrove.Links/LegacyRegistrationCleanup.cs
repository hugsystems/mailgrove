using System;
using System.Collections.Generic;
using Microsoft.Win32;

namespace Mailgrove.Links
{
    /// <summary>
    /// Removes the per-user registrations of the previous product name (Mailtresor): link protocol mailtresor://, the Outlook add-in
    /// Mailtresor.OutlookAddin with its old CLSID (both registry views) and the autostart value. Every item is only removed when it
    /// points to an old Mailtresor program (see <see cref="LegacyIdentity.IsLegacyBinary"/>); anything else is left alone.
    /// The registry root is injected (the key that stands for HKCU\Software), so tests use their own sub key.
    /// Legacy (Mailtresor): removable after 2.0, together with its tests.
    /// </summary>
    public sealed class LegacyRegistrationCleanup
    {
        private readonly RegistryKey _softwareRoot;

        public LegacyRegistrationCleanup(RegistryKey softwareRoot)
        {
            _softwareRoot = softwareRoot ?? throw new ArgumentNullException(nameof(softwareRoot));
        }

        private static string ProtocolPath { get { return AppIdentity.ClassesSubKey + "\\" + LegacyIdentity.ProtocolScheme; } }
        private static string ClsidPath { get { return AppIdentity.ClassesSubKey + @"\CLSID\" + LegacyIdentity.AddinClsidBraced; } }
        private static string ClsidWowPath { get { return AppIdentity.ClassesSubKey + @"\WOW6432Node\CLSID\" + LegacyIdentity.AddinClsidBraced; } }
        private static string ProgIdPath { get { return AppIdentity.ClassesSubKey + "\\" + LegacyIdentity.AddinProgId; } }
        private static string OutlookPath { get { return AppIdentity.OutlookAddinsSubKey + "\\" + LegacyIdentity.AddinProgId; } }

        /// <summary>Removes everything that is found and belongs to Mailtresor. Returns one text per removed item (empty: nothing to do).</summary>
        public IReadOnlyList<string> RemoveAll()
        {
            var removed = new List<string>();
            if (RemoveProtocol()) removed.Add("Protocol " + LegacyIdentity.ProtocolScheme + "://");
            if (RemoveAddin()) removed.Add("Outlook add-in " + LegacyIdentity.AddinProgId);
            if (RemoveAutostart()) removed.Add("Autostart entry " + LegacyIdentity.AutostartValueName);
            return removed;
        }

        /// <summary>True if any legacy registration is present (whether or not it would be removed).</summary>
        public bool AnythingPresent()
        {
            using (var p = _softwareRoot.OpenSubKey(ProtocolPath)) if (p != null) return true;
            using (var c = _softwareRoot.OpenSubKey(ClsidPath)) if (c != null) return true;
            using (var w = _softwareRoot.OpenSubKey(ClsidWowPath)) if (w != null) return true;
            using (var g = _softwareRoot.OpenSubKey(ProgIdPath)) if (g != null) return true;
            using (var o = _softwareRoot.OpenSubKey(OutlookPath)) if (o != null) return true;
            return GetAutostartCommand() != null;
        }

        /// <summary>Removes HKCU\Software\Classes\mailtresor if it is a URL protocol whose command starts an old Mailtresor exe.</summary>
        public bool RemoveProtocol()
        {
            using (var key = _softwareRoot.OpenSubKey(ProtocolPath))
            {
                if (key == null || key.GetValue("URL Protocol") == null) return false;
                using (var cmd = key.OpenSubKey(@"shell\open\command"))
                    if (!LegacyIdentity.IsLegacyBinary(cmd?.GetValue("") as string)) return false;
            }
            _softwareRoot.DeleteSubKeyTree(ProtocolPath, false);
            return true;
        }

        /// <summary>
        /// Removes the old add-in: Outlook key, ProgID and CLSID (64-bit and WOW6432Node branch). A registered CLSID must point to an
        /// old Mailtresor DLL; if it points to something else, nothing is removed. Without a CLSID the leftovers (ProgID, Outlook key)
        /// are removed when they carry the old name.
        /// </summary>
        public bool RemoveAddin()
        {
            var clsidState = CheckClsid(ClsidPath);
            var wowState = CheckClsid(ClsidWowPath);
            if (clsidState == ClsidState.Foreign || wowState == ClsidState.Foreign) return false;

            var any = false;
            if (clsidState == ClsidState.Legacy) { _softwareRoot.DeleteSubKeyTree(ClsidPath, false); any = true; }
            if (wowState == ClsidState.Legacy) { _softwareRoot.DeleteSubKeyTree(ClsidWowPath, false); any = true; }

            // The ProgID only if it names the old CLSID (it is our own name, but never remove a foreign registration under it).
            using (var p = _softwareRoot.OpenSubKey(ProgIdPath + @"\CLSID"))
            {
                var v = p?.GetValue("") as string;
                if (p != null && (v == null || string.Equals(v, LegacyIdentity.AddinClsidBraced, StringComparison.OrdinalIgnoreCase)))
                {
                    _softwareRoot.DeleteSubKeyTree(ProgIdPath, false);
                    any = true;
                }
            }
            using (var o = _softwareRoot.OpenSubKey(OutlookPath))
            {
                if (o != null) { _softwareRoot.DeleteSubKeyTree(OutlookPath, false); any = true; }
            }
            return any;
        }

        private enum ClsidState { Absent, Legacy, Foreign }

        private ClsidState CheckClsid(string path)
        {
            using (var key = _softwareRoot.OpenSubKey(path))
            {
                if (key == null) return ClsidState.Absent;
                using (var inproc = key.OpenSubKey("InprocServer32"))
                {
                    var codeBase = inproc?.GetValue("CodeBase") as string;
                    return LegacyIdentity.IsLegacyBinary(ToLocalPath(codeBase)) ? ClsidState.Legacy : ClsidState.Foreign;
                }
            }
        }

        private static string? ToLocalPath(string? codeBase)
        {
            if (string.IsNullOrWhiteSpace(codeBase)) return null;
            try { return new Uri(codeBase!).LocalPath; } catch (UriFormatException) { return codeBase; }
        }

        private string? GetAutostartCommand()
        {
            using (var run = _softwareRoot.OpenSubKey(AppIdentity.AutostartSubKey))
                return run?.GetValue(LegacyIdentity.AutostartValueName) as string;
        }

        /// <summary>Removes the Run value "Mailtresor" if it starts an old Mailtresor exe.</summary>
        public bool RemoveAutostart()
        {
            if (!LegacyIdentity.IsLegacyBinary(GetAutostartCommand())) return false;
            using (var run = _softwareRoot.OpenSubKey(AppIdentity.AutostartSubKey, true))
                run?.DeleteValue(LegacyIdentity.AutostartValueName, false);
            return true;
        }

        /// <summary>The old autostart command line if the value exists and starts an old Mailtresor exe (so the new autostart can be set accordingly).</summary>
        public bool HasLegacyAutostart() { return LegacyIdentity.IsLegacyBinary(GetAutostartCommand()); }
    }
}
