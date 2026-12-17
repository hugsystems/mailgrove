using Mailgrove.Contracts;
using Mailgrove.Sources.Outlook;
using Xunit;
using Xunit.Abstractions;

namespace Mailgrove.Outlook.LiveTests;

/// <summary>
/// Sources v2 against the real classic Outlook. Writes only into the test PST; of every other store only metadata
/// (kind, display name, file path, account address, type) is read, never folder contents or mail.
/// </summary>
[Collection("Outlook")]
public sealed class SourcesV2LiveTests(StoreFixture fx, ITestOutputHelper output)
{
    private static TestMail Mail(string subject, DateTime received) =>
        new(subject, "Synthetischer Testtext", "Jürgen Müller", "juergen.mueller@example.test", "erika.mustermann@example.test", received);

    private static async Task<List<string>> Subjects(IMailSource source, SourceCursor? cursor, string folder)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var list = new List<string>();
        await foreach (var m in source.EnumerateAsync(cursor, new SourceFilter(), cts.Token))
            if (m.Envelope.FolderPath == folder) list.Add(m.Envelope.Subject);
        return list;
    }

    [LiveFact]
    public void V1_ListStores_ShowsEveryStoreWithTypeAndAccount()
    {
        var stores = ClassicOutlook.ListStores();
        foreach (var s in stores)
            output.WriteLine($"Store: typ={s.Type}, name='{s.DisplayName}', datei={s.FilePath ?? "-"}, konto={(s.Account is null ? "-" : s.Account.EmailAddress + "/" + s.Account.Type)}, löschen={s.CanDeleteFromStore}");

        var test = Assert.Single(stores, s => s.StoreId == fx.Store!.StoreId);
        Assert.Equal(OutlookStoreType.Pst, test.Type);
        Assert.True(test.CanDeleteFromStore);
        Assert.All(stores.Where(s => s.FilePath is null), s => Assert.False(s.CanDeleteFromStore));   // OST/Exchange: locked
    }

    [LiveFact]
    public async Task V2_RunningPst_ByStoreId_SecondRunIsEmpty_NewMailAppearsOnce()
    {
        var account = new AccountSettings { Id = "live-id", DisplayName = "Live", Kind = SourceKind.OutlookStore, OutlookStoreId = fx.Store!.StoreId };
        fx.Store.AddMail("Laufend", Mail("Laufend 1", fx.Now.AddDays(-20)));
        fx.Store.AddMail("Laufend", Mail("Laufend 2", fx.Now.AddDays(-19)));

        SourceCursor cursor;
        using (var run1 = new OutlookComMailSource(account))
        {
            Assert.Equal(["Laufend 1", "Laufend 2"], await Subjects(run1, null, "Laufend"));
            cursor = run1.CurrentCursor;
        }
        using (var run2 = new OutlookComMailSource(account))
        {
            Assert.Empty(await Subjects(run2, cursor, "Laufend"));                 // immediately again: no duplicates
            cursor = run2.CurrentCursor;
        }
        fx.Store.AddMail("Laufend", Mail("Laufend 3", fx.Now.AddDays(-18)));       // "new POP3 mail"
        using (var run3 = new OutlookComMailSource(account))
        {
            Assert.Equal(["Laufend 3"], await Subjects(run3, cursor, "Laufend"));
            cursor = run3.CurrentCursor;
        }
        using (var run4 = new OutlookComMailSource(account))
            Assert.Empty(await Subjects(run4, cursor, "Laufend"));
    }

    [LiveFact]
    public void V3_UnknownStoreId_WithoutPath_Fails_AndWrongPathForRightId_Fails()
    {
        using var session = new OutlookComSession();
        Assert.Throws<InvalidOperationException>(() => session.OpenStore(null, null, false, "00000000DEADBEEF"));
        var other = Path.Combine(LiveGate.ScratchDir, "ganz-andere.pst");
        var ex = Assert.Throws<InvalidOperationException>(() => session.OpenStore(other, null, false, fx.Store!.StoreId));
        Assert.Contains("two different", ex.Message);
        var ok = session.OpenStore(fx.Store!.FilePath, null, false, fx.Store.StoreId);
        Assert.Equal(OutlookStoreType.Pst, ok.Type);
    }

    [LiveFact]
    public async Task V4_DeleteInNonPstStore_IsLocked_WithoutTouchingAnything()
    {
        var nonPst = ClassicOutlook.ListStores().FirstOrDefault(s => s.Type != OutlookStoreType.Pst);
        if (nonPst is null) { output.WriteLine("Kein OST/Exchange-Store im Profil: nichts zu prüfen."); return; }
        var account = new AccountSettings { Id = "x", DisplayName = "x", Kind = SourceKind.OutlookStore, OutlookStoreId = nonPst.StoreId };
        using var source = new OutlookComMailSource(account);
        var env = new MessageEnvelope { AccountId = "x", FolderPath = "F", Source = SourceKind.OutlookStore, SourceItemId = "00000000", Format = MessageFormat.Msg };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => source.DeleteAsync([env], true, CancellationToken.None));

        output.WriteLine("Sperre: " + ex.Message);
        Assert.Contains("Deleting works only for PST files and direct IMAP accounts", ex.Message);
    }

    [LiveFact]
    public async Task V5_Discovery_ListsAccountsWithImapServerData_NoPassword()
    {
        var found = await new OutlookAccountDiscovery().DiscoverAsync(CancellationToken.None);
        foreach (var d in found)
            output.WriteLine($"Konto {d.EmailAddress}: {d.Type}, Store={d.Store?.Type.ToString() ?? "-"}, IMAP={(d.Imap is null ? "-" : $"{d.Imap.Host}:{d.Imap.Port} SSL={d.Imap.Ssl}")}, Vorschlag: {d.Suggestion?.Text}");
        Assert.All(found.Where(d => d.Type == OutlookAccountType.Imap && d.Imap is not null), d =>
        {
            Assert.False(string.IsNullOrWhiteSpace(d.Imap!.Host));
            Assert.Equal(SourceKind.Imap, d.Suggestion!.Kind);
            Assert.True(d.Suggestion.NeedsPassword);
        });
    }
}
