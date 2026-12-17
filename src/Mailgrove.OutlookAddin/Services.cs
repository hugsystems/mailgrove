using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Mailgrove.Links;
using Mailgrove.OutlookAddin.Pane;

namespace Mailgrove.OutlookAddin
{
    internal interface IShellLauncher { void Open(string url); }
    internal interface IUserNotifier { void Show(string message); }
    internal interface IAddinLog
    {
        void Info(string message);
        void Warn(string message);
        void Error(string message, Exception? ex);
    }

    /// <summary>
    /// Opens a link through the shell; does not wait for the target process. Windows lets only the process that got the last
    /// input (here: Outlook, the user just clicked) bring a window to the front. Without the right passed on, the app
    /// window that handles the link stays behind Outlook (brief O4, "app does not come to the front"). So the right is granted
    /// to any process (ASFW_ANY, valid until the next input) before the link is started; the app additionally passes it to
    /// the running instance itself.
    /// </summary>
    internal sealed class ShellLauncher : IShellLauncher
    {
        private readonly Action _allowForeground;
        private readonly Action<ProcessStartInfo> _start;

        public ShellLauncher() : this(ForegroundRights.AllowAnyProcess, psi => { using (Process.Start(psi)) { } }) { }

        internal ShellLauncher(Action allowForeground, Action<ProcessStartInfo> start)
        {
            _allowForeground = allowForeground; _start = start;
        }

        public void Open(string url)
        {
            try { _allowForeground(); } catch (Exception) { /* only a convenience; the link must open anyway */ }
            _start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
    }

    internal static class ForegroundRights
    {
        private const int ASFW_ANY = -1;
        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        private static extern bool AllowSetForegroundWindow(int processId);

        public static void AllowAnyProcess() { AllowSetForegroundWindow(ASFW_ANY); }
    }

