using Mailgrove.Localization;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Mailgrove.Links;
using Mailgrove.OutlookAddin.Archive;

namespace Mailgrove.OutlookAddin.Pane
{
    /// <summary>Shows an extracted mail file as an Outlook inspector (reply / forward possible). Must run on Outlook's UI thread.</summary>
    internal interface IMailOpener
    {
        /// <summary>Returns the subject of the opened item (for the status line), or null if it could not be read.</summary>
        string? Open(string path, string format);
    }

    /// <summary>
    /// <c>Session.OpenSharedItem(file).Display()</c> through late binding (no PIA). Falls back to <c>outlook.exe /eml</c> for .eml
    /// files that OpenSharedItem does not take. All COM objects created here are released; the inspector stays open.
    /// </summary>
    internal sealed class OutlookMailOpener : IMailOpener
    {
        private readonly Func<object?> _application;
        private readonly Func<string?> _outlookExe;
        private readonly Action<ProcessStartInfo> _start;
        private readonly IAddinLog _log;

        public OutlookMailOpener(Func<object?> application, Func<string?> outlookExe, Action<ProcessStartInfo> start, IAddinLog log)
        {
            _application = application; _outlookExe = outlookExe; _start = start; _log = log;
        }

        public string? Open(string path, string format)
        {
            var app = _application();
            if (app == null) throw new InvalidOperationException("Outlook is not connected.");
            try
            {
                return ViaSharedItem(app, path);
            }
            catch (Exception ex) when (format == "eml" && !(ex is OutOfMemoryException))
            {
                // OpenSharedItem takes .msg reliably; .eml depends on the Outlook version. Same fallback as the app's launcher.
                _log.Warn("OpenSharedItem failed for .eml (" + ex.GetType().Name + "); using outlook.exe /eml.");
                var exe = _outlookExe();
                if (string.IsNullOrEmpty(exe)) throw;
                _start(new ProcessStartInfo(exe!) { Arguments = "/eml \"" + path + "\"", UseShellExecute = false });
                return null;
            }
        }

        private static string? ViaSharedItem(object app, string path)
        {
            object? session = null, item = null;
            try
            {
                dynamic a = app;
                session = a.Session;
                item = ((dynamic)session).OpenSharedItem(path);
                if (item == null) throw new InvalidOperationException("Outlook could not open the file.");
                string? subject = null;
                try { subject = ((dynamic)item).Subject as string; } catch (Exception) { }
                ((dynamic)item).Display();
                return subject;
            }
            finally
            {
                Release(item);
                Release(session);
            }
        }

        private static void Release(object? o)
        {
            try { if (o != null && Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o); } catch (Exception) { }
        }
    }

    /// <summary>
    /// Mails are unpacked to %TEMP%\Mailgrove\open\&lt;sha&gt;.&lt;ext&gt; (same folder and naming as the app's launcher). The content is not
    /// encrypted there, so the files are removed again: those of this session when the pane closes and at shutdown, everything older
    /// than a day at the next start. A file Outlook still holds open cannot be deleted and is simply tried again later.
    /// </summary>
    internal sealed class OpenTempFiles
    {
        private static readonly Regex Sha256Pattern = new Regex("^[0-9a-f]{64}$", RegexOptions.Compiled);
        private readonly string _dir;
        private readonly HashSet<string> _tracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public OpenTempFiles(string? dir = null)
        {
            _dir = dir ?? Path.Combine(Path.GetTempPath(), "Mailgrove", "open");
        }

        public string Directory { get { return _dir; } }

        /// <summary>Target file for a hash; only 64 lower-case hex digits and the two known extensions become part of a name.</summary>
        public string PathFor(string sha256, string format)
        {
            if (sha256 == null || !Sha256Pattern.IsMatch(sha256)) throw new ArgumentException("Invalid SHA-256 value.", nameof(sha256));
            System.IO.Directory.CreateDirectory(_dir);
            var path = Path.Combine(_dir, sha256 + (format == "msg" ? ".msg" : ".eml"));
            lock (_tracked) _tracked.Add(path);
            return path;
        }

        public void Track(string path) { lock (_tracked) _tracked.Add(path); }

        /// <summary>Deletes the files of this session (best effort). Returns the number deleted.</summary>
        public int CleanupSession()
        {
            string[] files;
            lock (_tracked) { files = new string[_tracked.Count]; _tracked.CopyTo(files); }
            var deleted = 0;
            foreach (var f in files)
            {
                if (TryDelete(f)) { deleted++; lock (_tracked) _tracked.Remove(f); }
            }
            return deleted;
        }

        /// <summary>Deletes unpacked mails and leftover .part files older than <paramref name="age"/> (crashed sessions).</summary>
        public int DeleteOlderThan(TimeSpan age)
        {
            if (!System.IO.Directory.Exists(_dir)) return 0;
            var deleted = 0;
            try
            {
                foreach (var f in System.IO.Directory.GetFiles(_dir))
                {
                    var ext = Path.GetExtension(f);
                    if (!(string.Equals(ext, ".msg", StringComparison.OrdinalIgnoreCase) || string.Equals(ext, ".eml", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(ext, ".part", StringComparison.OrdinalIgnoreCase))) continue;
                    try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > age && TryDelete(f)) deleted++; }
                    catch (IOException) { }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            return deleted;
        }

        private static bool TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); return true; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>What the pane's commands do (open, show in the app, save as file). Runs the slow parts off the UI thread.</summary>
    internal interface IPaneActions
    {
        void Open(ArchiveHit hit);
        void ShowInApp(ArchiveHit hit, string query);
        void SaveAs(ArchiveHit hit, string targetPath);
    }

