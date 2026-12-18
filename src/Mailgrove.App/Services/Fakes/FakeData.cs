using Mailgrove.App.Helpers;
using System.Security.Cryptography;
using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.App.Services.Fakes;

/// <summary>One generated fake mail incl. body. Only used by the fake services.</summary>
public sealed record FakeMail(ArchivedMessage Message, string Body, IReadOnlyList<ParsedAttachment> Attachments, bool HasRemoteImage);

/// <summary>
/// Deterministic sample data: 3 accounts, folder tree, 5000 mails. There are two data sets with the same structure, counts and rules:
/// German (<see cref="German"/>) and English (<see cref="English"/>). <see cref="Current"/> picks one, once, from the UI language.
/// The mail text is demo content (not UI text): the search and the highlighting are tested with it, and the README screenshots show it.
/// </summary>
public static class FakeData
{
    public const string LimaId = "lima-info";
    public const string OutlookId = "outlook-pst";
    public const string Pst2019Id = "pst-2019";
    public const int MailCount = 5000;

    /// <summary>Reference time of the fake data: all dates are relative to it, so "today" always looks right.</summary>
    public static readonly DateTimeOffset Reference = TruncateToMinute(DateTimeOffset.Now);

    /// <summary>Date of the most recent fake mail.</summary>
    public static DateTimeOffset NewestMailDate { get; } = Reference.AddMinutes(-95);

    /// <summary>The last fake archive run happened right after the newest mail arrived (so the status bar is consistent with the list).</summary>
    public static DateTimeOffset LastRunStarted { get; } = NewestMailDate.AddMinutes(2);
    public static DateTimeOffset LastRunFinished { get; } = NewestMailDate.AddMinutes(9);

    /// <summary>The owner's own address. Only reserved example domains (*.example) appear in the fake data.</summary>
    public const string OwnAddress = "info@example.example";

    private static DateTimeOffset TruncateToMinute(DateTimeOffset d) => new(d.Year, d.Month, d.Day, d.Hour, d.Minute, 0, d.Offset);

    private static readonly Lazy<FakeDataSet> _german = new(() => new FakeDataSet(FakeDataTexts.German));
    private static readonly Lazy<FakeDataSet> _english = new(() => new FakeDataSet(FakeDataTexts.English));
    private static readonly Lazy<FakeDataSet> _current = new(() => Loc.IsGerman ? German : English);

    public static FakeDataSet German => _german.Value;
    public static FakeDataSet English => _english.Value;

    /// <summary>German UI: the German set. Every other language: the English set. Decided once, on first use (after the app applied the UI language).</summary>
    public static FakeDataSet Current => _current.Value;

    public static IReadOnlyList<(string Id, string Name, SourceKind Kind, string[] Folders)> Accounts => Current.Accounts;
    public static IReadOnlyList<FakeMail> All => Current.All;
    public static FakeMail? Find(string sha) => Current.Find(sha);
    public static IReadOnlyList<FolderNode> BuildFolderTree() => Current.BuildFolderTree();
}

/// <summary>One complete demo data set in one language.</summary>
public sealed class FakeDataSet
{
    private readonly FakeDataTexts _t;
    private readonly Lazy<IReadOnlyList<FakeMail>> _all;
    private readonly Lazy<Dictionary<string, FakeMail>> _bySha;

    internal FakeDataSet(FakeDataTexts texts)
    {
        _t = texts;
        Accounts =
        [
            (FakeData.LimaId, "Example Mail", SourceKind.Imap, texts.LimaFolders),
            (FakeData.OutlookId, L10n.Get("Demo.OutlookPst"), SourceKind.OutlookStore, texts.OutlookFolders),
            (FakeData.Pst2019Id, L10n.Get("Demo.Pst2019"), SourceKind.PstFile, texts.PstFolders),
        ];
        _all = new(Generate);
        _bySha = new(() => All.ToDictionary(m => m.Message.Sha256));
    }

