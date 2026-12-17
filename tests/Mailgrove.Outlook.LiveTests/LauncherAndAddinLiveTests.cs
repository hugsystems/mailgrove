using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Mailgrove.Sources.Launcher;
using Mailgrove.Sources.Outlook;
using Xunit;
using Xunit.Abstractions;

namespace Mailgrove.Outlook.LiveTests;

/// <summary>Step C: "open in Outlook" (launcher) and the COM add-in, with the real classic Outlook.</summary>
[Collection("Outlook")]
public sealed class LauncherAndAddinLiveTests(StoreFixture fx, ITestOutputHelper output)
{
    private const int OlDiscard = 1;
    private const string AddinProgId = "Mailgrove.OutlookAddin";
    private const string AddinClsid = "{E9F6F679-47B0-42F8-AAE3-866D616B1E87}";

    // ---- COM probe (own STA thread). Reads/closes ONLY the inspector that shows our unique test subject. ---------------

    private sealed class Probe : IDisposable
    {
        private readonly StaThread _sta = new("LiveTests.Probe") { DefaultTimeout = TimeSpan.FromSeconds(60) };
        private dynamic? _app;

        public Probe() => _sta.Invoke(() =>
        {
            var type = Type.GetTypeFromProgID("Outlook.Application")!;
            _app = Activator.CreateInstance(type);
        });

        public int InspectorCount() => _sta.Invoke(() =>
        {
            dynamic inspectors = _app!.Inspectors;
            try { return (int)inspectors.Count; }
            finally { TestStore.Release(inspectors); }
        });

        /// <summary>True when the active inspector shows a mail with exactly this subject. Nothing else is read or logged.</summary>
        public bool ActiveInspectorShows(string subject) => _sta.Invoke(() =>
        {
            dynamic? insp = _app!.ActiveInspector();
            if (insp is null) return false;
            try
            {
                dynamic item = insp.CurrentItem;
                try { return string.Equals((string?)item.Subject, subject, StringComparison.Ordinal); }
                finally { TestStore.Release(item); }
            }
            finally { TestStore.Release(insp); }
        });

        /// <summary>Closes (olDiscard) the active inspector if, and only if, it shows our subject.</summary>
        public bool CloseActiveInspectorIf(string subject) => _sta.Invoke(() =>
        {
            dynamic? insp = _app!.ActiveInspector();
            if (insp is null) return false;
            try
            {
                string? s;
                dynamic item = insp.CurrentItem;
                try { s = (string?)item.Subject; }
                finally { TestStore.Release(item); }
                if (!string.Equals(s, subject, StringComparison.Ordinal)) return false;
                insp.Close(OlDiscard);
                return true;
            }
            finally { TestStore.Release(insp); }
        });

        public bool WaitForActive(string subject, TimeSpan timeout)
        {
            var end = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < end)
            {
                if (ActiveInspectorShows(subject)) return true;
                Thread.Sleep(500);
            }
            return false;
        }

        /// <summary>The add-in registered under the ProgID, or null when Outlook does not know it (looked up by exactly that name).</summary>
        public (bool Known, bool Connected, bool? ConnectAfterSet, bool? ObjectIsNull) ProbeAddin(bool tryConnect) => _sta.Invoke(() =>
        {
            dynamic addins = _app!.COMAddIns;
            try
            {
                dynamic? one = null;
                try { one = addins.Item(AddinProgId); }
                catch (System.Runtime.InteropServices.COMException) { return (false, false, (bool?)null, (bool?)null); }
                try
                {
                    var connected = (bool)one.Connect;
                    bool? after = null;
                    if (tryConnect)
                    {
                        try { one.Connect = true; after = (bool)one.Connect; }
                        catch (System.Runtime.InteropServices.COMException) { after = false; }
                    }
                    object? exposed = null;
                    try { exposed = one.Object; } catch (System.Runtime.InteropServices.COMException) { }
                    var isNull = exposed is null;
                    TestStore.Release(exposed);
                    return (true, connected, after, (bool?)isNull);
                }
                finally { TestStore.Release(one); }
            }
            finally { TestStore.Release(addins); }
        });

        public void DisconnectAddin() => _sta.Invoke(() =>
        {
            dynamic addins = _app!.COMAddIns;
            try
            {
                try
                {
                    dynamic one = addins.Item(AddinProgId);
                    try { one.Connect = false; }
                    finally { TestStore.Release(one); }
                }
                catch (System.Runtime.InteropServices.COMException) { /* unknown to Outlook: nothing to disconnect */ }
            }
            finally { TestStore.Release(addins); }
        });

