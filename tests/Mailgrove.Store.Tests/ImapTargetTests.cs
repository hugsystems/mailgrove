using System.Security.Cryptography;
using System.Text;
using Mailgrove.Contracts;
using MimeKit;
using Xunit;

namespace Mailgrove.Store.Tests;

/// <summary>Package A3, parts that need no server: model and validation, the bytes of the IMAP copy, folder names, local map, .msg conversion.</summary>
public sealed class ImapTargetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mg-a3-" + Guid.NewGuid().ToString("N")[..8]);

    public ImapTargetTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static StorageTarget Local(string id = "lokal", bool required = true) =>
        new() { Id = id, DisplayName = id, Kind = StorageKind.LocalFolder, Path = @"C:\x\" + id, Required = required };

    private static StorageTarget Imap(string id = "nas", bool required = false) =>
        StorageTarget.CreateImap(id, "NAS", "nas.example.org", "Mailgrove/test", "ich", required: required);

    // ---------------------------------------------------------------- model + validation

    [Fact]
    public void CreateImap_UsesDefaults_PortSslBaseFolder_AndAddressText()
    {
        var t = StorageTarget.CreateImap("nas", "NAS", "nas.example.org", "cred", "ich");
        Assert.Equal(StorageKind.Imap, t.Kind);
        Assert.Equal(993, t.ImapPort);
        Assert.True(t.ImapSsl);
        Assert.Equal("Mailgrove", t.ImapBaseFolder);
        Assert.Equal("imap://ich@nas.example.org:993/Mailgrove", t.Path);
        Assert.False(t.Required);
        Assert.True(t.IsImap);
        Assert.False(t.IsPackTarget);
        Assert.Empty(StorageValidation.Validate(t));
    }

    [Fact]
    public void Settings_RoundTripThroughJson_KeepsImapFields_AndOldFilesStillLoad()
    {
        var settings = new AppSettings { Storages = [Local(), Imap()] };
        var json = System.Text.Json.JsonSerializer.Serialize(settings, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("isImap", json, StringComparison.OrdinalIgnoreCase);   // computed properties are not stored
        var back = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.Equal(StorageKind.Imap, back.Storages[1].Kind);
        Assert.Equal("nas.example.org", back.Storages[1].ImapHost);
        Assert.Equal("Mailgrove/test", back.Storages[1].CredentialTarget);

        // a target saved before A3 has none of the IMAP fields
        var old = System.Text.Json.JsonSerializer.Deserialize<StorageTarget>(
            """{"id":"lokal","displayName":"Lokal","kind":"localFolder","path":"C:\\a","required":true,"enabled":true}""",
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase) } })!;
        Assert.Equal(StorageKind.LocalFolder, old.Kind);
        Assert.Equal(993, old.ImapPort);
        Assert.Equal("Mailgrove", old.ImapBaseFolder);
    }

    [Theory]
    [InlineData("", "The IMAP server (host) is missing.")]
    [InlineData("imap://nas", "without \"imap://\"")]
    [InlineData("nas:993", "Put the port in the")]
    [InlineData("nas local", "without \"imap://\"")]
    public void Validate_RejectsBadHosts(string host, string expectedPart)
    {
        var t = Imap() with { ImapHost = host };
        Assert.Contains(StorageValidation.Validate(t), p => p.Contains(expectedPart));
    }

    [Fact]
    public void Validate_RequiresCredentialTarget_AndSensiblePortAndBaseFolder()
    {
        Assert.Contains(StorageValidation.Validate(Imap() with { CredentialTarget = null }), p => p.Contains("sign-in details"));
        Assert.Contains(StorageValidation.Validate(Imap() with { ImapPort = 0 }), p => p.Contains("port must"));
        Assert.Contains(StorageValidation.Validate(Imap() with { ImapPort = 70000 }), p => p.Contains("port must"));
        foreach (var bad in new[] { "", "/Mailgrove", "Mailgrove/", "A//B", "A/../B", "A/*", "A\\B" })
            Assert.NotNull(StorageValidation.BaseFolderProblem(bad));
        foreach (var good in new[] { "Mailgrove", "Archiv/Mailgrove", "Büro Archiv" })
            Assert.Null(StorageValidation.BaseFolderProblem(good));
    }

    [Fact]
    public void ValidateSet_ImapAlone_IsRejected_ImapNeedsARequiredPackTarget()
    {
        Assert.Contains(StorageValidation.ValidateSet([Imap(required: true)]), p => p.Contains("An IMAP server alone is not enough"));
        Assert.Contains(StorageValidation.ValidateSet([Local(required: false), Imap(required: true)]), p => p.Contains("required storage location must be"));
        Assert.Empty(StorageValidation.ValidateSet([Local(), Imap()]));
        Assert.Empty(StorageValidation.ValidateSet([Local(), Imap(required: true)]));
        // a disabled pack target does not count
        Assert.NotEmpty(StorageValidation.ValidateSet([Local() with { Enabled = false }, Imap()]));
        Assert.Contains(StorageValidation.ValidateSet([Local(), Local() with { Path = @"C:\y" }]), p => p.Contains("more than once"));
    }

    [Fact]
    public void DeleteFromSources_NeedsAPackTarget_ARequiredImapAloneIsNotEnough()
    {
        Assert.False(new AppSettings { Storages = [Imap(required: true)] }.CanDeleteFromSources());
        Assert.True(new AppSettings { Storages = [Local(), Imap(required: true)] }.CanDeleteFromSources());
        Assert.False(new AppSettings { Storages = [Local(required: false), Imap(required: true)] }.CanDeleteFromSources());
    }

    [Fact]
    public void ActiveStorages_ImapCountsWithoutPath_ButNotWithoutHost()
    {
        var noPath = Imap() with { Path = "" };
        Assert.Contains(new AppSettings { Storages = [Local(), noPath] }.ActiveStorages(), t => t.IsImap);
        var noHost = Imap() with { ImapHost = null, Path = "" };
        Assert.DoesNotContain(new AppSettings { Storages = [Local(), noHost] }.ActiveStorages(), t => t.IsImap);
    }

    [Fact]
    public void ReplicatedStore_WithOnlyAnImapTarget_IsRefused()
    {
        var imap = new StoreTarget("nas", "NAS", "imap://x", true, new ImapStoreOptions("nas", 993, true, null, "Mailgrove", () => null));
        var ex = Assert.Throws<ArgumentException>(() => new ReplicatedArchiveStore([imap], _dir, 1_000_000, "T"));
        Assert.Contains("IMAP-only archive", ex.Message);
        Assert.Throws<ArgumentException>(() => ReplicatedArchiveStore.CreateView([imap], _dir));
    }

    // ---------------------------------------------------------------- bytes of the IMAP copy

    [Fact]
    public void WithHashHeader_PrependsOneLine_OriginalBytesFollowUnchanged_HashOfOriginalIsStable()
    {
        var original = Encoding.UTF8.GetBytes("From: a@b.c\r\nSubject: Grüße\r\n\r\nKörper\r\n");
        var sha = Sha(original);
        var copy = ImapRaw.WithHashHeader(original, sha);

        Assert.StartsWith($"X-Mailgrove-Sha256: {sha}\r\n", Encoding.ASCII.GetString(copy, 0, 21 + 64 + 2));
        Assert.True(ImapRaw.TryReadHashHeader(copy, out var read, out var offset));
        Assert.Equal(sha, read);
        Assert.Equal(original, copy[offset..]);
        Assert.Equal(sha, Sha(copy[offset..]));                 // the Mailgrove hash still refers to the original
        Assert.NotEqual(sha, Sha(copy));                        // the copy with the header is a different byte sequence
    }

    [Fact]
    public void TryReadHashHeader_OnlyTheFirstLineIsOurs_AnOriginalWithTheSameHeaderKeepsItOnLineTwo()
    {
        var original = Encoding.ASCII.GetBytes("X-Mailgrove-Sha256: 0000\r\nSubject: s\r\n\r\nb");
        var copy = ImapRaw.WithHashHeader(original, "abcd");
        Assert.True(ImapRaw.TryReadHashHeader(copy, out var read, out var offset));
        Assert.Equal("abcd", read);
        Assert.Equal(original, copy[offset..]);
        Assert.False(ImapRaw.TryReadHashHeader(Encoding.ASCII.GetBytes("Subject: s\r\n\r\nb"), out _, out _));
        Assert.False(ImapRaw.TryReadHashHeader([], out _, out _));
    }

    [Fact]
    public void CheckContent_AcceptsExact_AcceptsCrlfNormalization_RejectsDamage_RejectsOtherHeaderHash()
    {
        var original = Encoding.ASCII.GetBytes("Subject: s\nTo: x@y.z\n\nzeile eins\nzeile zwei\n");   // bare LF, as some old mails have
        var sha = Sha(original);
        var sent = ImapRaw.Sha256Hex(original);
        var normalized = ImapRaw.Sha256Hex(ImapRaw.NormalizeLineBreaks(original));

        Assert.True(ImapMirror.CheckContent(ImapRaw.WithHashHeader(original, sha), sha, sent, normalized).Ok);

        // a server that stores CRLF only
        var crlf = ImapRaw.WithHashHeader(ImapRaw.NormalizeLineBreaks(original), sha);
        var accepted = ImapMirror.CheckContent(crlf, sha, sent, normalized);
        Assert.True(accepted.Ok);
        Assert.True(accepted.Normalized);

        var damaged = ImapRaw.WithHashHeader(original, sha);
        damaged[^3] ^= 0x01;
        Assert.False(ImapMirror.CheckContent(damaged, sha, sent, normalized).Ok);
        Assert.False(ImapMirror.CheckContent(original, sha, sent, normalized).Ok);                        // header missing
        Assert.False(ImapMirror.CheckContent(ImapRaw.WithHashHeader(original, "ffff"), sha, sent, normalized).Ok);   // header names another mail
    }

    [Fact]
    public void NormalizeLineBreaks_OnlyAddsMissingCr()
    {
        Assert.Equal("a\r\nb\r\nc"u8.ToArray(), ImapRaw.NormalizeLineBreaks("a\nb\r\nc"u8));
        Assert.Equal([], ImapRaw.NormalizeLineBreaks([]));
    }

    // ---------------------------------------------------------------- folder names

    [Fact]
    public void FolderSegments_BaseAccountOriginal_CleanedOfWildcardsAndSeparators()
    {
        Assert.Equal(["Mailgrove", "Büro Müller", "Projekte", "Dachbau"], ImapFolderNames.Segments("Mailgrove", "Büro Müller", "Projekte/Dachbau"));
        Assert.Equal(["Archiv", "Mailgrove", "Konto", "INBOX"], ImapFolderNames.Segments("Archiv/Mailgrove", "Konto", "INBOX"));
        Assert.Equal(["Mailgrove", "a_b", "x_y", "z_"], ImapFolderNames.Segments("Mailgrove", "a/b", "x*y/z%"));
        Assert.Equal("_", ImapFolderNames.Clean(".."));
        Assert.Equal("_", ImapFolderNames.Clean("  "));
        Assert.Equal("a_b", ImapFolderNames.ForServer("a.b", '.'));
        Assert.Equal("a.b", ImapFolderNames.ForServer("a.b", '/'));
    }

    [Theory]
    [InlineData("INBOX", "INBOX")]
    [InlineData("Mailgrove/Büro", "Mailgrove/B&APw-ro")]
    [InlineData("A&B", "A&-B")]
    [InlineData("März", "M&AOQ-rz")]
    [InlineData("日本", "&ZeVnLA-")]
    public void EncodeMailbox_IsModifiedUtf7(string name, string expected) => Assert.Equal(expected, RawImapAppender.EncodeMailbox(name));

    [Fact]
    public void ParseAppendUid_ReadsTheResponseCode()
    {
        Assert.Equal((1700u, 42u), RawImapAppender.ParseAppendUid("OK [APPENDUID 1700 42] APPEND completed"));
        Assert.Null(RawImapAppender.ParseAppendUid("OK APPEND completed"));
    }

    // ---------------------------------------------------------------- local map

    [Fact]
    public void Map_IsAppendOnly_SurvivesRestart_ForgetIsRemembered_TornLastLineIsIgnored()
    {
        var map = new ImapMap(_dir);
        map.Add(new ImapMap.Entry("aa", "Mailgrove/K/INBOX", 7, 1));
        map.Add(new ImapMap.Entry("aa", "Mailgrove/K/Rechnungen", 9, 4));
        map.Add(new ImapMap.Entry("bb", "Mailgrove/K/INBOX", 7, 2, SentHash: "ccc", Conversion: "msgreader"));
        Assert.Equal(3, map.Count);
        Assert.Equal(2, map.DistinctMessages);
        map.Forget(ImapMap.MakeKey("aa", "Mailgrove/K/Rechnungen"));
        File.AppendAllText(Path.Combine(_dir, "map.jsonl"), "{\"sha\":\"zz\",\"folder\":\"torn");   // a crash in the middle of a line

        var again = new ImapMap(_dir);
        Assert.Equal(2, again.Count);
        Assert.True(again.Contains(ImapMap.MakeKey("aa", "Mailgrove/K/INBOX")));
        Assert.False(again.Contains(ImapMap.MakeKey("aa", "Mailgrove/K/Rechnungen")));
        Assert.True(again.HasMessage("bb"));
        Assert.False(again.HasMessage("zz"));
        Assert.Equal("ccc", again.EntriesOf("bb")[0].ExpectedContentHash);
        Assert.Equal("aa", again.EntriesOf("aa")[0].ExpectedContentHash);
        Assert.Equal(2, again.CountInFolder("Mailgrove/K/INBOX"));
        Assert.Equal(0, again.CountInFolder("Mailgrove/K/Rechnungen"));
    }

    // ---------------------------------------------------------------- .msg → MIME

    private static byte[] MakeMsg(string subject, string text, bool withAttachment, bool withHtml = false)
    {
        var email = new MsgKit.Email(new MsgKit.Sender("max@example.test", "Max Müller"), subject, draft: false)
        {
            BodyText = text,
            SentOn = new DateTime(2026, 3, 12, 10, 0, 0, DateTimeKind.Utc),
        };
        if (withHtml) email.BodyHtml = "<html><body><p>Hallo <b>Welt</b></p></body></html>";
        email.Recipients.AddTo("anna@example.test", "Anna Ärger");
        email.Recipients.AddCc("cc@example.test", "Cc Person");
        if (withAttachment) email.Attachments.Add(new MemoryStream(Enumerable.Range(0, 3000).Select(i => (byte)(i * 7)).ToArray()), "größe.bin");
        using var ms = new MemoryStream();
        email.Save(ms);
        return ms.ToArray();
    }

    [Fact]
    public void Msg_IsConvertedToMime_WithAddresses_Date_Body_AndAttachment()
    {
        var msg = MakeMsg("Grüße MSG", "Hallo aus der MSG, Größe 5", withAttachment: true);
        var sha = Sha(msg);
        var result = MsgToMime.Convert(msg, sha);

        Assert.Equal(MsgToMime.MethodConverted, result.Method);
        var parsed = MimeMessage.Load(new MemoryStream(result.Mime));
        Assert.Equal("Grüße MSG", parsed.Subject);
        Assert.Contains(parsed.From.Mailboxes, m => m.Address == "max@example.test");
        Assert.Contains(parsed.To.Mailboxes, m => m.Address == "anna@example.test");
        Assert.Contains(parsed.Cc.Mailboxes, m => m.Address == "cc@example.test");
        Assert.Equal(new DateTimeOffset(2026, 3, 12, 10, 0, 0, TimeSpan.Zero), parsed.Date.ToUniversalTime());
        Assert.Contains("Hallo aus der MSG", parsed.TextBody);
        var attachment = Assert.Single(parsed.Attachments.OfType<MimePart>());
        Assert.Equal("größe.bin", attachment.FileName);
        Assert.Equal("msg", parsed.Headers["X-Mailgrove-Original-Format"]);
        Assert.Equal("msgreader", parsed.Headers["X-Mailgrove-Conversion"]);
        Assert.False(string.IsNullOrWhiteSpace(parsed.MessageId));
    }

    [Fact]
    public void Msg_Conversion_IsDeterministic_SoALaterRunProducesTheSameBytes()
    {
        var msg = MakeMsg("Stabil", "Text", withAttachment: true, withHtml: true);
        var a = MsgToMime.Convert(msg, Sha(msg));
        var b = MsgToMime.Convert(msg, Sha(msg));
        Assert.Equal(a.Mime, b.Mime);
        var parsed = MimeMessage.Load(new MemoryStream(a.Mime));
        Assert.Contains("Welt", parsed.HtmlBody ?? "");
    }

    [Fact]
    public void Msg_Unreadable_BecomesAWrapperWithTheOriginalAttached_AndThePointerToThePack()
    {
        var garbage = Enumerable.Range(0, 2000).Select(i => (byte)(i * 31)).ToArray();
        var sha = Sha(garbage);
        var result = MsgToMime.Convert(garbage, sha);

        Assert.Equal(MsgToMime.MethodWrapped, result.Method);
        var parsed = MimeMessage.Load(new MemoryStream(result.Mime));
        Assert.Contains("attached to this email", parsed.TextBody);
        var att = Assert.Single(parsed.Attachments.OfType<MimePart>());
        Assert.Equal(sha + ".msg", att.FileName);
        using var ms = new MemoryStream();
        Assert.NotNull(att.Content);
        att.Content.DecodeTo(ms);
        Assert.Equal(garbage, ms.ToArray());                    // the original is not lost on the IMAP side either
        Assert.Equal("wrapper", parsed.Headers["X-Mailgrove-Conversion"]);
    }
}