    public bool IsGerman => _t.IsGerman;

    /// <summary>The folder (last path segment) that holds the sent mails of this language ("Gesendet" / "Sent").</summary>
    public string SentFolder => _t.SentFolder;

    /// <summary>The label in front of "From" for mails sent by the owner ("Ich" / "Me").</summary>
    public string MeLabel => _t.Me;

    /// <summary>Texts of the other fake services that show sample mail data (skipped items, import report).</summary>
    public string SkippedMailSubject => _t.SkippedMailSubject;
    public string SkippedCalendarItem => _t.SkippedCalendarItem;
    public string SkippedInboxMail => _t.SkippedInboxMail;

    public IReadOnlyList<(string Id, string Name, SourceKind Kind, string[] Folders)> Accounts { get; }

    public IReadOnlyList<FakeMail> All => _all.Value;

    public FakeMail? Find(string sha) => _bySha.Value.GetValueOrDefault(sha);

    private string Fill(string text, int number, DateTimeOffset date, Random rnd) => text
        .Replace("{n}", number.ToString())
        .Replace("{m}", date.ToString("MMMM", _t.Culture))
        .Replace("{y}", date.Year.ToString())
        .Replace("{d}", date.AddDays(7 + rnd.Next(14)).ToString(_t.DateFormat, _t.Culture))
        .Replace("{t}", _t.FormatTime(8 + rnd.Next(9), rnd.Next(2) == 0 ? 0 : 30));

    /// <summary>Which topics belong into which folder (by last path segment).</summary>
    private IEnumerable<FakeTemplate> TemplatesFor(string folder)
    {
        var name = folder[(folder.LastIndexOf('/') + 1)..];
        var role = _t.FolderRoles.GetValueOrDefault(name);
        var all = _t.Templates;
        return role switch
        {
            "sent" => all.Where(t => t.SentParagraphs is not null),
            "invoices" => all.Where(t => t.Topic == "invoice"),
            "customers" => all.Where(t => t.Topic == "customer"),
            "roof" => all.Where(t => t.Topic == "dach"),
            "shed" => all.Where(t => t.Topic == "garten"),
            "family" => all.Where(t => t.Topic == "family"),
            "private" => all.Where(t => t.Topic is "family" or "general"),
            "projects" => all.Where(t => t.Topic is "dach" or "garten" or "customer"),
            _ => all,
        };
    }

