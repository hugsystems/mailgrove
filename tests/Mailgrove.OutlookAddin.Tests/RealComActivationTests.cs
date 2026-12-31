using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Mailgrove.Links;
using Mailgrove.OutlookAddin;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    /// <summary>
    /// Registers the add-in for real below HKCU\Software\Classes (CLSID + ProgID only, never the Office\Outlook\Addins key),
    /// activates it through COM, and removes everything again in a finally block.
    /// </summary>
    [Collection(ProcessWideCollection.Name), RestoresLanguage]
    public class RealComActivationTests
    {
        internal static bool AnyKeyLeft()
        {
            using (var a = Registry.CurrentUser.OpenSubKey(@"Software\Classes\CLSID\" + AddinIds.ClsidBraced))
            using (var w = Registry.CurrentUser.OpenSubKey(@"Software\Classes\WOW6432Node\CLSID\" + AddinIds.ClsidBraced))
            using (var b = Registry.CurrentUser.OpenSubKey(@"Software\Classes\" + AppIdentity.AddinProgId))
            using (var c = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Office\Outlook\Addins\" + AppIdentity.AddinProgId))
            using (var d = Registry.ClassesRoot.OpenSubKey("CLSID\\" + AddinIds.ClsidBraced))
            using (var e = Registry.ClassesRoot.OpenSubKey(AppIdentity.AddinProgId))
                return a != null || w != null || b != null || c != null || d != null || e != null;
        }

        /// <summary>Skips (instead of failing) on a PC where the add-in is really installed: the test must neither overwrite nor remove a real installation.</summary>
        public sealed class NoRealInstallationFactAttribute : FactAttribute
        {
            public NoRealInstallationFactAttribute()
            {
                // Real COM activation through the registry depends on the machine: it fails on GitHub-hosted runners (class factory not found),
                // so CI skips it. It runs on developer PCs.
                if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
                    Skip = "Real COM activation is not available on GitHub-hosted runners; run it on a developer PC.";
                else if (AnyKeyLeft())
                    Skip = "Add-in ist auf diesem PC echt registriert; der Test überschreibt oder entfernt keine echte Installation ('Register.exe uninstall' für diesen Test).";
            }
        }

        [NoRealInstallationFact]
        public void Registered_addin_can_be_activated_via_progid_and_returns_ribbon_xml()
        {
            if (AnyKeyLeft())
                throw new InvalidOperationException("Add-in is already registered on this PC; refusing to overwrite/remove a real installation. Run 'Register.exe uninstall' first.");

            using (var software = AddinRegistration.OpenUserSoftware64())
            {
                var reg = new AddinRegistration(software);
                try
                {
                    reg.Install(typeof(Connect).Assembly.Location, writeOutlookKey: false);

                    var type = Type.GetTypeFromProgID(AppIdentity.AddinProgId, throwOnError: true)!;
                    Assert.Equal(new Guid(AddinIds.Clsid), type.GUID);
                    var obj = Activator.CreateInstance(type)!;
                    try
                    {
                        Array custom = new object[0];
                        var ext = (IDTExtensibility2)obj;
                        ext.OnConnection(new object(), ext_ConnectMode.ext_cm_AfterStartup, new object(), ref custom);
                        var xml = ((IRibbonExtensibility)obj).GetCustomUI(RibbonXml.ExplorerRibbonId);
                        Assert.NotNull(xml);
                        Assert.Contains("TabMail", xml);
                        Assert.Contains(AddinTexts.ToggleLabel, xml);
                        ext.OnDisconnection(ext_DisconnectMode.ext_dm_HostShutdown, ref custom);
                    }
                    finally { if (Marshal.IsComObject(obj)) Marshal.FinalReleaseComObject(obj); }
                }
                finally
                {
                    reg.Uninstall();
                }
                Assert.False(AnyKeyLeft(), "registry keys left behind");
            }
        }
    }
}
