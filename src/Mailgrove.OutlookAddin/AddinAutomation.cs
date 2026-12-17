using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Mailgrove.Links;
using Mailgrove.OutlookAddin.Pane;

namespace Mailgrove.OutlookAddin
{
    /// <summary>
    /// Test hook: what <c>COMAddIn.Object</c> returns (<c>Application.COMAddIns.Item("Mailgrove.OutlookAddin").Object</c>), so that a
    /// script can open the pane, search and open a hit without clicking. Everything except <see cref="Version"/> is switched off
    /// unless the file <c>%LOCALAPPDATA%\Mailgrove\addin-testhook.enabled</c> exists (checked on every call), so no other
    /// program can drive the add-in by default. Nothing here writes to a mailbox: it opens panes and archived mails read-only.
    /// </summary>
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class AddinAutomation
    {
        private readonly Func<CtpPaneService?> _panes;
        private readonly Func<bool> _enabled;
        private readonly IAddinLog _log;
        private readonly Func<Func<string>, string> _onUiThread;

        /// <param name="onUiThread">
        /// Runs the work on Outlook's UI thread. A call from another process is served on an RPC worker thread (this object is
        /// free-threaded), and windows or Outlook objects must not be touched there: a window created on such a thread never
        /// gets a message loop. Null = run directly (tests).
        /// </param>
        internal AddinAutomation(Func<CtpPaneService?> panes, Func<bool> enabled, IAddinLog log, Func<Func<string>, string>? onUiThread = null)
        {
            _panes = panes; _enabled = enabled; _log = log; _onUiThread = onUiThread ?? (f => f());
        }

        public static string FlagFilePath
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppIdentity.DataFolderName, "addin-testhook.enabled");
            }
        }

        /// <summary>The switch (replaceable in tests): the flag file exists.</summary>
        internal static Func<bool> Gate = () => File.Exists(FlagFilePath);

        internal static bool TestHookEnabled() { return Gate(); }

        /// <summary>Which assembly is loaded (name, version, path). Always available.</summary>
        public string Version()
        {
            var a = typeof(AddinAutomation).Assembly;
            return a.GetName().Version + " | " + a.Location;
        }

        /// <summary>Opens the pane in the active Explorer window and searches <paramref name="query"/> ("ok" or a reason).</summary>
        public string OpenPane(string query)
        {
            return Run("OpenPane", () =>
            {
                var panes = Panes();
                var docked = panes.HasFactory;
                return panes.ShowPane(string.IsNullOrWhiteSpace(query) ? null : query) ? (docked ? "ok" : "ok (search window: Outlook did not provide the pane factory)") : "error: pane could not be opened";
            });
        }

        /// <summary>Status|hits|total|query|text of the status line of the pane in the active window.</summary>
        public string PaneStatus()
        {
            return Run("PaneStatus", () =>
            {
                var view = View();
                if (view == null) return "error: no pane";
                var s = view.ShownState;   // what is displayed, not what the model already holds
                return s.Status + "|" + view.HitCount + "|" + s.Total + "|" + view.SearchText + "|" + (view.HitCount == 0 ? view.EmptyText : view.StatusText);
            });
        }

        public string HitSubject(int index)
        {
            return Run("HitSubject", () =>
            {
                var view = View();
                if (view == null) return "error: no pane";
                return index >= 0 && index < view.HitCount ? view.Hits[index].Subject : "error: index out of range";
            });
        }

        /// <summary>Opens hit <paramref name="index"/> like a double click (extracts, then OpenSharedItem + Display). Asynchronous: "started".</summary>
        public string OpenHit(int index)
        {
            return Run("OpenHit", () =>
            {
                var view = View();
                if (view == null) return "error: no pane";
                if (index < 0 || index >= view.HitCount) return "error: index out of range";
                view.OpenHit(index);
                return "started";
            });
        }

        /// <summary>"Show in Mailgrove" for hit <paramref name="index"/>: hands the search (and Message-ID) to the app through the link. "started".</summary>
        public string ShowInApp(int index)
        {
            return Run("ShowInApp", () =>
            {
                var view = View();
                if (view == null) return "error: no pane";
                if (index < 0 || index >= view.HitCount) return "error: index out of range";
                view.ShowHitInApp(index);
                return "started";
            });
        }

        /// <summary>Closes the search window again (only the fallback window; a docked pane stays).</summary>
        public string CloseWindow()
        {
            return Run("CloseWindow", () => { Panes().CloseWindow(); return "ok"; });
        }

        private CtpPaneService Panes()
        {
            var p = _panes();
            if (p == null) throw new InvalidOperationException("The pane component has not been created yet (use the ribbon button or OpenPane first).");
            return p;
        }

        private SearchPaneView? View() { return Panes().CurrentView; }

        private string Run(string name, Func<string> action)
        {
            if (!_enabled()) return "disabled";
            try { return _onUiThread(action); }
            catch (Exception ex)
            {
                try { _log.Error("Automation " + name + " failed", ex); } catch (Exception) { }
                return "error: " + ex.Message;
            }
        }
    }
}
