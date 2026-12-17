using System;
using System.IO;
using Microsoft.Win32;
using Mailgrove.Links;

namespace Mailgrove.OutlookAddin
{
    public sealed class AddinStatus
    {
        public bool ClsidRegistered { get; set; }
        /// <summary>CLSID below Classes\WOW6432Node (what 32-bit Office sees on 64-bit Windows).</summary>
        public bool ClsidWow6432Registered { get; set; }
        /// <summary>True when the machine is 64-bit, i.e. the WOW6432Node entry is expected.</summary>
        public bool ExpectsWow6432 { get; set; }
        public bool ProgIdRegistered { get; set; }
        /// <summary>The ActiveX host class of the task pane (since brief O4); an older installation lacks it and needs "install" again.</summary>
        public bool PaneRegistered { get; set; }
        public bool OutlookKeyPresent { get; set; }
        public int? LoadBehavior { get; set; }
        public string? AssemblyPath { get; set; }
        public bool AnythingPresent { get { return ClsidRegistered || ClsidWow6432Registered || ProgIdRegistered || PaneRegistered || OutlookKeyPresent; } }
        public bool IsComplete { get { return ClsidRegistered && (ClsidWow6432Registered || !ExpectsWow6432) && ProgIdRegistered && PaneRegistered && OutlookKeyPresent; } }
    }

    /// <summary>
    /// Per-user COM registration without regasm and without admin rights. The registry root is injected:
    /// it is the key that stands for HKCU\Software (tests use their own sub key).
    /// Bitness (verified on Windows 11): below HKCU\Software\Classes the ProgID keys are shared between the 32-bit and
    /// 64-bit registry view, but CLSID is NOT: 32-bit Office reads Classes\WOW6432Node\CLSID. Therefore the CLSID is
    /// written to both places (the root must be the 64-bit view, see ForCurrentUser). The AnyCPU assembly is then
    /// loaded through mscoree.dll by whichever Outlook (32 or 64 bit) is running. HKCU\Software\Microsoft\Office is shared.
    /// </summary>
    public sealed class AddinRegistration
    {
        private const string RuntimeVersion = "v4.0.30319";
        private const string ManagedCategory = "{62C8FE65-4EBB-45e7-B440-6E39B2CDBF29}"; // .NET category, as regasm writes it

        private readonly RegistryKey _softwareRoot;
        private readonly bool _wow6432;

        /// <param name="softwareRoot">Key standing for HKCU\Software (64-bit view on 64-bit Windows).</param>
        /// <param name="registerWow6432">Also write the CLSID for 32-bit Office. Default: on 64-bit Windows.</param>
        public AddinRegistration(RegistryKey softwareRoot, bool? registerWow6432 = null)
        {
            _softwareRoot = softwareRoot ?? throw new ArgumentNullException(nameof(softwareRoot));
            _wow6432 = registerWow6432 ?? Environment.Is64BitOperatingSystem;
        }

        public static AddinRegistration ForCurrentUser()
        {
            return new AddinRegistration(OpenUserSoftware64());
        }