    internal sealed class MessageBoxNotifier : IUserNotifier
    {
        public void Show(string message)
        {
            MessageBox.Show(message, AppIdentity.MessageBoxTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    /// <summary>Small rolling text log. Never throws.</summary>
    internal sealed class FileLog : IAddinLog
    {
        private readonly string _path;
        private readonly long _maxBytes;
        private readonly object _gate = new object();

        public FileLog(string path, long maxBytes = 512 * 1024) { _path = path; _maxBytes = maxBytes; }

        /// <summary>Environment variable that moves the log to another file (set by the test project so that tests never write to the user's real log).</summary>
        public const string PathVariable = "MAILGROVE_ADDIN_LOG";

        public static FileLog CreateDefault()
        {
            var overridePath = Environment.GetEnvironmentVariable(PathVariable);
            if (!string.IsNullOrWhiteSpace(overridePath)) return new FileLog(overridePath!);
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppIdentity.DataFolderName, "logs");
            return new FileLog(Path.Combine(dir, "outlook-addin.log"));
        }

        public void Info(string message) { Write("INFO ", message, null); }
        public void Warn(string message) { Write("WARN ", message, null); }
        public void Error(string message, Exception? ex) { Write("ERROR", message, ex); }

        private void Write(string level, string message, Exception? ex)
        {
            try
            {
                lock (_gate)
                {
                    var dir = Path.GetDirectoryName(_path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    var fi = new FileInfo(_path);
                    if (fi.Exists && fi.Length > _maxBytes)
                    {
                        var old = _path + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(_path, old);
                    }
                    var sb = new StringBuilder();
                    sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(' ').Append(level).Append(' ').Append(message);
                    if (ex != null) sb.Append(" | ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);
                    sb.AppendLine();
                    File.AppendAllText(_path, sb.ToString(), Encoding.UTF8);
                }
            }
            catch (Exception)
            {
                // logging must never disturb Outlook
            }
        }
    }

    /// <summary>
    /// What the buttons do: build a link and hand it to the shell. No search, no index access, nothing blocking.
    /// Public methods never throw; problems end up in the log and (when useful) in a message for the user.
    /// </summary>
    internal sealed class AddinCommands
    {
        private readonly IShellLauncher _shell;
        private readonly Func<bool> _isProtocolRegistered;
        private readonly IUserNotifier _notifier;
        private readonly IAddinLog _log;
        private readonly Func<IPaneService?> _panes;

        /// <param name="panes">The search pane inside Outlook (null or returning null: the buttons open the app via link, as before).</param>
        public AddinCommands(IShellLauncher shell, Func<bool> isProtocolRegistered, IUserNotifier notifier, IAddinLog log, Func<IPaneService?>? panes = null)
        {
            _shell = shell; _isProtocolRegistered = isProtocolRegistered; _notifier = notifier; _log = log;
            _panes = panes ?? (() => null);
        }

        /// <summary>Ribbon button "Search in archive": opens the pane (with the text of the ribbon box, if any); without a pane: the app.</summary>
        public void Search(string? text)
        {
            Run("Search", () =>
            {
                if (TryShowPane(string.IsNullOrWhiteSpace(text) ? null : text)) return;
                if (string.IsNullOrWhiteSpace(text)) { Notify(AppIdentity.NoSearchTextMessage); return; }
                Launch(SearchLinks.Build(new SearchLink { Query = text }));
            });
        }

        /// <summary>
        /// Ribbon toggle "Mailgrove search": <paramref name="show"/> (the button is pressed) shows the pane, otherwise hides it. The state the
        /// button reports is the truth, so a stale button never needs two clicks. Without a pane service the app opens instead.
        /// </summary>
        public void TogglePane(bool show)
        {
            Run("TogglePane", () =>
            {
                var panes = _panes();
                if (!show) { panes?.HidePane(); return; }
                if (panes == null || !TryShowPane(null)) Launch(SearchLinks.BuildOpen());
            });
        }

        /// <summary>Whether the button should look pressed: the pane of the active window is shown.</summary>
        public bool IsPaneShown()
        {
            try { var panes = _panes(); return panes != null && panes.IsPaneVisible; }
            catch (Exception) { return false; }
        }

        /// <summary>The pane's "Show in Mailgrove": the app with the search text and, if known, the mail (Message-ID).</summary>
        public void ShowInApp(string? query, string? messageId)
        {
            Run("ShowInApp", () =>
            {
                var link = new SearchLink { Query = string.IsNullOrWhiteSpace(query) ? null : query, MessageId = string.IsNullOrWhiteSpace(messageId) ? null : messageId };
                Launch(link.IsEmpty ? SearchLinks.BuildOpen() : SearchLinks.Build(link));
            });
        }

        private bool TryShowPane(string? query)
        {
            var panes = _panes();
            if (panes == null) return false;
            try { return panes.ShowPane(query); }
            catch (Exception ex) { _log.Error("Pane failed, falling back to the app", ex); return false; }
        }

        private void Dispatch(SearchLink link)
        {
            // The pane takes the text exactly as the app would (from:"…", subject:"…"); no pane: link to the app.
            if (TryShowPane(SearchLinks.ToSearchText(link))) return;
            Launch(SearchLinks.Build(link));
        }

        public void OpenArchive() { Run("OpenArchive", () => Launch(SearchLinks.BuildOpen())); }

        public void SameSender(IMailItemData? mail)
        {
            RunWithMail("SameSender", mail, m =>
            {
                var sender = SenderResolver.Resolve(m);
                if (sender == null) { Notify(AppIdentity.NoSenderMessage); return; }
                Dispatch(new SearchLink { From = sender });
            });
        }

        public void SameSubject(IMailItemData? mail)
        {
            RunWithMail("SameSubject", mail, m =>
            {
                var subject = SubjectNormalizer.StripPrefixes(m.Subject);
                if (subject.Length == 0) { Notify(AppIdentity.NoSubjectMessage); return; }
                Dispatch(new SearchLink { Subject = subject });
            });
        }

        public void SameConversation(IMailItemData? mail)
        {
            RunWithMail("SameConversation", mail, m =>
            {
                var topic = SubjectNormalizer.StripPrefixes(m.ConversationTopic);
                if (topic.Length == 0) topic = SubjectNormalizer.StripPrefixes(m.Subject);
                if (topic.Length == 0) { Notify(AppIdentity.NoSubjectMessage); return; }
                Dispatch(new SearchLink { Subject = topic });
            });
        }

        private void Launch(string url)
        {
            if (!_isProtocolRegistered())
            {
                _log.Warn("Protocol '" + AppIdentity.ProtocolScheme + "' is not registered; link not opened.");
                Notify(AppIdentity.NotInstalledMessage);
                return;
            }
            _shell.Open(url);
            _log.Info("Opened link (" + url.Length + " chars).");
        }

        private void RunWithMail(string name, IMailItemData? mail, Action<IMailItemData> action)
        {
            try
            {
                if (mail == null) { Notify(AppIdentity.NoMailSelectedMessage); return; }
                Run(name, () => action(mail));
            }
            finally
            {
                try { mail?.Dispose(); } catch (Exception ex) { _log.Error("Releasing mail failed in " + name, ex); }
            }
        }

        private void Run(string name, Action action)
        {
            try { action(); }
            catch (Exception ex)
            {
                _log.Error(name + " failed", ex);
                Notify(AppIdentity.GenericErrorMessage);
            }
        }

        private void Notify(string message)
        {
            try { _notifier.Show(message); }
            catch (Exception ex) { _log.Error("Showing message failed", ex); }
        }
    }
}
