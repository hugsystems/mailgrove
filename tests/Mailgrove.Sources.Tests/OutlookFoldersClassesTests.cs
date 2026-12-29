using System.Dynamic;
using System.Runtime.InteropServices;
using Mailgrove.Contracts;
using Mailgrove.Sources.Outlook;
using Xunit;

namespace Mailgrove.Sources.Tests;

/// <summary>U5b: unreadable folders, item classes, Exchange senders / recipients, failing exports.</summary>
public sealed class OutlookFoldersClassesTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "mailgrove-test-" + Guid.NewGuid().ToString("N"));

    public OutlookFoldersClassesTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        try { Directory.Delete(_tmp, true); } catch (IOException) { }
    }

    // ---- classes ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(43)] [InlineData(45)] [InlineData(46)] [InlineData(47)]
    [InlineData(49)] [InlineData(50)] [InlineData(51)] [InlineData(52)]
    [InlineData(53)] [InlineData(54)] [InlineData(55)] [InlineData(56)] [InlineData(57)]
    [InlineData(104)] [InlineData(181)]
    public void IsArchivable_AcceptsEveryMessageClass(int olObjectClass) => Assert.True(OutlookClasses.IsArchivable(olObjectClass));

    [Theory]
    [InlineData(26)] [InlineData(40)] [InlineData(44)] [InlineData(48)] [InlineData(0)] [InlineData(9999)]
    public void IsArchivable_RejectsAppointmentsContactsTasksNotesAndUnknown(int olObjectClass) => Assert.False(OutlookClasses.IsArchivable(olObjectClass));

    [Fact]
    public void NameOf_NamesLeftOutClasses_AndFallsBackToTheNumber()
    {
        Assert.Equal("Appointment", OutlookClasses.NameOf(26));
        Assert.Equal("class 9999", OutlookClasses.NameOf(9999));
    }

    [Fact]
    public async Task LeftOutClasses_AreNamedInANotice()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["Posteingang"] = [new("E1", "S", "a@x.test", [], [], new(2023, 1, 1, 0, 0, 0, TimeSpan.Zero), false, 1, null)];
        fake.LeftOut["Posteingang"] = new() { ["Appointment"] = 3 };
        using var source = new OutlookComMailSource(new AccountSettings { Id = "ol", DisplayName = "o", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\a.pst" }, () => fake, _tmp);

        await source.EnvelopesAsync(null);

        var note = Assert.Single(((ISourceNotes)source).Notes);
        Assert.Contains("Appointment (3)", note);
    }

    // ---- senders ----------------------------------------------------------------------------------

    private const string Dn = "/O=EXCHANGELABS/OU=EXCHANGE ADMINISTRATIVE GROUP (FYDIBOHF23SPDLT)/CN=RECIPIENTS/CN=abc123-anna";

    [Fact]
    public void PickSender_PrefersTheSmtpProperty_ThenTheExchangeUser_ThenTheDn()
    {
        Assert.Equal("anna@x.test", OutlookAddresses.PickSender("EX", Dn, "anna@x.test", "other@x.test"));
        Assert.Equal("anna@x.test", OutlookAddresses.PickSender("EX", Dn, null, "anna@x.test"));
        Assert.Equal("anna@x.test", OutlookAddresses.PickSender("EX", Dn, "  ", "anna@x.test"));
        Assert.Equal(Dn, OutlookAddresses.PickSender("EX", Dn, null, null));
        Assert.Equal(Dn, OutlookAddresses.PickSender("EX", Dn, Dn, ""));             // a DN is never taken for an SMTP address
    }

    [Fact]
    public void PickSender_SmtpSender_KeepsTheAddress_AndIgnoresTheExchangeLookup()
    {
        Assert.Equal("b@y.test", OutlookAddresses.PickSender("SMTP", "b@y.test", null, "zzz@x.test"));
        Assert.Null(OutlookAddresses.PickSender("SMTP", null, null, null));
        Assert.Null(OutlookAddresses.PickSender(null, "", null, null));
    }

    [Fact]
    public void NeedsExchangeLookup_OnlyForExWithoutSmtpProperty()
    {
        Assert.True(OutlookAddresses.NeedsExchangeLookup("EX", null));
        Assert.False(OutlookAddresses.NeedsExchangeLookup("EX", "a@x.test"));
        Assert.False(OutlookAddresses.NeedsExchangeLookup("SMTP", null));
    }

    [Theory]
    [InlineData("Anna", "anna@x.test", "Anna <anna@x.test>")]
    [InlineData("anna@x.test", "anna@x.test", "anna@x.test")]
    [InlineData("Anna", null, "Anna")]
    [InlineData("Anna", Dn, "Anna")]
    [InlineData(null, "anna@x.test", "anna@x.test")]
    public void FormatRecipient_KeepsTheDisplayName_AndAddsTheAddress(string? name, string? smtp, string expected) =>
        Assert.Equal(expected, OutlookAddresses.FormatRecipient(name, smtp));

    // ---- late-bound fakes ---------------------------------------------------------------------------

    /// <summary>A late-bound object: members come from a dictionary; a value that is a Func is evaluated on every read.</summary>
    private sealed class Dyn(Dictionary<string, object?> members) : DynamicObject
    {
        public override bool TryGetMember(GetMemberBinder binder, out object? result)
        {
            if (!members.TryGetValue(binder.Name, out var v)) { result = null; return false; }   // missing member: RuntimeBinderException
            result = v is Func<object?> f ? f() : v;
            return true;
        }

        public override bool TryInvokeMember(InvokeMemberBinder binder, object?[]? args, out object? result)
        {
            if (!members.TryGetValue(binder.Name, out var v)) { result = null; return false; }
            result = v is Func<object?[], object?> f ? f(args ?? []) : v;
            return true;
        }
    }

    private static COMException Unreadable() => new("Der Vorgang ist fehlgeschlagen.", unchecked((int)0x80004005));

    private static Dyn Accessor(Func<string, object?> get) => new(new() { ["GetProperty"] = new Func<object?[], object?>(a => get((string)a[0]!)) });

    [Fact]
    public void ReadSenderAddress_ExchangeSender_UsesPrSenderSmtpAddress()
    {
        object item = new Dyn(new()
        {
            ["SenderEmailType"] = "EX", ["SenderEmailAddress"] = Dn,
            ["PropertyAccessor"] = Accessor(tag => tag.EndsWith("0x5D01001F") ? "anna@x.test" : throw Unreadable()),
        });

        Assert.Equal("anna@x.test", OutlookComSession.ComItemCursorReadSender(item));
    }

    [Fact]
    public void ReadSenderAddress_WithoutProperty_UsesTheExchangeUser()
    {
        var user = new Dyn(new() { ["PrimarySmtpAddress"] = "anna@x.test" });
        var sender = new Dyn(new() { ["GetExchangeUser"] = new Func<object?[], object?>(_ => user) });
        object item = new Dyn(new()
        {
            ["SenderEmailType"] = "EX", ["SenderEmailAddress"] = Dn, ["Sender"] = sender,
            ["PropertyAccessor"] = Accessor(_ => throw Unreadable()),
        });

        Assert.Equal("anna@x.test", OutlookComSession.ComItemCursorReadSender(item));
    }

    [Fact]
    public void ReadSenderAddress_NothingResolves_FallsBackToTheDn_AndNeverThrows()
    {
        object item = new Dyn(new()    // no PropertyAccessor, no Sender at all (a ReportItem)
        {
            ["SenderEmailType"] = "EX", ["SenderEmailAddress"] = Dn,
        });

        Assert.Equal(Dn, OutlookComSession.ComItemCursorReadSender(item));
    }

    [Fact]
    public void ReadSenderAddress_OutlookGone_Propagates()
    {
        object item = new Dyn(new()
        {
            ["SenderEmailType"] = "EX", ["SenderEmailAddress"] = Dn,
            ["PropertyAccessor"] = Accessor(_ => throw new COMException("gone", unchecked((int)0x800706BA))),
        });

        Assert.Throws<COMException>(() => OutlookComSession.ComItemCursorReadSender(item));
    }

    private static Dyn Recipient(string name, int type, string? smtp) => new(new()
    {
        ["Name"] = name, ["Type"] = type,
        ["PropertyAccessor"] = Accessor(tag => smtp is not null && tag.EndsWith("0x39FE001F") ? smtp : throw Unreadable()),
    });

    [Fact]
    public void ReadRecipients_ReadsSmtpAddresses_KeepsDisplayNames_AndSplitsToAndCc()
    {
        var list = new List<object> { Recipient("Anna", 1, "anna@x.test"), Recipient("Ben", 2, null), Recipient("Geheim", 3, "bcc@x.test") };
        object item = new Dyn(new() { ["Recipients"] = list, ["To"] = "Anna", ["CC"] = "Ben" });

        var (to, cc) = OutlookComSession.ComItemCursorReadRecipients(item);

        Assert.Equal(["Anna <anna@x.test>"], to);
        Assert.Equal(["Ben"], cc);                                                   // no SMTP known: the display name stays
    }

    [Fact]
    public void ReadRecipients_WithoutRecipients_FallsBackToTheDisplayNameLists()
    {
        object item = new Dyn(new() { ["To"] = "Anna; Ben", ["CC"] = "Carl" });      // Recipients is missing: late binding throws

        var (to, cc) = OutlookComSession.ComItemCursorReadRecipients(item);

        Assert.Equal(["Anna", "Ben"], to);
        Assert.Equal(["Carl"], cc);
    }

    // ---- Describe: the path the archive run takes (regression for 1.2.4) ----------------------------

    private static Dyn MailItem(Dictionary<string, object?>? extra = null)
    {
        var members = new Dictionary<string, object?>
        {
            ["Class"] = 43, ["EntryID"] = "E1", ["Subject"] = "Angebot", ["SenderName"] = "Anna", ["SenderEmailType"] = "SMTP",
            ["SenderEmailAddress"] = "anna@example.com", ["ReceivedTime"] = new DateTime(2026, 3, 1, 9, 30, 0), ["Size"] = 1234,
            ["Attachments"] = new Dyn(new() { ["Count"] = 1 }),
            ["Recipients"] = new List<object> { Recipient("Ben", 1, "ben@example.com"), Recipient("Carl", 2, "carl@example.com") },
            ["To"] = "Ben", ["CC"] = "Carl",
            ["PropertyAccessor"] = Accessor(tag => tag.EndsWith("0x1035001F") ? "<m1@example.com>" : throw Unreadable()),
        };
        foreach (var (k, v) in extra ?? []) members[k] = v;
        return new Dyn(members);
    }

    /// <summary>
    /// 1.2.4 skipped every item: Describe got the recipients from a call with a dynamic argument, so the result was dynamic and
    /// its tuple names (.To/.Cc) do not exist at run time (RuntimeBinderException, counted as "could not be read").
    /// </summary>
    [Fact]
    public void Describe_reads_a_normal_mail_with_recipients_sender_and_date()
    {
        var info = OutlookComSession.ComItemCursorDescribe(MailItem(), undatedPass: false);

        Assert.Equal("E1", info.EntryId);
        Assert.Equal("Angebot", info.Subject);
        Assert.Equal("Anna <anna@example.com>", info.From);
        Assert.Equal(["Ben <ben@example.com>"], info.To);
        Assert.Equal(["Carl <carl@example.com>"], info.Cc);
        Assert.Equal(new DateTime(2026, 3, 1, 9, 30, 0), info.Received.LocalDateTime);
        Assert.True(info.HasAttachments);
        Assert.Equal(1234, info.Size);
        Assert.Equal("<m1@example.com>", info.MessageId);
    }

    [Fact]
    public void Describe_reads_a_receipt_without_ReceivedTime_and_without_recipients()
    {
        var report = new Dyn(new()
        {
            ["Class"] = 46, ["EntryID"] = "R1", ["Subject"] = "Gelesen: Angebot", ["Size"] = 10,
            ["PropertyAccessor"] = Accessor(tag => tag.EndsWith("0x0E060040") ? new DateTime(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc) : throw Unreadable()),
        });

        var info = OutlookComSession.ComItemCursorDescribe(report, undatedPass: false);

        Assert.Equal("R1", info.EntryId);
        Assert.Empty(info.To);
        Assert.Equal(new DateTimeOffset(2026, 3, 2, 8, 0, 0, TimeSpan.Zero), info.Received.ToUniversalTime());
    }

    [Fact]
    public void The_delete_check_recognises_the_archived_item()
    {
        var item = MailItem();
        var info = OutlookComSession.ComItemCursorDescribe(item, undatedPass: false);

        // Same rule the delete pass uses before it touches anything: must not throw for the very item that was archived.
        OutlookComSession.AssertItemMatchesForTest(item, new OutlookDeleteTarget("E1", info.Received, "Angebot", "<m1@example.com>"));
    }

    // ---- folders ------------------------------------------------------------------------------------

    private static Dyn Folder(string name, string entryId, int itemType, params object[] children) => new(new()
    {
        ["Name"] = name, ["EntryID"] = entryId, ["DefaultItemType"] = itemType, ["Folders"] = children.ToList(),
    });

    [Fact]
    public void Walk_SkipsAnUnreadableFolderWithItsSubtree_CountsIt_AndReadsTheRest()
    {
        var broken = new Dyn(new()
        {
            ["Name"] = "Suchordner", ["EntryID"] = new Func<object?>(() => throw Unreadable()), ["DefaultItemType"] = 0,
            ["Folders"] = new List<object> { Folder("Darunter", "ID-X", 0) },
        });
        var noName = new Dyn(new() { ["Name"] = new Func<object?>(() => throw Unreadable()) });
        var root = new Dyn(new()
        {
            ["Folders"] = new List<object>
            {
                Folder("Posteingang", "ID-1", 0, Folder("Rechnungen", "ID-2", 0), broken),
                noName,
                Folder("Kalender", "ID-3", 1),
                Folder("Archiv", "ID-4", 0),
            },
        });
        var result = new List<OutlookFolderInfo>();
        var unreadable = new List<string>();

        OutlookComSession.Walk(root, "", result, null, false, unreadable);

        Assert.Equal(["Posteingang", "Posteingang/Rechnungen", "Archiv"], result.Select(f => f.Path).ToArray());
        Assert.Equal(["Posteingang/Suchordner", "?"], unreadable);
    }

    [Fact]
    public void Walk_FolderWithoutReadableSubfolders_IsKeptAndNoted()
    {
        var odd = new Dyn(new() { ["Name"] = "Alt", ["EntryID"] = "ID-9", ["DefaultItemType"] = 0, ["Folders"] = new Func<object?>(() => throw Unreadable()) });
        var root = new Dyn(new() { ["Folders"] = new List<object> { odd } });
        var result = new List<OutlookFolderInfo>();
        var unreadable = new List<string>();

        OutlookComSession.Walk(root, "", result, null, false, unreadable);

        Assert.Equal(["Alt"], result.Select(f => f.Path).ToArray());
        Assert.Equal(["Alt"], unreadable);
    }

    [Fact]
    public void Walk_OutlookGone_Propagates()
    {
        var gone = new Dyn(new() { ["Name"] = new Func<object?>(() => throw new COMException("gone", unchecked((int)0x800706BA))) });
        var root = new Dyn(new() { ["Folders"] = new List<object> { gone } });

        Assert.Throws<COMException>(() => OutlookComSession.Walk(root, "", new(), null, false, new()));
    }

    [Fact]
    public async Task UnreadableFolders_AreNamedInANotice_AndTheOtherFoldersAreArchived()
    {
        var fake = new FakeOutlookSession();
        fake.Folders["Posteingang"] = [new("E1", "S", "a@x.test", [], [], new(2023, 1, 1, 0, 0, 0, TimeSpan.Zero), false, 1, null)];
        fake.UnreadableFoldersList.AddRange(["Suchordner", "Alt/Kaputt"]);
        using var source = new OutlookComMailSource(new AccountSettings { Id = "ol", DisplayName = "o", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\a.pst" }, () => fake, _tmp);

        var items = await source.EnvelopesAsync(null);

        Assert.Single(items);
        var note = Assert.Single(((ISourceNotes)source).Notes);
        Assert.Contains("2", note);
        Assert.Contains("Suchordner, Alt/Kaputt", note);
    }

    // ---- export failures ------------------------------------------------------------------------------

    [Fact]
    public async Task ExportFailure_OfOneItem_IsAnItemError_NotSourceUnavailable_AndLeavesNoTempFile()
    {
        var t = new DateTimeOffset(2023, 1, 1, 10, 0, 0, TimeSpan.Zero);
        OutlookItemInfo Item(string id, int day) => new(id, "S", "a@x.test", [], [], t.AddDays(day), false, 1, null);
        var fake = new FakeOutlookSession();
        fake.Folders["F"] = [Item("E1", 0), Item("E2", 1), Item("E3", 2)];
        fake.ExportFails.Add("E2");
        using var source = new OutlookComMailSource(new AccountSettings { Id = "ol", DisplayName = "o", Kind = SourceKind.OutlookStore, OutlookStoreFilePath = @"C:\a.pst" }, () => fake, _tmp);

        var exported = new List<string>();
        var failed = new List<string>();
        await foreach (var m in source.EnumerateAsync(null, new SourceFilter(), CancellationToken.None))
        {
            try
            {
                await using var s = await m.OpenContent(CancellationToken.None);
                exported.Add(m.Envelope.SourceItemId);
            }
            catch (Exception ex)
            {
                Assert.IsNotType<SourceUnavailableException>(ex);   // the engine quarantines everything else per item
                failed.Add(m.Envelope.SourceItemId);
            }
        }

        Assert.Equal(["E1", "E3"], exported);                        // the enumeration went on after the failure
        Assert.Equal(["E2"], failed);
        Assert.Empty(Directory.GetFiles(_tmp, "*.msg"));              // the half-written file of E2 is gone
    }
}