        /// <summary>HKCU\Software in the 64-bit view, independent of the bitness of this process.</summary>
        public static RegistryKey OpenUserSoftware64()
        {
            using (var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
                return hkcu.CreateSubKey("Software")!;
        }

        private static string ClsidPath { get { return AppIdentity.ClassesSubKey + @"\CLSID\" + AddinIds.ClsidBraced; } }
        private static string ClsidWowPath { get { return AppIdentity.ClassesSubKey + @"\WOW6432Node\CLSID\" + AddinIds.ClsidBraced; } }
        private static string ProgIdPath { get { return AppIdentity.ClassesSubKey + "\\" + AppIdentity.AddinProgId; } }
        private static string OutlookPath { get { return AppIdentity.OutlookAddinsSubKey + "\\" + AppIdentity.AddinProgId; } }

        /// <param name="assemblyPath">Absolute path of Mailgrove.OutlookAddin.dll (becomes the CodeBase).</param>
        /// <param name="writeOutlookKey">false writes only the COM part (CLSID/ProgID), not the Outlook Addins key.</param>
        public void Install(string assemblyPath, bool writeOutlookKey = true)
        {
            if (string.IsNullOrWhiteSpace(assemblyPath) || !Path.IsPathRooted(assemblyPath))
                throw new ArgumentException("Assembly path must be absolute.", nameof(assemblyPath));
            if (!File.Exists(assemblyPath))
                throw new ArgumentException("Assembly not found: " + assemblyPath, nameof(assemblyPath));

            WriteClsid(ClsidPath, assemblyPath, typeof(Connect), AppIdentity.AddinProgId, false);
            if (_wow6432) WriteClsid(ClsidWowPath, assemblyPath, typeof(Connect), AppIdentity.AddinProgId, false);
            using (var prog = _softwareRoot.CreateSubKey(ProgIdPath)!)
            {
                prog.SetValue("", AppIdentity.AddinFriendlyName);
                using (var c = prog.CreateSubKey("CLSID")!) c.SetValue("", AddinIds.ClsidBraced);
            }
            // The ActiveX host of the task pane: Outlook creates it by ProgID (ICTPFactory.CreateCTP).
            WriteClsid(PaneClsidPath, assemblyPath, typeof(Pane.PaneHostControl), AddinIds.PaneProgId, true);
            if (_wow6432) WriteClsid(PaneClsidWowPath, assemblyPath, typeof(Pane.PaneHostControl), AddinIds.PaneProgId, true);
            using (var prog = _softwareRoot.CreateSubKey(PaneProgIdPath)!)
            {
                prog.SetValue("", AppIdentity.AddinFriendlyName + " Suchbereich");
                using (var c = prog.CreateSubKey("CLSID")!) c.SetValue("", AddinIds.PaneClsidBraced);
            }
            if (writeOutlookKey)
            {
                using (var o = _softwareRoot.CreateSubKey(OutlookPath)!)
                {
                    o.SetValue("LoadBehavior", 3, RegistryValueKind.DWord);
                    o.SetValue("FriendlyName", AppIdentity.AddinFriendlyName);
                    o.SetValue("Description", AppIdentity.AddinDescription);
                }
            }
        }

        private static string PaneClsidPath { get { return AppIdentity.ClassesSubKey + @"\CLSID\" + AddinIds.PaneClsidBraced; } }
        private static string PaneClsidWowPath { get { return AppIdentity.ClassesSubKey + @"\WOW6432Node\CLSID\" + AddinIds.PaneClsidBraced; } }
        private static string PaneProgIdPath { get { return AppIdentity.ClassesSubKey + "\\" + AddinIds.PaneProgId; } }

        // What regasm writes for a WinForms control: marks the class as an ActiveX control so that Office accepts it as the content of a task pane.
        private const string ControlCategory = "{40FC6ED4-2438-11CF-A3DB-080036F12502}";
        private const string ProgrammableCategory = "{40FC6ED5-2438-11CF-A3DB-080036F12502}";
        /// <summary>OLEMISC_RECOMPOSEONRESIZE | CANTLINKINSIDE | INSIDEOUT | ACTIVATEWHENVISIBLE | SETCLIENTSITEFIRST = 131473 (as regasm writes it).</summary>
        private const string ControlMiscStatus = "131473";

        private void WriteClsid(string path, string assemblyPath, Type type, string progId, bool isControl)
        {
            using (var clsid = _softwareRoot.CreateSubKey(path)!)
            {
                clsid.SetValue("", AppIdentity.AddinFriendlyName);
                using (var inproc = clsid.CreateSubKey("InprocServer32")!)
                {
                    inproc.SetValue("", "mscoree.dll");
                    inproc.SetValue("ThreadingModel", "Both");
                    inproc.SetValue("Class", type.FullName!);
                    inproc.SetValue("Assembly", type.Assembly.FullName!);
                    inproc.SetValue("RuntimeVersion", RuntimeVersion);
                    inproc.SetValue("CodeBase", new Uri(assemblyPath).AbsoluteUri);
                }
                using (var pid = clsid.CreateSubKey("ProgId")!) pid.SetValue("", progId);
                using (var cat = clsid.CreateSubKey(@"Implemented Categories\" + ManagedCategory)!) { }
                if (isControl)
                {
                    using (var cat = clsid.CreateSubKey(@"Implemented Categories\" + ControlCategory)!) { }
                    using (var cat = clsid.CreateSubKey(@"Implemented Categories\" + ProgrammableCategory)!) { }
                    using (var k = clsid.CreateSubKey("Control")!) { }
                    using (var k = clsid.CreateSubKey("Programmable")!) { }
                    using (var k = clsid.CreateSubKey("Version")!) k.SetValue("", "1.0");
                    using (var k = clsid.CreateSubKey("MiscStatus")!)
                    {
                        k.SetValue("", "0");
                        using (var one = k.CreateSubKey("1")!) one.SetValue("", ControlMiscStatus);
                    }
                }
            }
        }

        /// <summary>Removes exactly the keys Install wrote (never parent keys, never other add-ins). Idempotent.</summary>
        public void Uninstall()
        {
            _softwareRoot.DeleteSubKeyTree(OutlookPath, false);
            _softwareRoot.DeleteSubKeyTree(ProgIdPath, false);
            _softwareRoot.DeleteSubKeyTree(ClsidPath, false);
            _softwareRoot.DeleteSubKeyTree(ClsidWowPath, false);
            _softwareRoot.DeleteSubKeyTree(PaneProgIdPath, false);
            _softwareRoot.DeleteSubKeyTree(PaneClsidPath, false);
            _softwareRoot.DeleteSubKeyTree(PaneClsidWowPath, false);
        }

        public AddinStatus GetStatus()
        {
            var s = new AddinStatus();
            using (var inproc = _softwareRoot.OpenSubKey(ClsidPath + @"\InprocServer32"))
            {
                s.ClsidRegistered = inproc != null;
                var codeBase = inproc?.GetValue("CodeBase") as string;
                if (!string.IsNullOrEmpty(codeBase))
                {
                    try { s.AssemblyPath = new Uri(codeBase).LocalPath; } catch (UriFormatException) { s.AssemblyPath = codeBase; }
                }
            }
            s.ExpectsWow6432 = _wow6432;
            using (var w = _softwareRoot.OpenSubKey(ClsidWowPath + @"\InprocServer32")) s.ClsidWow6432Registered = w != null;
            using (var p = _softwareRoot.OpenSubKey(ProgIdPath + @"\CLSID")) s.ProgIdRegistered = p != null;
            using (var pc = _softwareRoot.OpenSubKey(PaneClsidPath + @"\InprocServer32")) s.PaneRegistered = pc != null;
            using (var o = _softwareRoot.OpenSubKey(OutlookPath))
            {
                s.OutlookKeyPresent = o != null;
                if (o?.GetValue("LoadBehavior") is int lb) s.LoadBehavior = lb;
            }
            return s;
        }
    }
}
