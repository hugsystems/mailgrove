using System;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using Mailgrove.Links;
using Mailgrove.OutlookAddin;
using Mailgrove.OutlookAddin.Register;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    public class AddinRegistrationTests
    {
        private static readonly string Dll = typeof(Connect).Assembly.Location;

        [Fact]
        public void Install_writes_clsid_progid_and_outlook_keys()
        {
            using (var t = new TestRegistryRoot())
            {
                var reg = new AddinRegistration(t.Root);
                reg.Install(Dll);

                using (var inproc = t.Root.OpenSubKey(@"Classes\CLSID\" + AddinIds.ClsidBraced + @"\InprocServer32")!)
                {
                    Assert.Equal("mscoree.dll", inproc.GetValue(""));
                    Assert.Equal(typeof(Connect).FullName, inproc.GetValue("Class"));
                    Assert.Equal(typeof(Connect).Assembly.FullName, inproc.GetValue("Assembly"));
                    Assert.Equal("v4.0.30319", inproc.GetValue("RuntimeVersion"));
                    Assert.Equal(new Uri(Dll).AbsoluteUri, inproc.GetValue("CodeBase"));
                    Assert.Equal("Both", inproc.GetValue("ThreadingModel"));
                }
                if (Environment.Is64BitOperatingSystem)
                    using (var wow = t.Root.OpenSubKey(@"Classes\WOW6432Node\CLSID\" + AddinIds.ClsidBraced + @"\InprocServer32")!)
                    {
                        Assert.Equal("mscoree.dll", wow.GetValue(""));
                        Assert.Equal(new Uri(Dll).AbsoluteUri, wow.GetValue("CodeBase"));
                    }
                using (var pid = t.Root.OpenSubKey(@"Classes\CLSID\" + AddinIds.ClsidBraced + @"\ProgId")!)
                    Assert.Equal(AppIdentity.AddinProgId, pid.GetValue(""));
                using (var p = t.Root.OpenSubKey(@"Classes\" + AppIdentity.AddinProgId + @"\CLSID")!)
                    Assert.Equal(AddinIds.ClsidBraced, p.GetValue(""));
                using (var o = t.Root.OpenSubKey(@"Microsoft\Office\Outlook\Addins\" + AppIdentity.AddinProgId)!)
                {
                    Assert.Equal(3, o.GetValue("LoadBehavior"));
                    Assert.Equal(RegistryValueKind.DWord, o.GetValueKind("LoadBehavior"));
                    Assert.Equal(AppIdentity.AddinFriendlyName, o.GetValue("FriendlyName"));
                    Assert.Equal(AppIdentity.AddinDescription, o.GetValue("Description"));
                }
            }
        }

        [Fact]
        public void Install_without_wow6432_writes_only_native_clsid()
        {
            using (var t = new TestRegistryRoot())
            {
                var reg = new AddinRegistration(t.Root, registerWow6432: false);
                reg.Install(Dll, writeOutlookKey: false);
                Assert.Null(t.Root.OpenSubKey(@"Classes\WOW6432Node"));
                Assert.True(reg.GetStatus().ClsidRegistered);
            }
        }

        [Fact]
        public void Install_without_outlook_key_skips_office_branch()
        {
            using (var t = new TestRegistryRoot())
            {
                var reg = new AddinRegistration(t.Root);
                reg.Install(Dll, writeOutlookKey: false);
                Assert.Null(t.Root.OpenSubKey(@"Microsoft"));
                var s = reg.GetStatus();
                Assert.True(s.ClsidRegistered); Assert.True(s.ProgIdRegistered); Assert.False(s.OutlookKeyPresent);
            }
        }

        [Fact]
        public void Status_reflects_install_and_uninstall()
        {
            using (var t = new TestRegistryRoot())
            {
                var reg = new AddinRegistration(t.Root);
                Assert.False(reg.GetStatus().AnythingPresent);
                reg.Install(Dll);
                var s = reg.GetStatus();
                Assert.True(s.IsComplete);
                Assert.Equal(3, s.LoadBehavior);
                Assert.Equal(Dll, s.AssemblyPath);
                reg.Uninstall();
                Assert.False(reg.GetStatus().AnythingPresent);
            }
        }

        [Fact]
        public void Uninstall_removes_all_and_is_idempotent_but_keeps_foreign_addins()
        {
            using (var t = new TestRegistryRoot())
            {
                using (var other = t.Root.CreateSubKey(@"Microsoft\Office\Outlook\Addins\Other.Addin")!) other.SetValue("LoadBehavior", 3);
                var reg = new AddinRegistration(t.Root);
                reg.Install(Dll);
                reg.Uninstall();
                reg.Uninstall();
                Assert.Null(t.Root.OpenSubKey(@"Classes\CLSID\" + AddinIds.ClsidBraced));
                Assert.Null(t.Root.OpenSubKey(@"Classes\WOW6432Node\CLSID\" + AddinIds.ClsidBraced));
                Assert.Null(t.Root.OpenSubKey(@"Classes\" + AppIdentity.AddinProgId));
                Assert.Null(t.Root.OpenSubKey(@"Microsoft\Office\Outlook\Addins\" + AppIdentity.AddinProgId));
                Assert.NotNull(t.Root.OpenSubKey(@"Microsoft\Office\Outlook\Addins\Other.Addin"));
            }
        }

        [Theory]
        [InlineData("")]
        [InlineData("relative.dll")]
        [InlineData(@"C:\does\not\exist\x.dll")]
        public void Install_rejects_bad_paths(string path)
        {
            using (var t = new TestRegistryRoot())
            {
                Assert.Throws<ArgumentException>(() => new AddinRegistration(t.Root).Install(path));
                Assert.False(new AddinRegistration(t.Root).GetStatus().AnythingPresent);
            }
        }

        [Fact]
        public void Class_attributes_match_registration_constants()
        {
            var t = typeof(Connect);
            Assert.Equal(AddinIds.Clsid, ((System.Runtime.InteropServices.GuidAttribute)t.GetCustomAttributes(typeof(System.Runtime.InteropServices.GuidAttribute), false).Single()).Value);
            Assert.Equal(AppIdentity.AddinProgId, ((System.Runtime.InteropServices.ProgIdAttribute)t.GetCustomAttributes(typeof(System.Runtime.InteropServices.ProgIdAttribute), false).Single()).Value);
            Assert.NotNull(t.GetConstructor(Type.EmptyTypes));
            Assert.True(t.IsPublic);
        }
    }

    public class RegisterCliTests
    {
        private static readonly string Dll = typeof(Connect).Assembly.Location;

        private static (int code, string output) Run(params string[] args)
        {
            var sw = new StringWriter();
            var code = RegisterCli.Run(args, sw);
            return (code, sw.ToString());
        }

        [Fact]
        public void Install_status_uninstall_roundtrip_in_test_root()
        {
            using (var t = new TestRegistryRoot())
            {
                var (c1, o1) = Run("status", "--registry-root", t.Path);
                Assert.Equal(0, c1); Assert.Contains("not registered", o1);

                var (c2, o2) = Run("install", "--dll", Dll, "--registry-root", t.Path, "--app", @"C:\App\Mailgrove.App.exe");
                Assert.Equal(0, c2); Assert.Contains("registered", o2);
                Assert.True(new AddinRegistration(t.Root).GetStatus().IsComplete);
                Assert.True(new ProtocolRegistration(t.Root).GetStatus().IsRegistered);

                var (c3, o3) = Run("status", "--registry-root", t.Path);
                Assert.Equal(0, c3); Assert.Contains("Outlook entry: yes", o3); Assert.Contains("Protocol", o3);

                var (c4, _) = Run("uninstall", "--registry-root", t.Path, "--with-protocol");
                Assert.Equal(0, c4);
                Assert.False(new AddinRegistration(t.Root).GetStatus().AnythingPresent);
                Assert.False(new ProtocolRegistration(t.Root).GetStatus().IsRegistered);
            }
        }

        [Fact]
        public void Install_removes_the_registrations_of_the_old_product_name()
        {
            using (var t = new TestRegistryRoot())
            {
                // as the Mailtresor version left them (preview folder): protocol, add-in (both CLSID branches, ProgID, Outlook key), autostart
                const string oldApp = @"C:\Users\x\AppData\Local\MailtresorPreview\app\Mailtresor.App.exe";
                const string oldDll = @"C:\Users\x\AppData\Local\MailtresorPreview\app\outlook-addin\Mailtresor.OutlookAddin.dll";
                using (var k = t.Root.CreateSubKey(@"Classes\mailtresor")!) { k.SetValue("URL Protocol", ""); using (var c = k.CreateSubKey(@"shell\open\command")!) c.SetValue("", "\"" + oldApp + "\" \"%1\""); }
                foreach (var branch in new[] { @"Classes\CLSID\", @"Classes\WOW6432Node\CLSID\" })
                    using (var c = t.Root.CreateSubKey(branch + LegacyIdentity.AddinClsidBraced + @"\InprocServer32")!) c.SetValue("CodeBase", new Uri(oldDll).AbsoluteUri);
                using (var p = t.Root.CreateSubKey(@"Classes\Mailtresor.OutlookAddin\CLSID")!) p.SetValue("", LegacyIdentity.AddinClsidBraced);
                using (var o = t.Root.CreateSubKey(@"Microsoft\Office\Outlook\Addins\Mailtresor.OutlookAddin")!) o.SetValue("LoadBehavior", 3);

                var (c1, o1) = Run("status", "--registry-root", t.Path);
                Assert.Equal(0, c1); Assert.Contains("Old Mailtresor registration: present", o1);

                var (c2, o2) = Run("install", "--dll", Dll, "--registry-root", t.Path, "--app", @"C:\App\Mailgrove.App.exe");
                Assert.Equal(0, c2);
                Assert.Contains("Old Mailtresor registration removed: Outlook add-in Mailtresor.OutlookAddin", o2);
                Assert.Contains("Old Mailtresor registration removed: Protocol mailtresor://", o2);

                Assert.True(new AddinRegistration(t.Root).GetStatus().IsComplete);                 // the new add-in (new CLSID, ProgID Mailgrove.OutlookAddin)
                Assert.Equal(@"C:\App\Mailgrove.App.exe", new ProtocolRegistration(t.Root).GetStatus().ExecutablePath);
                Assert.False(new LegacyRegistrationCleanup(t.Root).AnythingPresent());
                Assert.Null(t.Root.OpenSubKey(@"Classes\CLSID\" + LegacyIdentity.AddinClsidBraced));
                Assert.Null(t.Root.OpenSubKey(@"Microsoft\Office\Outlook\Addins\Mailtresor.OutlookAddin"));
                Assert.NotNull(t.Root.OpenSubKey(@"Microsoft\Office\Outlook\Addins\Mailgrove.OutlookAddin"));
                Assert.NotEqual(LegacyIdentity.AddinClsid, AddinIds.Clsid);
            }
        }

        [Fact]
        public void Install_leaves_a_foreign_registration_under_the_old_names_alone()
        {
            using (var t = new TestRegistryRoot())
            {
                using (var c = t.Root.CreateSubKey(@"Classes\CLSID\" + LegacyIdentity.AddinClsidBraced + @"\InprocServer32")!) c.SetValue("CodeBase", "file:///C:/Other/Foreign.dll");

                var (code, output) = Run("install", "--dll", Dll, "--registry-root", t.Path);

                Assert.Equal(0, code);
                Assert.DoesNotContain("Alte Mailtresor-Registrierung entfernt", output);
                Assert.NotNull(t.Root.OpenSubKey(@"Classes\CLSID\" + LegacyIdentity.AddinClsidBraced));
            }
        }

        [Fact]
        public void Usage_errors_return_exit_code_2()
        {
            Assert.Equal(2, Run().code);
            Assert.Equal(2, Run("nonsense").code);
            Assert.Equal(2, Run("install", "--unknown").code);
        }

        [Fact]
        public void Install_with_missing_dll_returns_error_and_writes_nothing()
        {
            using (var t = new TestRegistryRoot())
            {
                var (code, output) = Run("install", "--dll", @"C:\nicht\da.dll", "--registry-root", t.Path);
                Assert.Equal(1, code);
                Assert.Contains("Error", output);
                Assert.False(new AddinRegistration(t.Root).GetStatus().AnythingPresent);
            }
        }

        [Fact]
        public void Registry_root_must_be_below_hkcu_software_test_prefix()
        {
            Assert.Equal(2, Run("status", "--registry-root", @"Software\Classes").code);
        }
    }

    public class FileLogTests
    {
        [Fact]
        public void Writes_lines_and_rotates_when_too_large()
        {
            var dir = Path.Combine(Path.GetTempPath(), "mt-log-" + Guid.NewGuid().ToString("N"));
            try
            {
                var path = Path.Combine(dir, "sub", "a.log");
                var log = new FileLog(path, maxBytes: 300);
                log.Info("hello");
                log.Error("fail", new InvalidOperationException("x"));
                Assert.Contains("hello", File.ReadAllText(path));
                Assert.Contains("InvalidOperationException", File.ReadAllText(path));
                for (var i = 0; i < 20; i++) log.Warn(new string('x', 50));
                Assert.True(File.Exists(path + ".1"));
                Assert.True(new FileInfo(path).Length < 1000);
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        }

        [Fact]
        public void Never_throws_for_unwritable_path()
        {
            // A path that can never be written: a folder below an existing file. Never a drive letter: on a real PC "Z:" may be a mapped
            // network share, and the test would create folders there.
            var file = Path.GetTempFileName();
            try
            {
                var log = new FileLog(Path.Combine(file, "sub", "x.log"));
                log.Info("x"); log.Warn("x"); log.Error("x", null);
            }
            finally { File.Delete(file); }
        }
    }
}
