using System.Text.RegularExpressions;
using Mailgrove.App.Services.Fakes;
using Mailgrove.Contracts;

namespace Mailgrove.App.Tests;

/// <summary>The English demo set: same structure and rules as the German one, no German text.</summary>
public class FakeDataEnglishTests
{
    private static FakeDataSet English => FakeData.English;
    private static readonly Regex Address = new(@"[A-Za-z0-9._%+-]+@([A-Za-z0-9.-]+)", RegexOptions.Compiled);
    private static readonly string[] GermanWords = ["Rechnung", "Posteingang", "Gesendet", "Anhang", "Grüße", "Gruesse", "Angebot", "Gartenhaus", "Unterlagen", "Projekte", "Familie", "Kunden", "Hallo", "Guten Tag", "Viele", "Ich <"];

    [Fact]
    public void Counts_accounts_and_folders_match_the_german_set()
    {
        Assert.Equal(FakeData.MailCount, English.All.Count);
        Assert.Equal(FakeData.MailCount, English.All.Select(m => m.Message.Sha256).Distinct().Count());
        Assert.Equal(FakeData.German.Accounts.Select(a => (a.Id, a.Kind, a.Folders.Length)), English.Accounts.Select(a => (a.Id, a.Kind, a.Folders.Length)));
        // The same mail in both sets sits in the same account and (by index) in the same folder slot.
        foreach (var id in new[] { FakeData.LimaId, FakeData.OutlookId, FakeData.Pst2019Id })
            Assert.Equal(FakeData.German.All.Count(m => m.Message.Envelope.AccountId == id), English.All.Count(m => m.Message.Envelope.AccountId == id));
        Assert.Equal(FakeData.German.All.Count(m => m.HasRemoteImage), English.All.Count(m => m.HasRemoteImage));
        Assert.Equal(FakeData.German.All.Count(m => m.Attachments.Count > 0), English.All.Count(m => m.Attachments.Count > 0));
    }

    [Fact]
    public void Folders_are_the_english_names()
    {
        string[] lima = ["Inbox", "Inbox/Invoices", "Inbox/Customers", "Sent", "Archive"];
        string[] outlook = ["Inbox", "Sent", "Projects", "Projects/Roof", "Projects/Garden shed"];
        string[] pst = ["Inbox", "Sent", "Private", "Private/Family"];
        Assert.Equal(lima, English.Accounts.Single(a => a.Id == FakeData.LimaId).Folders);
        Assert.Equal(outlook, English.Accounts.Single(a => a.Id == FakeData.OutlookId).Folders);
        Assert.Equal(pst, English.Accounts.Single(a => a.Id == FakeData.Pst2019Id).Folders);
        foreach (var acc in English.Accounts)
            foreach (var folder in acc.Folders)
                Assert.Contains(English.All, m => m.Message.Envelope.AccountId == acc.Id && m.Message.Envelope.FolderPath == folder);

        var tree = English.BuildFolderTree();
        var limaRoot = tree.Single(r => r.AccountId == FakeData.LimaId);
        Assert.Equal(["Inbox", "Sent", "Archive"], limaRoot.Children.Select(c => c.FolderPath));
        Assert.Equal(["Inbox/Invoices", "Inbox/Customers"], limaRoot.Children[0].Children.Select(c => c.FolderPath));
        Assert.Equal(English.All.Count, tree.Sum(r => r.MessageCount));
    }

    [Fact]
    public void Mails_mentioning_an_attachment_have_one_and_vice_versa()
    {
        var mention = new Regex(@"\b(Attachment|attached|enclosed|attach\w*)\b", RegexOptions.IgnoreCase);
        foreach (var m in English.All)
        {
            Assert.Equal(m.Attachments.Count > 0, mention.IsMatch(m.Body));
            Assert.Equal(m.Attachments.Count > 0, m.Message.Envelope.HasAttachments);
            foreach (var a in m.Attachments) Assert.Contains(a.FileName, m.Body);
        }
    }