    private static string ContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".zip" => "application/zip",
        _ => "application/octet-stream",
    };

    private static int FileSize(string fileName, Random rnd) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" => rnd.Next(150_000, 2_000_000),
        ".zip" => rnd.Next(2_000_000, 15_000_000),
        ".xlsx" => rnd.Next(25_000, 300_000),
        _ => rnd.Next(40_000, 900_000),
    };

    private IReadOnlyList<FakeMail> Generate()
    {
        var rnd = new Random(20261216);
        var list = new List<FakeMail>(FakeData.MailCount);
        for (var i = 0; i < FakeData.MailCount; i++)
        {
            // Weighted account choice: Lima 45 %, Outlook 40 %, PST 15 %. The very recent mails never come from the old PST.
            var r = rnd.Next(100);
            var acc = Accounts[r < 45 ? 0 : r < 85 ? 1 : 2];
            if (i < 25 && acc.Id == FakeData.Pst2019Id) acc = Accounts[0];
            var folder = acc.Folders[rnd.Next(acc.Folders.Length)];
            var date = acc.Id == FakeData.Pst2019Id
                ? new DateTimeOffset(2014, 1, 1, 8, 0, 0, TimeSpan.FromHours(1)).AddMinutes(rnd.Next(60 * 24 * 365 * 5))
                : FakeData.NewestMailDate.AddMinutes(-rnd.Next(1, 60 * 24 * 365 * 6));
            if (i < 25) date = FakeData.NewestMailDate.AddMinutes(-i * 97); // a few very recent mails ("today" formatting)

            var candidates = TemplatesFor(folder).ToList();
            var t = candidates[i < 25 ? (i * 7 + 3) % candidates.Count : rnd.Next(candidates.Count)]; // recent mails: varied topics
            var sent = _t.FolderRoles.GetValueOrDefault(folder[(folder.LastIndexOf('/') + 1)..]) == "sent";
            var cp = _t.Counterparts[t.From[rnd.Next(t.From.Length)]];

            var number = rnd.Next(10000, 99999);
            var subject = Fill(t.Subject, number, date, rnd);
            var attachments = new List<ParsedAttachment>();
            foreach (var an in t.Attach ?? [])
            {
                var fileName = Fill(an, number, date, rnd);
                attachments.Add(new ParsedAttachment(fileName, ContentType(fileName), FileSize(fileName, rnd), null, false));
            }

            var from = sent ? $"{_t.Me} <{FakeData.OwnAddress}>" : cp.Display;
            var to = sent ? new[] { cp.Display } : new[] { FakeData.OwnAddress };

            var greeting = sent ? (cp.Person ? _t.GreetingPerson : _t.GreetingFormal) : (cp.Person || t.Topic == "family" ? _t.GreetingPerson : _t.GreetingFormal);
            var body = new StringBuilder(greeting).Append("\n\n");
            foreach (var p in sent ? t.SentParagraphs! : t.Paragraphs) body.Append(Fill(p, number, date, rnd)).Append("\n\n");
            if (attachments.Count > 0)
                body.Append(_t.AttachmentLabel).Append(": ").Append(string.Join(", ", attachments.Select(a => a.FileName))).Append("\n\n");
            body.Append(cp.Person || sent ? _t.ClosingPerson : _t.ClosingFormal).Append('\n').Append(sent ? _t.OwnName : SenderNameOnly(cp.Display));

            var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("fake-mail-" + i))).ToLowerInvariant();
            var size = rnd.Next(4_000, 30_000) + attachments.Sum(a => (int)a.Size) + body.Length;
            var env = new MessageEnvelope
            {
                AccountId = acc.Id,
                FolderPath = folder,
                Source = acc.Kind,
                SourceItemId = $"{i}",
                Format = acc.Kind == SourceKind.Imap ? MessageFormat.Eml : MessageFormat.Msg,
                Date = date,
                Subject = subject,
                From = from,
                To = to,
                HasAttachments = attachments.Count > 0,
                Size = size,
            };
            list.Add(new FakeMail(new ArchivedMessage(sha, env.Size ?? 0, env, $"pack-{date:yyyyMMdd}-{i / 400 + 1:0000}"),
                body.ToString(), attachments, HasRemoteImage: t.Remote));
        }
        list.Sort((a, b) => Nullable.Compare(b.Message.Envelope.Date, a.Message.Envelope.Date));
        return list;
    }

    private static string SenderNameOnly(string s)
    {
        var lt = s.IndexOf('<');
        return lt > 0 ? s[..lt].Trim() : s;
    }

    public IReadOnlyList<FolderNode> BuildFolderTree()
    {
        var roots = new List<FolderNode>();
        foreach (var acc in Accounts)
        {
            var mails = All.Where(m => m.Message.Envelope.AccountId == acc.Id).ToList();
            FolderNode Build(string path)
            {
                var prefix = path + "/";
                var count = mails.Count(m => m.Message.Envelope.FolderPath == path || m.Message.Envelope.FolderPath.StartsWith(prefix, StringComparison.Ordinal));
                var children = acc.Folders
                    .Where(f => f.StartsWith(prefix, StringComparison.Ordinal) && !f[prefix.Length..].Contains('/'))
                    .Select(Build).ToList();
                return new FolderNode(acc.Id, acc.Name, path, count, children);
            }
            var top = acc.Folders.Where(f => !f.Contains('/')).Select(Build).ToList();
            roots.Add(new FolderNode(acc.Id, acc.Name, "", mails.Count, top));
        }
        return roots;
    }
}
