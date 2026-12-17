using System;
using Microsoft.Win32;
using Mailgrove.Links;
using Xunit;

namespace Mailgrove.Links.Tests
{
    /// <summary>Clean-up of the registrations of the old product name Mailtresor. Only test roots (HKCU\Software\MailgroveTest_*), never the real registry.</summary>
    public class LegacyRegistrationCleanupTests
    {
        private const string OldApp = @"C:\Users\x\AppData\Local\MailtresorPreview\app\Mailtresor.App.exe";
        private const string OldDll = @"C:\Users\x\AppData\Local\MailtresorPreview\app\outlook-addin\Mailtresor.OutlookAddin.dll";
        private const string NewApp = @"C:\Program Files\Mailgrove\Mailgrove.App.exe";

        private static void WriteOldProtocol(RegistryKey root, string exe)
        {
            using (var k = root.CreateSubKey(@"Classes\mailtresor")!)
            {
                k.SetValue("", "URL:Mailtresor"); k.SetValue("URL Protocol", "");
                using (var c = k.CreateSubKey(@"shell\open\command")!) c.SetValue("", "\"" + exe + "\" \"%1\"");
            }
        }

        private static void WriteOldAddin(RegistryKey root, string dll, bool wow = true)
        {
            foreach (var path in wow ? new[] { @"Classes\CLSID\", @"Classes\WOW6432Node\CLSID\" } : new[] { @"Classes\CLSID\" })
                using (var c = root.CreateSubKey(path + LegacyIdentity.AddinClsidBraced)!)
                {
                    c.SetValue("", "Mailtresor");
                    using (var i = c.CreateSubKey("InprocServer32")!) { i.SetValue("", "mscoree.dll"); i.SetValue("CodeBase", new Uri(dll).AbsoluteUri); }
                    using (var p = c.CreateSubKey("ProgId")!) p.SetValue("", LegacyIdentity.AddinProgId);
                }
            using (var p = root.CreateSubKey(@"Classes\Mailtresor.OutlookAddin")!) { using (var c = p.CreateSubKey("CLSID")!) c.SetValue("", LegacyIdentity.AddinClsidBraced); }
            using (var o = root.CreateSubKey(@"Microsoft\Office\Outlook\Addins\Mailtresor.OutlookAddin")!) o.SetValue("LoadBehavior", 3, RegistryValueKind.DWord);
        }

        private static void WriteRun(RegistryKey root, string name, string command)
        {
            using (var run = root.CreateSubKey(AppIdentity.AutostartSubKey)!) run.SetValue(name, command);
        }

        [Fact]
        public void New_identity_differs_from_the_old_one()
        {
            Assert.Equal("Mailgrove", AppIdentity.ProductName);
            Assert.Equal("Mailgrove", AppIdentity.DataFolderName);
            Assert.Equal("mailgrove", AppIdentity.ProtocolScheme);
            Assert.Equal("Mailgrove.OutlookAddin", AppIdentity.AddinProgId);
            Assert.Equal("Mailgrove.App", AppIdentity.AppUserModelId);
            Assert.Equal("mailgrove-main", AppIdentity.InstanceKeyMain);
            Assert.NotEqual(LegacyIdentity.ProtocolScheme, AppIdentity.ProtocolScheme);
            Assert.NotEqual(LegacyIdentity.AddinProgId, AppIdentity.AddinProgId);
            Assert.NotEqual(LegacyIdentity.AutostartValueName, AppIdentity.AutostartValueName);
        }

        [Theory]
        [InlineData(@"""C:\a b\Mailtresor.App.exe"" ""%1""", true)]
        [InlineData(@"C:\Program Files\Mailtresor\Mailtresor.Agent.exe run --scheduled", true)]
        [InlineData(@"C:\x\mailtresor.app.EXE", true)]
        [InlineData(@"C:\x\Mailtresor.OutlookAddin.dll", true)]
        [InlineData(@"""C:\x\Mailgrove.App.exe"" ""%1""", false)]
        [InlineData(@"""C:\Mailtresor\notepad.exe""", false)]
        [InlineData(@"""C:\x\Mailtresor.App.exe.bak""", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsLegacyBinary_looks_at_the_file_name_only(string? command, bool expected)
        {
            Assert.Equal(expected, LegacyIdentity.IsLegacyBinary(command));
        }

        [Fact]
        public void RemoveAll_removes_protocol_addin_and_autostart_of_mailtresor()
        {
            using (var t = new TestRegistryRoot())
            {
                WriteOldProtocol(t.Root, OldApp);
                WriteOldAddin(t.Root, OldDll);
                WriteRun(t.Root, "Mailtresor", "\"" + OldApp + "\" --tray");
                var cleanup = new LegacyRegistrationCleanup(t.Root);
                Assert.True(cleanup.AnythingPresent());

                var removed = cleanup.RemoveAll();

                Assert.Equal(3, removed.Count);
                Assert.Null(t.Root.OpenSubKey(@"Classes\mailtresor"));
                Assert.Null(t.Root.OpenSubKey(@"Classes\CLSID\" + LegacyIdentity.AddinClsidBraced));
                Assert.Null(t.Root.OpenSubKey(@"Classes\WOW6432Node\CLSID\" + LegacyIdentity.AddinClsidBraced));
                Assert.Null(t.Root.OpenSubKey(@"Classes\Mailtresor.OutlookAddin"));
                Assert.Null(t.Root.OpenSubKey(@"Microsoft\Office\Outlook\Addins\Mailtresor.OutlookAddin"));
                using (var run = t.Root.OpenSubKey(AppIdentity.AutostartSubKey)!) Assert.Null(run.GetValue("Mailtresor"));
                Assert.False(cleanup.AnythingPresent());
                Assert.Empty(cleanup.RemoveAll());   // idempotent
            }
        }

        [Fact]
        public void RemoveAll_leaves_registrations_alone_that_do_not_point_to_mailtresor()
        {
            using (var t = new TestRegistryRoot())
            {
                WriteOldProtocol(t.Root, @"C:\Other\viewer.exe");
                WriteOldAddin(t.Root, @"C:\Other\SomeAddin.dll");
                WriteRun(t.Root, "Mailtresor", @"""C:\Other\viewer.exe"" --tray");

                Assert.Empty(new LegacyRegistrationCleanup(t.Root).RemoveAll());

                Assert.NotNull(t.Root.OpenSubKey(@"Classes\mailtresor"));
                Assert.NotNull(t.Root.OpenSubKey(@"Classes\CLSID\" + LegacyIdentity.AddinClsidBraced));
                Assert.NotNull(t.Root.OpenSubKey(@"Classes\Mailtresor.OutlookAddin"));
                Assert.NotNull(t.Root.OpenSubKey(@"Microsoft\Office\Outlook\Addins\Mailtresor.OutlookAddin"));
                using (var run = t.Root.OpenSubKey(AppIdentity.AutostartSubKey)!) Assert.NotNull(run.GetValue("Mailtresor"));
            }
        }

        [Fact]
        public void RemoveAll_never_touches_the_new_registrations()
        {
            using (var t = new TestRegistryRoot())
            {
                new ProtocolRegistration(t.Root).Register(NewApp);
                new AutostartRegistration(t.Root).Enable(NewApp);
                WriteOldProtocol(t.Root, OldApp);

                var removed = new LegacyRegistrationCleanup(t.Root).RemoveAll();

                Assert.Single(removed);
                Assert.True(new ProtocolRegistration(t.Root).GetStatus().IsRegistered);
                Assert.Equal(NewApp, new ProtocolRegistration(t.Root).GetStatus().ExecutablePath);
                Assert.True(new AutostartRegistration(t.Root).IsEnabledFor(NewApp));
            }
        }

        [Fact]
        public void Orphaned_addin_keys_without_clsid_are_removed_and_unrelated_siblings_stay()
        {
            using (var t = new TestRegistryRoot())
            {
                WriteOldAddin(t.Root, OldDll, wow: false);
                t.Root.DeleteSubKeyTree(@"Classes\CLSID\" + LegacyIdentity.AddinClsidBraced);
                using (var other = t.Root.CreateSubKey(@"Microsoft\Office\Outlook\Addins\Some.Other.Addin")!) other.SetValue("LoadBehavior", 3);

                Assert.Single(new LegacyRegistrationCleanup(t.Root).RemoveAll());

                Assert.Null(t.Root.OpenSubKey(@"Classes\Mailtresor.OutlookAddin"));
                Assert.Null(t.Root.OpenSubKey(@"Microsoft\Office\Outlook\Addins\Mailtresor.OutlookAddin"));
                Assert.NotNull(t.Root.OpenSubKey(@"Microsoft\Office\Outlook\Addins\Some.Other.Addin"));
            }
        }

        [Fact]
        public void HasLegacyAutostart_tells_whether_the_run_value_was_a_mailtresor_one()
        {
            using (var t = new TestRegistryRoot())
            {
                var cleanup = new LegacyRegistrationCleanup(t.Root);
                Assert.False(cleanup.HasLegacyAutostart());
                WriteRun(t.Root, "Mailtresor", "\"" + OldApp + "\" --tray");
                Assert.True(cleanup.HasLegacyAutostart());
            }
        }
    }
}
