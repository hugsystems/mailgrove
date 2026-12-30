using Mailgrove.Localization;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Mailgrove.OutlookAddin.Archive
{
    internal sealed class ArchiveHit
    {
        public string Sha256 { get; set; } = "";
        public DateTimeOffset? Date { get; set; }
        public string AccountId { get; set; } = "";
        public string Folder { get; set; } = "";
        public string From { get; set; } = "";
        public string Subject { get; set; } = "";
        public bool HasAttachments { get; set; }
        /// <summary>"msg" or "eml".</summary>
        public string Format { get; set; } = "eml";
        public string? MessageId { get; set; }
        public string Snippet { get; set; } = "";
        /// <summary>"outlook", "imap" or "pst": where the archived mail came from (U1).</summary>
        public string Source { get; set; } = "";
        /// <summary>The id in that source; for an Outlook source the Outlook EntryID.</summary>
        public string ItemId { get; set; } = "";

        /// <summary>What a screen reader announces for a list row.</summary>
        public override string ToString() { return FromDisplay + ": " + (Subject.Length == 0 ? Loc.Addin("Hit.NoSubject") : Subject); }

        /// <summary>Sender name without the address part ("Anna Berger &lt;anna@x&gt;" -> "Anna Berger"); the address if there is no name.</summary>
        public string FromDisplay
        {
            get
            {
                var s = From.Trim();
                var lt = s.IndexOf('<');
                if (lt > 0) { var name = s.Substring(0, lt).Trim().Trim('"'); if (name.Length > 0) return name; }
                if (lt == 0 && s.EndsWith(">", StringComparison.Ordinal)) return s.Substring(1, s.Length - 2);
                return s;
            }
        }
    }

    internal sealed class ArchiveAccount
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public long Count { get; set; }
        /// <summary>"outlook", "imap", "pst" or "" when the agent does not say (older agent).</summary>
        public string Kind { get; set; } = "";
        public string? Address { get; set; }
        /// <summary>Outlook store id of an Outlook source.</summary>
        public string? StoreId { get; set; }
    }

    internal sealed class SearchRequest
    {
        public string Text { get; set; } = "";
        public string? AccountId { get; set; }
        /// <summary>Inclusive dates (local days), format yyyy-MM-dd on the command line.</summary>
        public DateTime? FromDay { get; set; }
        public DateTime? ToDay { get; set; }
        public int Limit { get; set; } = 200;
    }

    internal sealed class SearchResponse
    {
        public long Total { get; set; }
        public long ElapsedMs { get; set; }
        /// <summary>Something to know about the hits (e.g. the archive was replaced); empty otherwise.</summary>
        public string Note { get; set; } = "";
        public IReadOnlyList<ArchiveHit> Hits { get; set; } = new ArchiveHit[0];
    }

    internal sealed class ExtractResponse
    {
        public string Path { get; set; } = "";
        public string Format { get; set; } = "eml";
    }

    internal sealed class PreviewAttachment
    {
        public string Name { get; set; } = "";
        public string ContentType { get; set; } = "";
        public long Size { get; set; }
        public bool Inline { get; set; }
    }

    /// <summary>What the agent's <c>preview</c> command delivers for the reading preview (the sanitized HTML is left to the agent; the pane shows the text).</summary>
    internal sealed class MailPreview
    {
        public string Sha256 { get; set; } = "";
        public DateTimeOffset? Date { get; set; }
        public string From { get; set; } = "";
        public IReadOnlyList<string> To { get; set; } = new string[0];
        public IReadOnlyList<string> Cc { get; set; } = new string[0];
        public string Subject { get; set; } = "";
        public string Text { get; set; } = "";
        public bool TextTruncated { get; set; }
        public IReadOnlyList<PreviewAttachment> Attachments { get; set; } = new PreviewAttachment[0];
    }

    internal enum ArchiveErrorKind { AgentMissing, IndexMissing, ShareUnreachable, NotFound, Timeout, Failed }

    /// <summary>A failure with a text that can be shown to the user as it is.</summary>
    internal sealed class ArchiveException : Exception
    {
        public ArchiveErrorKind Kind { get; }
        public ArchiveException(ArchiveErrorKind kind, string message) : base(message) { Kind = kind; }
    }

    /// <summary>The add-in's only door to the archive: a child process of the agent, never the app, never SQLite directly.</summary>
    internal interface IArchiveClient
    {
        Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken ct);
        Task<IReadOnlyList<ArchiveAccount>> AccountsAsync(CancellationToken ct);
        Task<ExtractResponse> ExtractAsync(string sha256, string outFile, CancellationToken ct);
        /// <summary>Header, text and attachment list of an archived mail, read by the agent (nothing is written to disk).</summary>
        Task<MailPreview> PreviewAsync(string sha256, CancellationToken ct);
    }

    internal sealed class ProcessResult
    {
        public int ExitCode { get; set; }
        public string StdOut { get; set; } = "";
        public string StdErr { get; set; } = "";
    }

    internal interface IProcessRunner
    {
        /// <summary>Runs without a window. Cancellation and timeout kill the process (TimeoutException / OperationCanceledException).</summary>
        Task<ProcessResult> RunAsync(string exe, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct);
    }

    /// <summary>Finds Mailgrove.Agent.exe: next to the add-in folder (&lt;app&gt;\outlook-addin\..), next to the add-in, or next to the app of the registered link.</summary>
    internal static class AgentLocator
    {
        public const string ExeName = "Mailgrove.Agent.exe";

        public static string? Find(string addinDirectory, Func<string?> appExecutablePath, Func<string, bool>? exists = null)
        {
            exists = exists ?? File.Exists;
            var candidates = new List<string>();
            if (!string.IsNullOrEmpty(addinDirectory))
            {
                candidates.Add(Path.Combine(addinDirectory, ExeName));
                var parent = Path.GetDirectoryName(addinDirectory.TrimEnd('\\', '/'));
                if (!string.IsNullOrEmpty(parent)) candidates.Add(Path.Combine(parent, ExeName));
            }
            string? app = null;
            try { app = appExecutablePath(); } catch (Exception) { }
            if (!string.IsNullOrWhiteSpace(app))
            {
                var dir = Path.GetDirectoryName(app!.Trim().Trim('"'));
                if (!string.IsNullOrEmpty(dir)) candidates.Add(Path.Combine(dir, ExeName));
            }
            foreach (var c in candidates) if (exists(c)) return c;
            return null;
        }
    }

    /// <summary>Quoting of one argument for CreateProcess (CommandLineToArgvW rules): quotes, backslashes before quotes.</summary>
    internal static class ArgumentQuoting
    {
        public static string Quote(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return arg;
            var sb = new StringBuilder("\"");
            var backslashes = 0;
            foreach (var ch in arg)
            {
                if (ch == '\\') { backslashes++; continue; }
                if (ch == '"') { sb.Append('\\', backslashes * 2 + 1).Append('"'); backslashes = 0; continue; }
                sb.Append('\\', backslashes).Append(ch);
                backslashes = 0;
            }
            sb.Append('\\', backslashes * 2).Append('"');
            return sb.ToString();
        }

        public static string Join(IEnumerable<string> args)
        {
            var parts = new List<string>();
            foreach (var a in args) parts.Add(Quote(a));
            return string.Join(" ", parts);
        }
    }

    internal sealed class ProcessRunner : IProcessRunner
    {
        public async Task<ProcessResult> RunAsync(string exe, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
        {
            var psi = new ProcessStartInfo(exe, ArgumentQuoting.Join(args))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using (var process = new Process { StartInfo = psi, EnableRaisingEvents = true })
            {
                var stdout = new StringBuilder();
                var stderr = new StringBuilder();
                var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var outputDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var errorDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                process.OutputDataReceived += (s, e) => { if (e.Data == null) outputDone.TrySetResult(true); else lock (stdout) stdout.AppendLine(e.Data); };
                process.ErrorDataReceived += (s, e) => { if (e.Data == null) errorDone.TrySetResult(true); else lock (stderr) stderr.AppendLine(e.Data); };
                process.Exited += (s, e) => exited.TrySetResult(true);

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                using (var timeoutCts = new CancellationTokenSource(timeout))
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token))
                using (linked.Token.Register(() => TryKill(process)))
                {
                    await exited.Task.ConfigureAwait(false);
                    // Output is complete only after the end-of-stream callbacks (they can come slightly after Exited).
                    await Task.WhenAny(Task.WhenAll(outputDone.Task, errorDone.Task), Task.Delay(2000)).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                    if (timeoutCts.IsCancellationRequested) throw new TimeoutException();
                }
                return new ProcessResult
                {
                    ExitCode = process.ExitCode,
                    StdOut = Snapshot(stdout),
                    StdErr = Snapshot(stderr),
                };
            }
        }

        private static string Snapshot(StringBuilder sb) { lock (sb) return sb.ToString(); }

        private static void TryKill(Process p)
        {
            try { if (!p.HasExited) p.Kill(); } catch (Exception) { }
        }
    }

    /// <summary>Talks to <c>Mailgrove.Agent.exe</c> (search --json, accounts --json, extract) and turns the JSON into objects and German error texts.</summary>
    internal sealed class AgentArchiveClient : IArchiveClient
    {
        public static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(20);
        public static readonly TimeSpan ExtractTimeout = TimeSpan.FromSeconds(90);
        public static readonly TimeSpan PreviewTimeout = TimeSpan.FromSeconds(45);

        private readonly Func<string?> _agentPath;
        private readonly IProcessRunner _runner;

        public AgentArchiveClient(Func<string?> agentPath, IProcessRunner runner) { _agentPath = agentPath; _runner = runner; }

        public async Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken ct)
        {
            var args = new List<string> { "search", "--json", "--limit", request.Limit.ToString(CultureInfo.InvariantCulture) };
            if (!string.IsNullOrEmpty(request.AccountId)) { args.Add("--account"); args.Add(request.AccountId!); }
            if (request.FromDay.HasValue) { args.Add("--from"); args.Add(Day(request.FromDay.Value)); }
            if (request.ToDay.HasValue) { args.Add("--to"); args.Add(Day(request.ToDay.Value)); }
            // The agent reads every word starting with "--" as an option: a leading blank keeps such a query a query.
            var text = request.Text ?? "";
            args.Add(text.TrimStart().StartsWith("-", StringComparison.Ordinal) ? " " + text.TrimStart() : text);

            var root = await RunJsonAsync(args, SearchTimeout, ct).ConfigureAwait(false);
            var response = new SearchResponse { Total = ToLong(root, "total"), ElapsedMs = ToLong(root, "elapsedMs"), Note = Str(root, "note") };
            var hits = new List<ArchiveHit>();
            if (root.TryGetValue("hits", out var raw) && raw is object[] array)
            {
                foreach (var item in array)
                {
                    if (!(item is Dictionary<string, object> h)) continue;
                    hits.Add(new ArchiveHit
                    {
                        Sha256 = Str(h, "sha256"),
                        Date = ParseDate(Str(h, "date")),
                        AccountId = Str(h, "accountId"),
                        Folder = Str(h, "folder"),
                        From = Str(h, "from"),
                        Subject = Str(h, "subject"),
                        HasAttachments = h.TryGetValue("hasAttachments", out var a) && a is bool b && b,
                        Format = Str(h, "format") == "msg" ? "msg" : "eml",
                        MessageId = h.TryGetValue("messageId", out var m) ? m as string : null,
                        Snippet = Str(h, "snippet"),
                        Source = Str(h, "source"),
                        ItemId = Str(h, "itemId"),
                    });
                }
            }
            response.Hits = hits;
            return response;
        }

        public async Task<IReadOnlyList<ArchiveAccount>> AccountsAsync(CancellationToken ct)
        {
            var root = await RunJsonAsync(new List<string> { "accounts", "--json" }, SearchTimeout, ct).ConfigureAwait(false);
            var list = new List<ArchiveAccount>();
            if (root.TryGetValue("accounts", out var raw) && raw is object[] array)
                foreach (var item in array)
                    if (item is Dictionary<string, object> a)
                        list.Add(new ArchiveAccount
                        {
                            Id = Str(a, "id"), Name = Str(a, "name"), Count = ToLong(a, "count"),
                            Kind = Str(a, "kind"), Address = a.TryGetValue("address", out var ad) ? ad as string : null,
                            StoreId = a.TryGetValue("storeId", out var sid) ? sid as string : null,
                        });
            return list;
        }

        public async Task<ExtractResponse> ExtractAsync(string sha256, string outFile, CancellationToken ct)
        {
            var root = await RunJsonAsync(new List<string> { "extract", sha256, "--out", outFile }, ExtractTimeout, ct).ConfigureAwait(false);
            return new ExtractResponse { Path = Str(root, "path"), Format = Str(root, "format") == "msg" ? "msg" : "eml" };
        }

        public async Task<MailPreview> PreviewAsync(string sha256, CancellationToken ct)
        {
            // --text-only: the pane shows the text; the agent need not sanitize HTML for it.
            var root = await RunJsonAsync(new List<string> { "preview", sha256, "--json", "--text-only" }, PreviewTimeout, ct).ConfigureAwait(false);
            var preview = new MailPreview
            {
                Sha256 = Str(root, "sha256"), Date = ParseDate(Str(root, "date")), From = Str(root, "from"), Subject = Str(root, "subject"),
                Text = Str(root, "text"), TextTruncated = root.TryGetValue("textTruncated", out var cut) && cut is bool b && b,
                To = Strings(root, "to"), Cc = Strings(root, "cc"),
            };
            var attachments = new List<PreviewAttachment>();
            if (root.TryGetValue("attachments", out var raw) && raw is object[] array)
                foreach (var item in array)
                    if (item is Dictionary<string, object> a)
                        attachments.Add(new PreviewAttachment
                        {
                            Name = Str(a, "name"), ContentType = Str(a, "contentType"), Size = ToLong(a, "size"),
                            Inline = a.TryGetValue("inline", out var inl) && inl is bool ib && ib,
                        });
            preview.Attachments = attachments;
            return preview;
        }

        private static List<string> Strings(Dictionary<string, object> d, string key)
        {
            var list = new List<string>();
            if (d.TryGetValue(key, out var raw) && raw is object[] array)
                foreach (var item in array) { var s = Convert.ToString(item, CultureInfo.InvariantCulture); if (!string.IsNullOrWhiteSpace(s)) list.Add(s!); }
            return list;
        }

        private async Task<Dictionary<string, object>> RunJsonAsync(List<string> args, TimeSpan timeout, CancellationToken ct)
        {
            var exe = _agentPath();
            if (string.IsNullOrEmpty(exe))
                throw new ArchiveException(ArchiveErrorKind.AgentMissing,
                    Loc.Addin("Err.AgentMissing"));

            ProcessResult result;
            try
            {
                result = await _runner.RunAsync(exe!, args, timeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new ArchiveException(ArchiveErrorKind.Timeout, Loc.AddinFormat("Err.Timeout", (int)timeout.TotalSeconds));
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                throw new ArchiveException(ArchiveErrorKind.AgentMissing, Loc.AddinFormat("Err.AgentStart", ex.Message));
            }

            Dictionary<string, object>? json = null;
            var line = LastJsonLine(result.StdOut);
            if (line != null)
            {
                try { json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(line) as Dictionary<string, object>; }
                catch (Exception) { json = null; }
            }
            if (json == null)
            {
                var detail = FirstLine(result.StdErr) ?? FirstLine(result.StdOut);
                throw new ArchiveException(ArchiveErrorKind.Failed,
                    Loc.AddinFormat("Err.BadAnswer", result.ExitCode) + (detail == null ? "." : ": " + detail));
            }
            if (json.TryGetValue("error", out var err) && err is Dictionary<string, object> e)
                throw ToException(Str(e, "code"), Str(e, "message"));
            if (result.ExitCode != 0)
                throw new ArchiveException(ArchiveErrorKind.Failed, Loc.AddinFormat("Err.AgentError", result.ExitCode));
            return json;
        }

        internal static ArchiveException ToException(string code, string message)
        {
            switch (code)
            {
                case "index-missing":
                    return new ArchiveException(ArchiveErrorKind.IndexMissing, Loc.Addin("Err.IndexMissing"));
                case "share-unreachable":
                    return new ArchiveException(ArchiveErrorKind.ShareUnreachable,
                        Loc.Addin("Err.StorageUnreachable"));
                case "not-found":
                    return new ArchiveException(ArchiveErrorKind.NotFound, Loc.Addin("Err.NotFound"));
                default:
                    return new ArchiveException(ArchiveErrorKind.Failed, string.IsNullOrWhiteSpace(message) ? Loc.Addin("Err.Unknown") : message);
            }
        }

        private static string Day(DateTime d) { return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }

        private static string? LastJsonLine(string stdout)
        {
            string? last = null;
            foreach (var l in stdout.Split('\n')) { var t = l.Trim(); if (t.StartsWith("{", StringComparison.Ordinal)) last = t; }
            return last;
        }

        private static string? FirstLine(string text)
        {
            foreach (var l in text.Split('\n')) { var t = l.Trim(); if (t.Length > 0) return t.Length > 200 ? t.Substring(0, 200) : t; }
            return null;
        }

        private static string Str(Dictionary<string, object> d, string key)
        {
            return d.TryGetValue(key, out var v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) ?? "" : "";
        }

        private static long ToLong(Dictionary<string, object> d, string key)
        {
            try { return d.TryGetValue(key, out var v) && v != null ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : 0; }
            catch (Exception) { return 0; }
        }

        private static DateTimeOffset? ParseDate(string s)
        {
            return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : (DateTimeOffset?)null;
        }
    }
}