    [Fact]
    public void Attachment_names_fit_the_subject_topic()
    {
        foreach (var m in English.All.Where(m => m.Attachments.Count > 0))
            if (m.Message.Envelope.Subject.Contains("Invoice", StringComparison.OrdinalIgnoreCase))
                Assert.Contains(m.Attachments, a => a.FileName.StartsWith("invoice", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Only_reserved_example_addresses_appear()
    {
        foreach (var m in English.All)
        {
            var e = m.Message.Envelope;
            foreach (var s in new[] { e.From }.Concat(e.To))
                foreach (Match a in Address.Matches(s))
                    Assert.True(a.Groups[1].Value.EndsWith(".example", StringComparison.Ordinal), $"Domain {a.Groups[1].Value} in '{s}' is not reserved");
            foreach (Match a in Address.Matches(m.Body))
                Assert.EndsWith(".example", a.Groups[1].Value);
        }
    }

    [Fact]
    public void No_german_words_in_subjects_folders_bodies_or_attachments()
    {
        var umlaut = new Regex("[äöüßÄÖÜ]");
        foreach (var acc in English.Accounts)
            foreach (var f in acc.Folders)
                foreach (var w in GermanWords) Assert.DoesNotContain(w, f, StringComparison.OrdinalIgnoreCase);
        foreach (var m in English.All)
        {
            var e = m.Message.Envelope;
            var texts = new[] { e.Subject, e.FolderPath, e.From, string.Join(" ", e.To), m.Body }.Concat(m.Attachments.Select(a => a.FileName));
            foreach (var t in texts)
            {
                Assert.False(umlaut.IsMatch(t), $"umlaut in '{t}'");
                foreach (var w in GermanWords) Assert.DoesNotContain(w, t, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void Dates_in_the_text_use_en_US_formats()
    {
        var german = new Regex(@"\b\d{2}\.\d{2}\.\d{4}\b|\bUhr\b");
        var us = new Regex(@"\b\d{2}/\d{2}/\d{4}\b");
        Assert.DoesNotContain(English.All, m => german.IsMatch(m.Body));
        Assert.Contains(English.All, m => us.IsMatch(m.Body));
        Assert.Contains(English.All, m => Regex.IsMatch(m.Body, @"\b\d{1,2}:\d{2} (AM|PM)\b"));
        Assert.Contains(English.All, m => m.Message.Envelope.Subject.Contains("December", StringComparison.Ordinal) || m.Message.Envelope.Subject.Contains("March", StringComparison.Ordinal));
    }

    [Fact]
    public void Sent_mails_come_from_the_owner_and_newsletters_stay_apart_from_invoices()
    {
        foreach (var m in English.All)
        {
            var e = m.Message.Envelope;
            if (e.FolderPath.EndsWith("Sent", StringComparison.Ordinal)) Assert.StartsWith("Me <", e.From);
            else Assert.DoesNotContain("Me <", e.From);
        }
        var news = English.All.Where(m => m.Message.Envelope.Subject.StartsWith("Newsletter", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(news);
        foreach (var m in news)
        {
            Assert.DoesNotContain("Invoice", m.Message.Envelope.Subject, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Invoice", m.Body, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Newsletter", m.Message.Envelope.From);
        }
    }

    [Fact]
    public void The_forwarded_garden_shed_mail_has_two_attachments()
    {
        var m = English.All.First(x => x.Message.Envelope.Subject == "Fwd: Garden shed documents" && x.Message.Envelope.FolderPath != "Sent");
        Assert.Equal(["sketch-garden-shed.png", "survey-garden-shed.pdf"], m.Attachments.Select(a => a.FileName));
    }

    [Fact]
    public async Task Search_and_highlighting_work_on_the_english_set()
    {
        using var index = new FakeSearchIndex(English);
        var r = await index.SearchAsync(new SearchQuery { Text = "\"garden shed\"", Take = 50 }, CancellationToken.None);
        Assert.True(r.TotalCount > 0);
        var expected = English.All.LongCount(m => m.Message.Envelope.Subject.Contains("garden shed", StringComparison.OrdinalIgnoreCase)
            || m.Message.Envelope.From.Contains("garden shed", StringComparison.OrdinalIgnoreCase) || m.Body.Contains("garden shed", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(expected, r.TotalCount);
        Assert.All(r.Hits, h => Assert.Contains(SnippetMarkers.Start, h.Snippet));

        var folder = await index.SearchAsync(new SearchQuery { FolderPath = "Projects/Garden shed", Take = 10 }, CancellationToken.None);
        Assert.True(folder.TotalCount > 0);
        Assert.All(folder.Hits, h => Assert.StartsWith("Projects/Garden shed", h.Message.Envelope.FolderPath));

        var att = await index.SearchAsync(new SearchQuery { Text = "has:attachment", Take = 10 }, CancellationToken.None);
        Assert.Equal(English.All.LongCount(m => m.Attachments.Count > 0), att.TotalCount);

        var german = await index.SearchAsync(new SearchQuery { Text = "Rechnung" }, CancellationToken.None);
        Assert.Equal(0, german.TotalCount);
    }

    [Fact]
    public void The_default_set_follows_the_ui_language()
    {
        // The tests run with an English UI (TestLanguage), so the default set is the English one.
        Assert.Same(English, FakeData.Current);
        Assert.Equal("Inbox", FakeData.Accounts[0].Folders[0]);
    }
}
