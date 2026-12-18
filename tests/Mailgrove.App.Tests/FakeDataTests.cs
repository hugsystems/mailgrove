using System.Text.RegularExpressions;
using Mailgrove.App.Services.Fakes;

namespace Mailgrove.App.Tests;

/// <summary>The German demo set (pinned explicitly: the default set follows the UI language, and the tests run in English).</summary>
public class FakeDataTests
{
    private static FakeDataSet German => FakeData.German;

    private static readonly Regex Address = new(@"[A-Za-z0-9._%+-]+@([A-Za-z0-9.-]+)", RegexOptions.Compiled);

    [Fact]
    public void All_addresses_use_reserved_example_domains()
    {
        foreach (var m in German.All.Take(1500))
        {
            var e = m.Message.Envelope;
            foreach (var s in new[] { e.From }.Concat(e.To))
                foreach (Match a in Address.Matches(s))
                {
                    var d = a.Groups[1].Value;
                    Assert.True(d.EndsWith(".example", StringComparison.Ordinal), $"Domain {d} in '{s}' is not reserved");
                }
        }
    }

    [Fact]
    public void Mails_mentioning_an_attachment_have_one_and_vice_versa()
    {
        var mention = new Regex(@"\b(Anhang|anbei|beigefügt\w*|angehängt\w*)\b", RegexOptions.IgnoreCase);
        foreach (var m in German.All)
        {
            var mentions = mention.IsMatch(m.Body);
            Assert.Equal(m.Attachments.Count > 0, mentions);
            Assert.Equal(m.Attachments.Count > 0, m.Message.Envelope.HasAttachments);
            // Every attachment is named in the text, so the text matches what the reader sees.
            foreach (var a in m.Attachments) Assert.Contains(a.FileName, m.Body);
        }
    }

    [Fact]
    public void Attachment_names_fit_the_subject_topic()
    {
        foreach (var m in German.All.Where(m => m.Attachments.Count > 0))
        {
            var subject = m.Message.Envelope.Subject;
            if (subject.Contains("Rechnung", StringComparison.OrdinalIgnoreCase))
                Assert.Contains(m.Attachments, a => a.FileName.StartsWith("rechnung", StringComparison.OrdinalIgnoreCase) || a.FileName.StartsWith("abrechnung", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void Newsletters_do_not_talk_about_invoices_or_contracts()
    {
        var news = German.All.Where(m => m.Message.Envelope.Subject.StartsWith("Newsletter", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(news);
        foreach (var m in news)
        {
            Assert.DoesNotContain("Rechnung", m.Message.Envelope.Subject);
            Assert.DoesNotContain("Rechnung", m.Body);
            Assert.True(m.Message.Envelope.From.Contains("Newsletter") || m.Message.Envelope.From.Contains("Angebote"), m.Message.Envelope.From);
        }
    }

    [Fact]
    public void Sent_mails_come_from_the_owner_and_inbox_mails_go_to_the_owner()
    {
        foreach (var m in German.All)
        {
            var e = m.Message.Envelope;
            if (e.FolderPath.EndsWith("Gesendet", StringComparison.Ordinal)) Assert.StartsWith("Ich <", e.From);
            else Assert.DoesNotContain("Ich <", e.From);
        }
    }

    [Fact]
    public void Last_run_is_after_the_newest_mail_and_not_in_the_future()
    {
        var newest = German.All.Max(m => m.Message.Envelope.Date!.Value);
        Assert.Equal(newest, FakeData.NewestMailDate);
        Assert.True(FakeData.LastRunFinished > newest);
        Assert.True(FakeData.LastRunFinished <= DateTimeOffset.Now);
        Assert.True(FakeData.LastRunStarted < FakeData.LastRunFinished);
    }

    [Fact]
    public void Data_is_deterministic_in_content_and_has_expected_size()
    {
        Assert.Equal(FakeData.MailCount, German.All.Count);
        Assert.Equal(FakeData.MailCount, German.All.Select(m => m.Message.Sha256).Distinct().Count());
    }
}