    internal sealed class PaneActions : IPaneActions
    {
        private readonly IArchiveClient _client;
        private readonly IMailOpener _opener;
        private readonly OpenTempFiles _temp;
        private readonly IUiPost _ui;
        private readonly Action<string, bool> _report;
        private readonly Action<string?, string?> _showInApp;
        private readonly IAddinLog _log;
        private readonly HashSet<string> _opening = new HashSet<string>(StringComparer.Ordinal);

        public PaneActions(IArchiveClient client, IMailOpener opener, OpenTempFiles temp, IUiPost ui,
            Action<string, bool> report, Action<string?, string?> showInApp, IAddinLog log)
        {
            _client = client; _opener = opener; _temp = temp; _ui = ui; _report = report; _showInApp = showInApp; _log = log;
        }

        public void Open(ArchiveHit hit)
        {
            if (hit == null) return;
            lock (_opening) { if (!_opening.Add(hit.Sha256)) return; }   // a second double click while it is being fetched
            _report(Loc.AddinFormat("Open.Opening", Shorten(hit.Subject)), false);
            string target;
            try { target = _temp.PathFor(hit.Sha256, hit.Format); }
            catch (Exception ex) { Done(hit); _report(Loc.AddinFormat("Open.Cannot", ex.Message), true); return; }

            Task.Run(async () =>
            {
                ExtractResponse? extracted = null;
                string? failure = null;
                try
                {
                    using (var cts = new CancellationTokenSource(AgentArchiveClient.ExtractTimeout + TimeSpan.FromSeconds(5)))
                        extracted = await _client.ExtractAsync(hit.Sha256, target, cts.Token).ConfigureAwait(false);
                }
                catch (ArchiveException ex) { failure = ex.Message; }
                catch (Exception ex) { _log.Error("Extract failed", ex); failure = Loc.AddinFormat("Open.Extract", ex.Message); }

                // Outlook's object model only on the UI thread.
                _ui.Post(() =>
                {
                    try
                    {
                        if (extracted == null) { _report(failure ?? Loc.Addin("Open.Failed"), true); return; }
                        _temp.Track(extracted.Path);
                        var subject = _opener.Open(extracted.Path, extracted.Format);
                        _report(Loc.AddinFormat("Open.Opened", Shorten(subject ?? hit.Subject)), false);
                        _log.Info("Opened archived mail in Outlook (" + extracted.Format + ").");
                    }
                    catch (Exception ex)
                    {
                        _log.Error("Open in Outlook failed", ex);
                        _report(Loc.AddinFormat("Open.OutlookFailed", FirstLine(ex.Message)), true);
                    }
                    finally { Done(hit); }
                });
            });
        }

        public void ShowInApp(ArchiveHit hit, string query)
        {
            try { _showInApp(string.IsNullOrWhiteSpace(query) ? null : query, hit == null ? null : hit.MessageId); }
            catch (Exception ex) { _log.Error("ShowInApp failed", ex); _report(Loc.Addin("Open.AppFailed"), true); }
        }

        public void SaveAs(ArchiveHit hit, string targetPath)
        {
            if (hit == null || string.IsNullOrWhiteSpace(targetPath)) return;
            _report(Loc.Addin("Open.Saving"), false);
            Task.Run(async () =>
            {
                string message; var error = false;
                try
                {
                    using (var cts = new CancellationTokenSource(AgentArchiveClient.ExtractTimeout + TimeSpan.FromSeconds(5)))
                        await _client.ExtractAsync(hit.Sha256, targetPath, cts.Token).ConfigureAwait(false);
                    message = Loc.AddinFormat("Open.Saved", Path.GetFileName(targetPath));
                }
                catch (ArchiveException ex) { message = ex.Message; error = true; }
                catch (Exception ex) { _log.Error("Save as failed", ex); message = Loc.AddinFormat("Open.SaveFailed", FirstLine(ex.Message)); error = true; }
                _ui.Post(() => _report(message, error));
            });
        }

        private void Done(ArchiveHit hit) { lock (_opening) _opening.Remove(hit.Sha256); }

        private static string Shorten(string? s)
        {
            s = (s ?? "").Trim();
            return s.Length > 60 ? s.Substring(0, 57) + "…" : (s.Length == 0 ? Loc.Addin("Hit.NoSubject") : s);
        }

        private static string FirstLine(string s)
        {
            var i = s.IndexOfAny(new[] { '\r', '\n' });
            return i < 0 ? s : s.Substring(0, i);
        }
    }

    /// <summary>File name proposal for "Save as file…": subject without forbidden characters.</summary>
    internal static class SaveNames
    {
        public static string Propose(ArchiveHit hit)
        {
            var name = (hit.Subject ?? "").Trim();
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            name = name.Trim(' ', '.');
            if (name.Length == 0) name = "Mail";
            if (name.Length > 80) name = name.Substring(0, 80).Trim();
            return name + (hit.Format == "msg" ? ".msg" : ".eml");
        }
    }
}
