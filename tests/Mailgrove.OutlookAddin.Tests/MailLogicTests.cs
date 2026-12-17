using System;
using Mailgrove.Links;
using Mailgrove.OutlookAddin;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    public class SubjectNormalizerTests
    {
        [Theory]
        [InlineData("AW: Rechnung", "Rechnung")]
        [InlineData("RE: Rechnung", "Rechnung")]
        [InlineData("WG: Rechnung", "Rechnung")]
        [InlineData("FW: Rechnung", "Rechnung")]
        [InlineData("Fwd: Rechnung", "Rechnung")]
        [InlineData("aw: re: WG: FW: Rechnung 2024", "Rechnung 2024")]
        [InlineData("  RE:Rechnung  ", "Rechnung")]
        [InlineData("Re[2]: Rechnung", "Rechnung")]
        [InlineData("Rechnung RE: Teil", "Rechnung RE: Teil")]
        [InlineData("Reservierung", "Reservierung")]
        [InlineData("Award: Gewinn", "Award: Gewinn")]
        [InlineData("RE:", "")]
        [InlineData("", "")]
        [InlineData(null, "")]
        public void Strips_reply_and_forward_prefixes(string? input, string expected)
        {
            Assert.Equal(expected, SubjectNormalizer.StripPrefixes(input));
        }
    }

    public class SenderResolverTests
    {
        [Fact]
        public void Smtp_sender_uses_address_directly()
        {
            Assert.Equal("anna@example.org", SenderResolver.Resolve(new FakeMail()));
        }

        [Fact]
        public void Exchange_sender_uses_primary_smtp_of_exchange_user()
        {
            var m = new FakeMail { SenderEmailType = "EX", SenderEmailAddress = "/O=FIRMA/OU=EXCHANGE/CN=RECIPIENTS/CN=ANNA", ExchangeSmtp = "anna@firma.example" };
            Assert.Equal("anna@firma.example", SenderResolver.Resolve(m));
        }

        [Fact]
        public void Exchange_sender_falls_back_to_property_accessor()
        {
            var m = new FakeMail { SenderEmailType = "EX", SenderEmailAddress = "/O=X/CN=A", ExchangeSmtp = null, PropertySmtp = "anna@firma.example" };
            Assert.Equal("anna@firma.example", SenderResolver.Resolve(m));
        }

        [Fact]
        public void Exchange_sender_without_smtp_falls_back_to_display_name_never_to_x500()
        {
            var m = new FakeMail { SenderEmailType = "EX", SenderEmailAddress = "/O=X/CN=A", SenderName = "Anna Beispiel" };
            Assert.Equal("Anna Beispiel", SenderResolver.Resolve(m));
        }

        [Fact]
        public void Returns_null_when_nothing_usable()
        {
            var m = new FakeMail { SenderEmailType = "EX", SenderEmailAddress = "/O=X", SenderName = " " };
            Assert.Null(SenderResolver.Resolve(m));
        }

        [Fact]
        public void Smtp_type_with_empty_address_tries_other_sources()
        {
            var m = new FakeMail { SenderEmailType = "SMTP", SenderEmailAddress = "", PropertySmtp = "a@b.example" };
            Assert.Equal("a@b.example", SenderResolver.Resolve(m));
        }
    }

    public class AddinCommandsTests
    {
        private readonly FakeShell _shell = new FakeShell();
        private readonly FakeNotifier _notify = new FakeNotifier();
        private readonly FakeLog _log = new FakeLog();
        private bool _registered = true;
        private AddinCommands Make() { return new AddinCommands(_shell, () => _registered, _notify, _log); }

        [Fact]
        public void Search_opens_link_with_query()
        {
            Make().Search("Müller & Söhne");
            Assert.Single(_shell.Opened);
            Assert.Equal("mailgrove://search?q=M%C3%BCller%20%26%20S%C3%B6hne", _shell.Opened[0]);
            Assert.Empty(_notify.Messages);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("   ")]
        public void Search_without_text_tells_user_and_opens_nothing(string? text)
        {
            Make().Search(text);
            Assert.Empty(_shell.Opened);
            Assert.Equal(new[] { AppIdentity.NoSearchTextMessage }, _notify.Messages);
        }

        [Fact]
        public void OpenArchive_opens_open_link()
        {
            Make().OpenArchive();
            Assert.Equal(new[] { "mailgrove://open" }, _shell.Opened);
        }

        [Fact]
        public void SameSender_uses_resolved_address_and_disposes_mail()
        {
            var mail = new FakeMail { SenderEmailType = "EX", SenderEmailAddress = "/O=X", ExchangeSmtp = "a@firma.example" };
            Make().SameSender(mail);
            Assert.Equal(new[] { "mailgrove://search?from=a%40firma.example" }, _shell.Opened);
            Assert.True(mail.Disposed);
        }

        [Fact]
        public void SameSubject_strips_prefixes()
        {
            Make().SameSubject(new FakeMail { Subject = "AW: WG: Angebot" });
            Assert.Equal(new[] { "mailgrove://search?subject=Angebot" }, _shell.Opened);
        }

        [Fact]
        public void SameSubject_without_subject_tells_user()
        {
            Make().SameSubject(new FakeMail { Subject = "RE:" });
            Assert.Empty(_shell.Opened);
            Assert.Equal(new[] { AppIdentity.NoSubjectMessage }, _notify.Messages);
        }

        [Fact]
        public void SameConversation_uses_conversation_topic_and_falls_back_to_subject()
        {
            Make().SameConversation(new FakeMail { ConversationTopic = "Projekt X", Subject = "AW: Projekt X" });
            Make().SameConversation(new FakeMail { ConversationTopic = "", Subject = "AW: Anderes" });
            Assert.Equal(new[] { "mailgrove://search?subject=Projekt%20X", "mailgrove://search?subject=Anderes" }, _shell.Opened);
        }

        [Fact]
        public void No_mail_selected_tells_user()
        {
            var c = Make();
            c.SameSender(null); c.SameSubject(null); c.SameConversation(null);
            Assert.Empty(_shell.Opened);
            Assert.All(_notify.Messages, m => Assert.Equal(AppIdentity.NoMailSelectedMessage, m));
            Assert.Equal(3, _notify.Messages.Count);
        }

        [Fact]
        public void Missing_sender_tells_user()
        {
            Make().SameSender(new FakeMail { SenderEmailType = "EX", SenderEmailAddress = "", SenderName = "" });
            Assert.Equal(new[] { AppIdentity.NoSenderMessage }, _notify.Messages);
        }

        [Fact]
        public void Unregistered_protocol_gives_clear_message_and_does_not_launch()
        {
            _registered = false;
            Make().Search("x");
            Assert.Empty(_shell.Opened);
            Assert.Equal(new[] { AppIdentity.NotInstalledMessage }, _notify.Messages);
            Assert.Contains(_log.Entries, e => e.StartsWith("W "));
        }

        [Fact]
        public void Launch_failure_is_logged_and_never_thrown()
        {
            _shell.Throw = new System.ComponentModel.Win32Exception(1155);
            Make().Search("x");
            Assert.Equal(new[] { AppIdentity.GenericErrorMessage }, _notify.Messages);
            Assert.Contains(_log.Entries, e => e.StartsWith("E ") && e.Contains("Win32Exception"));
        }

        [Fact]
        public void Failing_mail_access_is_logged_and_never_thrown_and_mail_is_disposed()
        {
            var mail = new FakeMail { ThrowOnSubject = true };
            Make().SameSubject(mail);
            Assert.True(mail.Disposed);
            Assert.Empty(_shell.Opened);
            Assert.Contains(_log.Entries, e => e.StartsWith("E "));
            Assert.Equal(new[] { AppIdentity.GenericErrorMessage }, _notify.Messages);
        }

        [Fact]
        public void Failing_notifier_does_not_escape()
        {
            var c = new AddinCommands(_shell, () => false, new ThrowingNotifier(), _log);
            c.Search("x");
        }

        private sealed class ThrowingNotifier : IUserNotifier { public void Show(string message) { throw new InvalidOperationException(); } }
    }
}
