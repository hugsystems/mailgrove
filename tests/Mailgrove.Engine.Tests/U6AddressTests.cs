using Mailgrove.Composition;
using Mailgrove.Contracts;

namespace Mailgrove.Engine.Tests;

/// <summary>U6: the address of an import is proposed from the mails, can have several addresses, and can be changed afterwards.</summary>
public class U6AddressTests
{
    private static AddressEvidence Evidence(Dictionary<string, int>? sent = null, int sentItems = 0, Dictionary<string, int>? received = null, int receivedItems = 0) =>
        new(sent ?? [], sentItems, received ?? [], receivedItems);

    // ---------------------------------------------------------------- detection

    [Fact]
    public void The_sender_of_the_Sent_folder_wins_over_the_recipients_of_the_received_mails()
    {
        var evidence = Evidence(
            sent: new() { ["alex.meyer@example.com"] = 120 }, sentItems: 120,
            received: new() { ["alex.meyer@example.com"] = 40, ["team@example.com"] = 90 }, receivedItems: 100);

        Assert.Equal(["alex.meyer@example.com"], AddressDetection.Propose(evidence));
    }

    [Fact]
    public void Two_aliases_in_the_Sent_folder_are_both_proposed_and_a_one_off_sender_is_not()
    {
        var evidence = Evidence(sent: new() { ["alex.meyer@example.com"] = 60, ["a.meyer@example.org"] = 35, ["forwarder@example.net"] = 2 }, sentItems: 97);

        Assert.Equal(["alex.meyer@example.com", "a.meyer@example.org"], AddressDetection.Propose(evidence));
    }

    [Fact]
    public void Without_a_Sent_folder_the_recipient_in_most_received_mails_wins()
    {
        var evidence = Evidence(received: new()
        {
            ["alex.meyer@example.com"] = 85, ["list@example.com"] = 31, ["someone@example.com"] = 4, ["cc1@example.com"] = 2,
        }, receivedItems: 100);

        // the list address is in 31 % of the mails, but far fewer than the owner's: not an alias
        Assert.Equal(["alex.meyer@example.com"], AddressDetection.Propose(evidence));
    }

    [Fact]
    public void Without_a_Sent_folder_a_second_address_in_many_mails_is_an_alias()
    {
        var evidence = Evidence(received: new() { ["alex.meyer@example.com"] = 60, ["a.meyer@example.org"] = 38 }, receivedItems: 100);

        Assert.Equal(["alex.meyer@example.com", "a.meyer@example.org"], AddressDetection.Propose(evidence));
    }

    [Fact]
    public void Nothing_clear_means_no_proposal()
    {
        Assert.Empty(AddressDetection.Propose(null));
        Assert.Empty(AddressDetection.Propose(Evidence()));
        // every recipient is in a few mails only
        var spread = Enumerable.Range(1, 40).ToDictionary(i => $"p{i}@example.com", _ => 2);
        Assert.Empty(AddressDetection.Propose(Evidence(received: spread, receivedItems: 80)));
    }

    [Fact]
    public void An_address_of_an_existing_account_or_import_comes_first()
    {
        var evidence = Evidence(sent: new() { ["alex.meyer@example.com"] = 60, ["a.meyer@example.org"] = 35 }, sentItems: 95);

        var proposed = AddressDetection.Propose(evidence, ["A.Meyer@Example.org "]);

        Assert.Equal(["a.meyer@example.org", "alex.meyer@example.com"], proposed);
    }

    [Theory]
    [InlineData("/O=EXAMPLE/OU=FIRST ADMINISTRATIVE GROUP/CN=RECIPIENTS/CN=ALEX")]
    [InlineData("noreply@example.com")]
    [InlineData("no-reply@example.com")]
    [InlineData("MAILER-DAEMON@example.com")]
    [InlineData("project-request@example.com")]
    [InlineData("not an address")]
    [InlineData("")]
    public void Exchange_DNs_noreply_and_list_addresses_are_ignored(string raw)
    {
        Assert.Null(AddressDetection.Clean(raw));
        Assert.Empty(AddressDetection.Propose(Evidence(sent: new() { [raw] = 50 }, sentItems: 50)));
    }

