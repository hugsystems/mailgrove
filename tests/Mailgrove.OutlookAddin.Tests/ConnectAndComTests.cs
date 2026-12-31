using System;
using System.Collections.Generic;
using Mailgrove.OutlookAddin;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    [Collection(ProcessWideCollection.Name), RestoresLanguage]
    public class ConnectTests
    {
        private static (Connect addin, FakeShell shell, FakeNotifier notify, FakeLog log, FakeMail mail) Make()
        {
            var shell = new FakeShell(); var notify = new FakeNotifier(); var log = new FakeLog(); var mail = new FakeMail();
            var commands = new AddinCommands(shell, () => true, notify, log);
            return (new Connect(commands, ctx => ctx == null ? null : mail, log), shell, notify, log, mail);
        }

        [Fact]
        public void OnConnection_does_no_work_and_does_not_throw_for_any_arguments()
        {
            var (addin, shell, notify, log, _) = Make();
            Array custom = new object[0];
            ((IDTExtensibility2)addin).OnConnection(new object(), ext_ConnectMode.ext_cm_AfterStartup, new object(), ref custom);
            ((IDTExtensibility2)addin).OnConnection(null!, ext_ConnectMode.ext_cm_Startup, null!, ref custom);
            ((IDTExtensibility2)addin).OnStartupComplete(ref custom);
            ((IDTExtensibility2)addin).OnAddInsUpdate(ref custom);
            ((IDTExtensibility2)addin).OnBeginShutdown(ref custom);
            ((IDTExtensibility2)addin).OnDisconnection(ext_DisconnectMode.ext_dm_HostShutdown, ref custom);
            Assert.Empty(shell.Opened);
            Assert.Empty(notify.Messages);
        }

        [Fact]
        public void Toggle_button_shows_and_hides_the_pane_by_the_state_the_button_reports()
        {
            var shell = new FakeShell(); var log = new FakeLog(); var panes = new FakePanes();
            var addin = new Connect(new AddinCommands(shell, () => true, new FakeNotifier(), log, () => panes), ctx => null, log);
            addin.OnTogglePane(new FakeRibbonControl(), true);
            Assert.Equal(new string?[] { null }, panes.Queries.ToArray());
            Assert.True(panes.Visible);
            addin.OnTogglePane(new FakeRibbonControl(), false);
            Assert.Equal(1, panes.Hidden);
            Assert.False(panes.Visible);
            addin.OnTogglePane(new FakeRibbonControl(), false);   // stale button: hiding what is hidden is harmless
            Assert.Empty(shell.Opened);
            Assert.False(addin.GetPanePressed(new FakeRibbonControl()));   // nothing built yet: no pane service is created just to draw the button
        }

        [Fact]
        public void Toggle_button_opens_the_app_when_there_is_no_pane_or_it_cannot_be_shown()
        {
            var shell = new FakeShell(); var log = new FakeLog();
            var none = new Connect(new AddinCommands(shell, () => true, new FakeNotifier(), log), ctx => null, log);
            none.OnTogglePane(new FakeRibbonControl(), true);
            var failing = new Connect(new AddinCommands(shell, () => true, new FakeNotifier(), log, () => new FakePanes { Result = false }), ctx => null, log);
            failing.OnTogglePane(new FakeRibbonControl(), true);
            Assert.Equal(new[] { "mailgrove://open", "mailgrove://open" }, shell.Opened);
        }

        [Fact]
        public void Open_button_opens_archive()
        {
            var (addin, shell, _, _, _) = Make();
            addin.OnOpenArchiveClick(new FakeRibbonControl());
            Assert.Equal(new[] { "mailgrove://open" }, shell.Opened);
        }

        [Fact]
        public void Context_menu_entries_use_the_mail_from_the_control_context()
        {
            var (addin, shell, _, _, _) = Make();
            var ctl = new FakeRibbonControl { Context = new object() };
            addin.OnSameSenderClick(ctl);
            addin.OnSameSubjectClick(ctl);
            addin.OnConversationClick(ctl);
            Assert.Equal(new[]
            {
                "mailgrove://search?from=anna%40example.org",
                "mailgrove://search?subject=Hallo",
                "mailgrove://search?subject=Hallo",
            }, shell.Opened);
        }

        [Fact]
        public void Callbacks_never_throw_even_with_null_arguments_or_failing_mail_lookup()
        {
            var shell = new FakeShell(); var log = new FakeLog();
            var commands = new AddinCommands(shell, () => true, new FakeNotifier(), log);
            var addin = new Connect(commands, ctx => throw new InvalidOperationException("com"), log);
            addin.OnSameSenderClick(null!);
            addin.OnSameSubjectClick(new FakeRibbonControl());
            addin.OnConversationClick(new FakeRibbonControl { Context = new object() });
            addin.OnTogglePane(null!, false);
            addin.OnRibbonLoad(null!);
            Assert.Null(addin.OnLoadImage("gibt-es-nicht"));
            Assert.False(addin.GetPanePressed(null!));
            Assert.Empty(shell.Opened);
            Assert.NotEmpty(log.Entries);
        }
    }

    /// <summary>Plain managed fakes shaped like the Outlook object model; dynamic binds to them exactly as to COM objects.</summary>
    public class ComMailItemDataTests
    {
        public class FakePropertyAccessor
        {
            public Dictionary<string, string> Values { get; } = new Dictionary<string, string>();
            public object GetProperty(string schema) { if (Values.TryGetValue(schema, out var v)) return v; throw new System.Runtime.InteropServices.COMException("nf"); }
        }
        public class FakeExchangeUser { public string PrimarySmtpAddress { get; set; } = "anna@firma.example"; }
        public class FakeAddressEntry
        {
            public FakeExchangeUser? User { get; set; }
            public FakePropertyAccessor PropertyAccessor { get; } = new FakePropertyAccessor();
            public FakeExchangeUser? GetExchangeUser() { return User; }
            public FakeExchangeUser? GetExchangeDistributionList() { return null; }
        }
        public class FakeMailItem
        {
            public int Class { get; set; } = 43;
            public string Subject { get; set; } = "AW: Test";
            public string ConversationTopic { get; set; } = "Test";
            public string SenderEmailType { get; set; } = "EX";
            public string SenderEmailAddress { get; set; } = "/O=X/CN=A";
            public string SenderName { get; set; } = "Anna";
            public FakeAddressEntry Sender { get; set; } = new FakeAddressEntry();
            public FakePropertyAccessor PropertyAccessor { get; } = new FakePropertyAccessor();
        }
        public class FakeSelection
        {
            private readonly List<object> _items;
            public FakeSelection(params object[] items) { _items = new List<object>(items); }
            public int Count { get { return _items.Count; } }
            public object Item(int i) { return _items[i - 1]; }
        }
        public class FakeInspector { public object? CurrentItem { get; set; } }
        public class FakeExplorer { public object? Selection { get; set; } }

        [Fact]
        public void Reads_mail_from_selection_including_exchange_address()
        {
            var item = new FakeMailItem { Sender = { User = new FakeExchangeUser() } };
            using (var d = ComMailItemData.FromContext(new FakeSelection(item, new FakeMailItem()))!)
            {
                Assert.Equal("AW: Test", d.Subject);
                Assert.Equal("Test", d.ConversationTopic);
                Assert.Equal("EX", d.SenderEmailType);
                Assert.Equal("anna@firma.example", d.GetExchangePrimarySmtp());
                Assert.Equal("anna@firma.example", SenderResolver.Resolve(d));
            }
        }

        [Fact]
        public void Reads_mail_from_inspector_and_explorer_contexts()
        {
            var item = new FakeMailItem();
            Assert.Equal("AW: Test", ComMailItemData.FromContext(new FakeInspector { CurrentItem = item })!.Subject);
            Assert.Equal("AW: Test", ComMailItemData.FromContext(new FakeExplorer { Selection = new FakeSelection(item) })!.Subject);
        }

        [Fact]
        public void Returns_null_for_empty_selection_null_and_unknown_context()
        {
            Assert.Null(ComMailItemData.FromContext(null));
            Assert.Null(ComMailItemData.FromContext(new FakeSelection()));
            Assert.Null(ComMailItemData.FromContext(new object()));
        }

        [Fact]
        public void Property_accessor_smtp_is_used_when_exchange_user_is_missing()
        {
            var item = new FakeMailItem();
            item.PropertyAccessor.Values["http://schemas.microsoft.com/mapi/proptag/0x5D01001F"] = "x@firma.example";
            using (var d = ComMailItemData.FromContext(new FakeSelection(item))!)
            {
                Assert.Null(d.GetExchangePrimarySmtp());
                Assert.Equal("x@firma.example", d.GetPropertyAccessorSmtp());
            }
        }

        [Fact]
        public void Missing_members_yield_null_instead_of_exceptions()
        {
            using (var d = ComMailItemData.FromContext(new FakeInspector { CurrentItem = new object() })!)
            {
                Assert.Null(d.Subject);
                Assert.Null(d.SenderEmailType);
                Assert.Null(d.GetExchangePrimarySmtp());
                Assert.Null(d.GetPropertyAccessorSmtp());
            }
        }
    }
}
