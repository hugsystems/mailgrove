using Mailgrove.Localization;
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Mailgrove.Links;
using Mailgrove.OutlookAddin.Archive;

namespace Mailgrove.OutlookAddin.Pane
{
    /// <summary>
    /// Builds the real parts of the search pane (agent client, mail opener, temp files, pane service). Created on first use,
    /// on Outlook's UI thread, never in OnConnection.
    /// </summary>
    internal sealed class PaneComposition : IDisposable
    {
        private readonly IArchiveClient _client;
        private readonly OpenTempFiles _temp;
        private readonly OutlookMailOpener _opener;
        private readonly ControlPost _ui;
        private readonly IAddinLog _log;
        private readonly Action<string?, string?> _showInApp;
        private readonly Func<DateTime> _now = () => DateTime.Now;
        private readonly Func<object?> _application;

        public CtpPaneService Panes { get; private set; }

        public PaneComposition(Func<object?> application, IAddinLog log, Action<string?, string?> showInApp)
        {
            _log = log; _showInApp = showInApp; _application = application;
            _ui = new ControlPost();
            var addinDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "";
            _client = new AgentArchiveClient(() => AgentLocator.Find(addinDir, AppExecutable), new ProcessRunner());
            _temp = new OpenTempFiles();
            _temp.DeleteOlderThan(TimeSpan.FromDays(1));   // leftovers of crashed sessions
            _opener = new OutlookMailOpener(application, OutlookExecutable, psi => { using (Process.Start(psi)) { } }, log);
            Panes = new CtpPaneService(application, CreateView, log);
        }

        /// <summary>Test seam: the same wiring with a given client and opener.</summary>
        internal static SearchPaneView CreateView(IArchiveClient client, IMailOpener opener, OpenTempFiles temp, IUiPost ui, IAddinLog log,
            Action<string?, string?> showInApp, PaneTheme theme, Func<DateTime>? now = null, IScheduler? scheduler = null, Func<PaneTheme>? themeProvider = null,
            IOutlookJump? jump = null, IThemeWatch? themeWatch = null)
        {
            var model = new SearchPaneModel(client, ui, scheduler ?? new TimerScheduler(), now ?? (() => DateTime.Now), log, jump);
            var actions = new PaneActions(client, opener, temp, ui, (m, e) => model.ReportInfo(m, e), showInApp, log);
            SearchPaneView? view = null;
            view = new SearchPaneView(model, actions, theme, () => AskSavePath(view!), themeProvider, themeWatch);
            return view;
        }

        private SearchPaneView CreateView()
        {
            // one jump per pane (per Explorer window): it remembers where that window was before the first jump into Outlook's folders
            var jump = new OutlookJump(new ComOutlookExplorer(_application, _log), _log);
            return CreateView(_client, _opener, _temp, _ui, _log, _showInApp, ThemeDetector.Detect(), _now, null, () => ThemeDetector.Detect(), jump, new ThemeWatch());
        }

        private static string? AskSavePath(SearchPaneView view)
        {
            using (var dialog = new SaveFileDialog
            {
                FileName = view.ProposedFileName,
                Title = Loc.Addin("Save.Title"),
                Filter = view.ProposedFileName.EndsWith(".msg", StringComparison.OrdinalIgnoreCase)
                    ? Loc.Addin("Save.FilterMsg")
                    : Loc.Addin("Save.FilterEml"),
                OverwritePrompt = true,
            })
                return dialog.ShowDialog(view) == DialogResult.OK ? dialog.FileName : null;
        }

        /// <summary>Path of the app registered for the link scheme (its folder holds the agent when the add-in sits elsewhere).</summary>
        private static string? AppExecutable()
        {
            try { return ProtocolRegistration.ForCurrentUser().GetStatus().ExecutablePath; }
            catch (Exception) { return null; }
        }

        private static string? OutlookExecutable()
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                    using (var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\OUTLOOK.EXE"))
                    {
                        var v = key == null ? null : key.GetValue("") as string;
                        if (!string.IsNullOrWhiteSpace(v) && File.Exists(v!.Trim().Trim('"'))) return v.Trim().Trim('"');
                    }
                }
                catch (Exception) { }
            }
            return null;
        }

        public void CleanupTempFiles()
        {
            try { _log.Info("Temporary mail files removed: " + _temp.CleanupSession()); } catch (Exception) { }
        }

        public void Dispose()
        {
            try { Panes.Dispose(); } catch (Exception) { }
            CleanupTempFiles();
            try { _ui.Dispose(); } catch (Exception) { }
        }
    }
}
