using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using Mailgrove.Links;
using Mailgrove.OutlookAddin.Pane;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    /// <summary>Ribbon button and context menu entries open the pane (with a prefilled search); without a pane the old link to the app is used.</summary>
    public class PaneRoutingTests
    {
        private static (AddinCommands Commands, FakeShell Shell, FakeNotifier Notify, FakePanes Panes) Make(FakePanes? panes = null)
        {
            var shell = new FakeShell(); var notify = new FakeNotifier(); var log = new FakeLog(); panes = panes ?? new FakePanes();
            var p = panes;
            return (new AddinCommands(shell, () => true, notify, log, () => p), shell, notify, panes);
        }

        [Fact]
        public void Search_button_opens_the_pane_with_the_ribbon_text_and_does_not_start_the_app()
        {
            var (commands, shell, notify, panes) = Make();
            commands.Search("Rechnung 2024");
            commands.Search("   ");
            commands.Search(null);
            Assert.Equal(new string?[] { "Rechnung 2024", null, null }, panes.Queries.ToArray());
            Assert.Empty(shell.Opened);
            Assert.Empty(notify.Messages);     // an empty box just opens the pane with the cursor in the search field
        }

        [Fact]
        public void Context_menu_entries_open_the_pane_with_a_prefilled_search_in_the_app_syntax()
        {
            var shell = new FakeShell(); var panes = new FakePanes();
            var commands = new AddinCommands(shell, () => true, new FakeNotifier(), new FakeLog(), () => panes);
            commands.SameSender(new FakeMail { SenderEmailAddress = "anna@example.org" });
            commands.SameSubject(new FakeMail { Subject = "AW: WG: Angebot Dachbau" });
            commands.SameConversation(new FakeMail { ConversationTopic = "RE: Termin \"Gerüst\"" });
            Assert.Equal(new string?[] { "from:\"anna@example.org\"", "subject:\"Angebot Dachbau\"", "subject:\"Termin Gerüst\"" }, panes.Queries.ToArray());
            Assert.Empty(shell.Opened);
        }

        [Fact]
        public void If_the_pane_cannot_be_shown_or_throws_the_app_link_is_used_as_before()
        {
            var (commands, shell, _, panes) = Make(new FakePanes { Result = false });
            commands.Search("Rechnung");
            commands.SameSender(new FakeMail());
            Assert.Equal(new[] { "mailgrove://search?q=Rechnung", "mailgrove://search?from=anna%40example.org" }, shell.Opened.ToArray());

            panes.Result = true; panes.Throw = new InvalidOperationException("com");
            commands.SameSubject(new FakeMail());
            Assert.Equal(3, shell.Opened.Count);
        }

        [Fact]
        public void Without_a_pane_an_empty_search_still_explains_itself()
        {
            var shell = new FakeShell(); var notify = new FakeNotifier();
            var commands = new AddinCommands(shell, () => true, notify, new FakeLog(), () => null);
            commands.Search("");
            Assert.Single(notify.Messages);
            Assert.Empty(shell.Opened);
        }

        [Fact]
        public void Show_in_app_builds_a_link_with_query_and_message_id_or_just_opens_the_window()
        {
            var shell = new FakeShell();
            var commands = new AddinCommands(shell, () => true, new FakeNotifier(), new FakeLog());
            commands.ShowInApp("from:\"Anna\"", "<m@x.example>");
            commands.ShowInApp(null, null);
            Assert.True(SearchLinks.TryParse(shell.Opened[0], out var link));
            Assert.Equal("from:\"Anna\"", link!.Query);
            Assert.Equal("<m@x.example>", link.MessageId);
            Assert.Equal("mailgrove://open", shell.Opened[1]);
        }

        [Fact]
        public void Connect_without_pane_keeps_the_old_behaviour_and_stores_the_factory_without_work()
        {
            var shell = new FakeShell(); var log = new FakeLog();
            var commands = new AddinCommands(shell, () => true, new FakeNotifier(), log);
            var addin = new Connect(commands, ctx => null, log);
            ((ICustomTaskPaneConsumer)addin).CTPFactoryAvailable(new object());
            addin.OnTogglePane(new FakeRibbonControl(), true);
            Assert.Equal(new[] { "mailgrove://open" }, shell.Opened.ToArray());
            Assert.DoesNotContain(log.Entries, e => e.StartsWith("E"));
            Assert.Contains(log.Entries, e => e.Contains("Task pane factory received"));
        }
    }

    public class ForegroundTests
    {
        [Fact]
        public void The_foreground_right_is_granted_before_the_link_is_started_and_a_failure_does_not_block_the_link()
        {
            var order = new List<string>();
            var launcher = new ShellLauncher(() => order.Add("allow"), psi => order.Add("start " + psi.FileName + " shell=" + psi.UseShellExecute));
            launcher.Open("mailgrove://search?q=x");
            Assert.Equal(new[] { "allow", "start mailgrove://search?q=x shell=True" }, order.ToArray());

            var failing = new List<string>();
            new ShellLauncher(() => throw new InvalidOperationException("user32"), psi => failing.Add(psi.FileName)).Open("mailgrove://open");
            Assert.Equal(new[] { "mailgrove://open" }, failing.ToArray());
        }

        [Fact]
        public void The_real_call_to_allow_set_foreground_window_does_not_throw()
        {
            ForegroundRights.AllowAnyProcess();
        }
    }

    [Collection(ProcessWideCollection.Name), RestoresLanguage]
    public class AutomationTests
    {
        [Fact]
        public void Everything_but_version_is_off_without_the_flag_file_and_errors_are_text_not_exceptions()
        {
            var log = new FakeLog();
            var off = new AddinAutomation(() => null, () => false, log);
            Assert.Equal("disabled", off.OpenPane("x"));
            Assert.Equal("disabled", off.PaneStatus());
            Assert.Equal("disabled", off.OpenHit(0));
            Assert.Equal("disabled", off.HitSubject(0));
            Assert.Contains("Mailgrove.OutlookAddin", off.Version());

            var on = new AddinAutomation(() => null, () => true, log);
            Assert.StartsWith("error:", on.OpenPane("x"));
            Assert.StartsWith("error:", on.PaneStatus());
        }

        [Fact]
        public void The_flag_file_lives_in_the_local_data_folder()
        {
            Assert.EndsWith(@"Mailgrove\addin-testhook.enabled", AddinAutomation.FlagFilePath);
        }

        [Fact]
        public void On_connection_offers_the_hook_object_through_com_addin_object_and_survives_hosts_without_it()
        {
            var before = AddinAutomation.Gate;
            try
            {
                Array custom = new object[0];

                AddinAutomation.Gate = () => false;               // no flag file: no hook object at all
                var off = new FakeComAddIn();
                var plain = new Connect();
                ((IDTExtensibility2)plain).OnConnection(new object(), ext_ConnectMode.ext_cm_Startup, off, ref custom);
                Assert.Null(off.Object);
                ((IDTExtensibility2)plain).OnDisconnection(ext_DisconnectMode.ext_dm_HostShutdown, ref custom);

                AddinAutomation.Gate = () => true;
                var inst = new FakeComAddIn();
                var addin = new Connect();
                ((IDTExtensibility2)addin).OnConnection(new object(), ext_ConnectMode.ext_cm_Startup, inst, ref custom);
                Assert.IsType<AddinAutomation>(inst.Object);
                ((IDTExtensibility2)addin).OnConnection(new object(), ext_ConnectMode.ext_cm_Startup, new object(), ref custom);   // no Object property: no exception
                ((IDTExtensibility2)addin).OnDisconnection(ext_DisconnectMode.ext_dm_HostShutdown, ref custom);
            }
            finally { AddinAutomation.Gate = before; }
        }

        [Fact]
        public void Hook_calls_are_moved_onto_the_ui_thread_that_owns_the_windows()
        {
            var seen = new List<string>();
            var log = new FakeLog();
            var worker = new AddinAutomation(() => null, () => true, log, work => { seen.Add("on-ui"); return work(); });
            worker.OpenPane("x");
            worker.PaneStatus();
            Assert.Equal(new[] { "on-ui", "on-ui" }, seen.ToArray());
        }
    }

    public class FakeComAddIn { public object? Object { get; set; } }

    public class PaneRegistrationTests
    {
        private static readonly string Dll = typeof(Connect).Assembly.Location;

        [Fact]
        public void Install_registers_the_activex_host_like_regasm_does_for_a_control_and_uninstall_removes_it()
        {
            using (var t = new TestRegistryRoot())
            {
                var reg = new AddinRegistration(t.Root);
                reg.Install(Dll, writeOutlookKey: false);

                using (var inproc = t.Root.OpenSubKey(@"Classes\CLSID\" + AddinIds.PaneClsidBraced + @"\InprocServer32")!)
                {
                    Assert.Equal("mscoree.dll", inproc.GetValue(""));
                    Assert.Equal(typeof(PaneHostControl).FullName, inproc.GetValue("Class"));
                    Assert.Equal(new Uri(Dll).AbsoluteUri, inproc.GetValue("CodeBase"));
                }
                var clsid = @"Classes\CLSID\" + AddinIds.PaneClsidBraced;
                using (var pid = t.Root.OpenSubKey(clsid + @"\ProgId")!) Assert.Equal(AddinIds.PaneProgId, pid.GetValue(""));
                using (var k = t.Root.OpenSubKey(clsid + @"\Control")) Assert.NotNull(k);
                using (var k = t.Root.OpenSubKey(clsid + @"\Programmable")) Assert.NotNull(k);
                using (var k = t.Root.OpenSubKey(clsid + @"\MiscStatus\1")!) Assert.Equal("131473", k.GetValue(""));
                using (var k = t.Root.OpenSubKey(clsid + @"\Implemented Categories\{40FC6ED4-2438-11CF-A3DB-080036F12502}")) Assert.NotNull(k);
                using (var p = t.Root.OpenSubKey(@"Classes\" + AddinIds.PaneProgId + @"\CLSID")!) Assert.Equal(AddinIds.PaneClsidBraced, p.GetValue(""));
                if (Environment.Is64BitOperatingSystem)
                    using (var w = t.Root.OpenSubKey(@"Classes\WOW6432Node\CLSID\" + AddinIds.PaneClsidBraced + @"\Control")) Assert.NotNull(w);

                var status = reg.GetStatus();
                Assert.True(status.PaneRegistered);

                reg.Uninstall();
                Assert.Null(t.Root.OpenSubKey(clsid));
                Assert.Null(t.Root.OpenSubKey(@"Classes\" + AddinIds.PaneProgId));
                Assert.Null(t.Root.OpenSubKey(@"Classes\WOW6432Node\CLSID\" + AddinIds.PaneClsidBraced));
                Assert.False(reg.GetStatus().AnythingPresent);
            }
        }

        [Fact]
        public void An_installation_from_before_the_pane_is_reported_as_incomplete()
        {
            using (var t = new TestRegistryRoot())
            {
                var reg = new AddinRegistration(t.Root);
                reg.Install(Dll);
                Assert.True(reg.GetStatus().IsComplete);
                t.Root.DeleteSubKeyTree(@"Classes\CLSID\" + AddinIds.PaneClsidBraced);
                var s = reg.GetStatus();
                Assert.False(s.PaneRegistered);
                Assert.False(s.IsComplete);
                Assert.True(s.AnythingPresent);
            }
        }
    }
}
