using System;
using System.IO;

namespace Mailgrove.Links
{
    /// <summary>
    /// The identifiers of the previous product name (Mailtresor). They exist only for the migration and clean-up of old
    /// installations (data folder, registrations, scheduled task); nothing else may use them.
    /// Legacy (Mailtresor): removable after 2.0, together with its tests.
    /// </summary>
    public static class LegacyIdentity
    {
        public const string ProductName = "Mailtresor";
        /// <summary>Old data folder below %LOCALAPPDATA%.</summary>
        public const string DataFolderName = "Mailtresor";
        public const string ProtocolScheme = "mailtresor";
        public const string AddinProgId = "Mailtresor.OutlookAddin";
        /// <summary>CLSID of the old add-in (without braces).</summary>
        public const string AddinClsid = "FBED0A58-A9A3-4C0B-ADCB-116FB7C75CC9";
        public const string AddinClsidBraced = "{" + AddinClsid + "}";
        /// <summary>Value name below HKCU\...\Run.</summary>
        public const string AutostartValueName = "Mailtresor";
        /// <summary>Task of the Windows Task Scheduler.</summary>
        public const string TaskName = "\\Mailtresor\\Archivlauf";   // L10N-DATA: the old German task name
        /// <summary>Marker file in the old data folder after the data was taken over.</summary>
        public const string MovedMarkerFileName = "MOVED-TO-MAILGROVE.txt";
        /// <summary>File name prefix of all old executables and DLLs (Mailtresor.App.exe, Mailtresor.Agent.exe, Mailtresor.OutlookAddin.dll ...).</summary>
        public const string BinaryPrefix = "Mailtresor.";

        /// <summary>
        /// True if the path (or the command line that starts with it) names an old Mailtresor program: its file name starts with
        /// "Mailtresor." and it is an .exe or .dll. Registrations that point anywhere else are never touched.
        /// </summary>
        public static bool IsLegacyBinary(string? pathOrCommand)
        {
            if (string.IsNullOrWhiteSpace(pathOrCommand)) return false;
            var path = ExtractPath(pathOrCommand!);
            if (path == null) return false;
            string name;
            try { name = Path.GetFileName(path); }
            catch (ArgumentException) { return false; }
            if (!name.StartsWith(BinaryPrefix, StringComparison.OrdinalIgnoreCase)) return false;
            return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>First element of a command line: quoted path, or the text up to the first space.</summary>
        internal static string? ExtractPath(string command)
        {
            command = command.Trim();
            if (command.StartsWith("\"", StringComparison.Ordinal))
            {
                var end = command.IndexOf('"', 1);
                return end > 1 ? command.Substring(1, end - 1) : null;
            }
            // file:///C:/... URIs (CodeBase) are converted by the caller; here only plain paths.
            var lower = command.ToLowerInvariant();
            foreach (var ext in new[] { ".exe", ".dll" })
            {
                var i = lower.IndexOf(ext, StringComparison.Ordinal);
                if (i > 0) return command.Substring(0, i + ext.Length);
            }
            var space = command.IndexOf(' ');
            return space > 0 ? command.Substring(0, space) : command;
        }
    }
}