    [Fact]
    public void Addresses_are_normalized_and_counted_together()
    {
        var evidence = Evidence(sent: new() { ["Alex.Meyer@Example.com"] = 30, ["<alex.meyer@example.com>"] = 20, ["smtp:alex.meyer@example.com"] = 10 }, sentItems: 60);

        Assert.Equal(["alex.meyer@example.com"], AddressDetection.Propose(evidence));
    }

    [Fact]
    public void At_most_three_addresses_are_proposed()
    {
        var sent = Enumerable.Range(1, 5).ToDictionary(i => $"a{i}@example.com", i => 100 - i);
        Assert.Equal(3, AddressDetection.Propose(Evidence(sent: sent, sentItems: 500)).Count);
    }

    // ---------------------------------------------------------------- several addresses, change afterwards

    private static string Pst(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), "u6-" + Guid.NewGuid().ToString("N") + "-" + name);
        File.WriteAllText(path, "x");
        return path;
    }

    [Fact]
    public void An_import_can_belong_to_several_addresses_and_every_one_gets_a_mapping()
    {
        var file = Pst("old.pst");
        try
        {
            var s = ConfigurationEdits.AddImport(new AppSettings(), file, "Alex.Meyer@example.com, a.meyer@example.org").Settings;
            var entry = Assert.Single(s.Imports);

            Assert.Equal(["alex.meyer@example.com", "a.meyer@example.org"], entry.AllAddresses);
            var maps = AddressGroups.Mappings(s, "Other sources").Where(m => m.AccountId == entry.Id).Select(m => m.GroupId).ToList();
            Assert.Equal(["addr:alex.meyer@example.com", "addr:a.meyer@example.org"], maps);
            Assert.Equal(["a.meyer@example.org", "alex.meyer@example.com"], AddressGroups.KnownAddresses(s));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void An_import_without_an_address_goes_to_other_sources_and_a_bad_address_is_refused()
    {
        var file = Pst("none.pst");
        try
        {
            var s = ConfigurationEdits.AddImport(new AppSettings(), file, null).Settings;
            Assert.Equal(AddressGroups.OtherId, Assert.Single(AddressGroups.Mappings(s, "Other sources")).GroupId);
            Assert.Throws<ConfigurationException>(() => ConfigurationEdits.AddImport(s, file, "alex@example.com, not-an-address"));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void The_address_of_an_import_can_be_changed_added_and_cleared_afterwards()
    {
        var file = Pst("later.pst");
        try
        {
            var s = ConfigurationEdits.AddImport(new AppSettings(), file, "alex.meyer@example.com").Settings;
            var id = s.Imports[0].Id;

            s = ConfigurationEdits.SetImportAddress(s, id, "a.meyer@example.org").Settings;
            Assert.Equal(["a.meyer@example.org"], s.Imports[0].AllAddresses);

            s = ConfigurationEdits.SetImportAddress(s, id, "a.meyer@example.org;alex.meyer@example.com").Settings;
            Assert.Equal(["a.meyer@example.org", "alex.meyer@example.com"], s.Imports[0].AllAddresses);

            s = ConfigurationEdits.SetImportAddress(s, id, null).Settings;
            Assert.Empty(s.Imports[0].AllAddresses);
            Assert.Equal(AddressGroups.OtherId, Assert.Single(AddressGroups.Mappings(s, "Other sources")).GroupId);

            Assert.Throws<ConfigurationException>(() => ConfigurationEdits.SetImportAddress(s, "unknown", "a@example.com"));
            Assert.Throws<ConfigurationException>(() => ConfigurationEdits.SetImportAddress(s, id, "nonsense"));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Several_addresses_survive_the_settings_file()
    {
        var file = Pst("save.pst");
        var settingsFile = Path.Combine(Path.GetTempPath(), "u6-settings-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var s = ConfigurationEdits.AddImport(new AppSettings(), file, "alex.meyer@example.com,a.meyer@example.org").Settings;
            var service = new SettingsService(settingsFile);
            service.Save(s);

            var back = service.Load();

            Assert.Equal(["alex.meyer@example.com", "a.meyer@example.org"], back.Imports[0].AllAddresses);
            Assert.DoesNotContain("allAddresses", File.ReadAllText(settingsFile));   // computed, not stored
        }
        finally { File.Delete(file); File.Delete(settingsFile); }
    }
}