        public void Dispose()
        {
            try { _sta.Invoke(() => { TestStore.Release(_app); _app = null; }); } catch { }
            _sta.Dispose();
        }
    }

    // ---- C1: "Open in Outlook" ----------------------------------------------------------------------------------

    [LiveFact]
    public async Task C1_OutlookLauncher_OpensMsgViaCom_AndEmlViaOutlookExe_AsInspectorWindows()
    {
        var token = Guid.NewGuid().ToString("N")[..8];
        var msgSubject = $"MT-LIVE-{token} Öffnen-Test MSG Größe";
        var emlSubject = $"MT-LIVE-{token} Öffnen-Test EML Größe";

        // .msg: exported from a synthetic mail of the test PST (what the archive holds for an Outlook source).
        fx.Store!.AddMail("Öffnen", new TestMail(msgSubject, "Synthetischer Text mit Umlauten: äöüß.", "Jürgen Müller", "juergen.mueller@example.test",
            "erika.mustermann@example.test", fx.Now.AddDays(-5), "offen-ä.txt", "Anhang"));
        byte[] msgBytes;
        using (var session = new OutlookComSession())
        {
            var store = session.OpenStore(fx.Store.FilePath, null);
            var folder = session.GetMailFolders(store).Single(f => f.Path == "Öffnen");
            string entryId;
            using (var cursor = session.GetItems(store, folder, null, null)) entryId = cursor.Next()!.EntryId;
            var tmp = Path.Combine(LiveGate.ScratchDir, "export-open.msg");
            session.ExportMsg(store, entryId, tmp);
            msgBytes = File.ReadAllBytes(tmp);
            File.Delete(tmp);
        }

        // .eml: plain RFC 5322 with an RFC 2047 encoded subject.
        var encodedSubject = "=?utf-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(emlSubject)) + "?=";
        var emlBytes = Encoding.ASCII.GetBytes(
            $"From: Erika Mustermann <erika.mustermann@example.test>\r\nTo: max@example.test\r\nSubject: {encodedSubject}\r\n" +
            "Date: Mon, 14 Dec 2026 10:00:00 +0100\r\nMessage-ID: <" + token + "@example.test>\r\nMIME-Version: 1.0\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n" +
            Convert.ToBase64String(Encoding.UTF8.GetBytes("Synthetischer Text mit Umlauten: äöüß.")) + "\r\n");

        string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
        var archive = new Dictionary<string, byte[]> { [Sha(msgBytes)] = msgBytes, [Sha(emlBytes)] = emlBytes };
        var launcher = new OutlookLauncher((sha, _) => Task.FromResult<Stream>(new MemoryStream(archive[sha])));
        Assert.True(launcher.IsClassicOutlookAvailable);

        using var probe = new Probe();
        var before = probe.InspectorCount();
        try
        {
            await launcher.OpenAsync(Sha(msgBytes), CancellationToken.None);
            Assert.True(probe.WaitForActive(msgSubject, TimeSpan.FromSeconds(30)), ".msg: kein Inspector-Fenster mit dem Betreff erschienen");
            output.WriteLine($".msg geöffnet: Inspectors {before} -> {probe.InspectorCount()}");
            Assert.True(probe.InspectorCount() > before);
            Assert.True(probe.CloseActiveInspectorIf(msgSubject));

            var afterMsg = probe.InspectorCount();
            await launcher.OpenAsync(Sha(emlBytes), CancellationToken.None);
            Assert.True(probe.WaitForActive(emlSubject, TimeSpan.FromSeconds(45)), ".eml: kein Inspector-Fenster mit dem Betreff erschienen");
            output.WriteLine($".eml geöffnet: Inspectors {afterMsg} -> {probe.InspectorCount()}");
            Assert.True(probe.InspectorCount() > afterMsg);
            Assert.True(probe.CloseActiveInspectorIf(emlSubject));
            Assert.Equal(before, probe.InspectorCount());
        }
        finally
        {
            // Never leave our windows open, whatever failed above.
            probe.CloseActiveInspectorIf(msgSubject);
            probe.CloseActiveInspectorIf(emlSubject);
            MailTempFiles.Shared.DeleteTracked();   // unpacked copies of the mails in %TEMP%\Mailgrove\open
        }
    }

    // ---- C2: add-in (register, ask Outlook, unregister, prove the registry is clean) -------------------------------

    private static readonly string[] RegistryKeys =
    [
        $@"HKCU\Software\Classes\CLSID\{AddinClsid}",
        $@"HKCU\Software\Classes\WOW6432Node\CLSID\{AddinClsid}",
        $@"HKCU\Software\Classes\{AddinProgId}",
        $@"HKCU\Software\Microsoft\Office\Outlook\Addins\{AddinProgId}",
        @"HKCU\Software\Classes\mailgrove",
    ];

    private static List<string> RemainingKeys() =>
        RegistryKeys.Where(k => AgentRunner.Run("reg.exe", ["query", k], null, TimeSpan.FromSeconds(20)).Code == 0).ToList();

    [LiveFact]
    public void C2_Addin_RegisterForOutlook_ProbeWithoutRestart_AndRemoveEverything()
    {
        // Start clean: otherwise this test would overwrite a real installation. (The protocol key is not ours to judge.)
        Assert.Empty(RemainingKeys().Where(k => !k.EndsWith(@"\mailgrove", StringComparison.Ordinal)));

        var outDir = Path.Combine(LiveGate.ScratchDir, "addin-bin");
        var csproj = Path.Combine(AgentRunner.RepoRoot, "src", "Mailgrove.OutlookAddin", "Register", "Mailgrove.OutlookAddin.Register.csproj");
        var build = AgentRunner.Run("dotnet", ["build", csproj, "-c", "Release", "-o", outDir, "-nologo", "-v", "q"], null, TimeSpan.FromMinutes(5));
        Assert.True(build.Code == 0, "Add-in-Build fehlgeschlagen:\n" + build.Out + build.Err);
        var register = Path.Combine(outDir, "Mailgrove.OutlookAddin.Register.exe");
        var dll = Path.Combine(outDir, "Mailgrove.OutlookAddin.dll");
        Assert.True(File.Exists(register) && File.Exists(dll));

        using var probe = new Probe();
        try
        {
            var status0 = AgentRunner.Run(register, ["status"], null, TimeSpan.FromSeconds(30));
            output.WriteLine("status (vorher): " + status0.Out.Trim().ReplaceLineEndings(" | "));

            // Without --app: the link protocol is NOT registered here (only the add-in). The Outlook key is needed so that Outlook can see it.
            var install = AgentRunner.Run(register, ["install", "--dll", dll], null, TimeSpan.FromSeconds(30));
            output.WriteLine($"install: Exit {install.Code} {install.Out.Trim().ReplaceLineEndings(" | ")} {install.Err.Trim()}");
            Assert.Equal(0, install.Code);

            var (known, connected, afterSet, objectIsNull) = probe.ProbeAddin(tryConnect: true);
            output.WriteLine($"Outlook kennt das Add-in ohne Neustart: {known}; Connect vorher: {connected}; nach Connect=true: {afterSet}; COMAddIn.Object ist null: {objectIsNull} (null = Ribbon-Callbacks von außen nicht ansprechbar)");
            // Outlook builds its COMAddIns list at startup; a key written while it runs is normally not picked up.
            if (known && afterSet == true)
                output.WriteLine("Add-in wurde ohne Neustart geladen (Connect=true).");
            else
                output.WriteLine("Laden ohne Neustart nicht möglich: Das Add-in muss vom Nutzer per Outlook-Neustart geprüft werden (Anleitung in docs/outlook-live-test.md).");
        }
        finally
        {
            try { probe.DisconnectAddin(); } catch (Exception ex) { output.WriteLine("Connect=false: " + ex.Message); }
            // Without --with-protocol: this test never registered the link protocol (another session may have done so for the app).
            var uninstall = AgentRunner.Run(register, ["uninstall"], null, TimeSpan.FromSeconds(30));
            output.WriteLine($"uninstall: Exit {uninstall.Code} {uninstall.Out.Trim().ReplaceLineEndings(" | ")}");
        }

        var left = RemainingKeys();
        foreach (var k in RegistryKeys) output.WriteLine($"reg query {k}: {(left.Contains(k) ? "VORHANDEN" : "nicht gefunden")}");
        // The protocol key is informational only (never written by this test).
        Assert.Empty(left.Where(k => !k.EndsWith(@"\mailgrove", StringComparison.Ordinal)));
        try { Directory.Delete(outDir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
