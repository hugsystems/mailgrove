using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mailgrove.OutlookAddin.Archive;
using Mailgrove.OutlookAddin.Pane;

namespace Mailgrove.OutlookAddin.Tests
{
    internal sealed class ImmediateUi : IUiPost
    {
        public void Post(Action action) { action(); }
    }

    internal sealed class ManualScheduler : IScheduler
    {
        private sealed class Item : IDisposable
        {
            public Action? Action; public TimeSpan Delay;
            public void Dispose() { Action = null; }
        }
        private readonly List<Item> _items = new List<Item>();
        public int ActiveCount { get { lock (_items) { var n = 0; foreach (var i in _items) if (i.Action != null) n++; return n; } } }
        public TimeSpan LastDelay { get; private set; }
        public IDisposable Schedule(TimeSpan delay, Action action)
        {
            var i = new Item { Action = action, Delay = delay };
            lock (_items) _items.Add(i);
            LastDelay = delay;
            return i;
        }
        /// <summary>Fires everything that is still scheduled (the debounce time has "passed").</summary>
        public void FireAll()
        {
            Item[] copy; lock (_items) copy = _items.ToArray();
            foreach (var i in copy) { var a = i.Action; i.Action = null; a?.Invoke(); }
        }
    }

    /// <summary>Archive client whose calls are completed by the test.</summary>
    internal sealed class FakeArchiveClient : IArchiveClient
    {
        public sealed class Call
        {
            public SearchRequest Request = null!;
            public TaskCompletionSource<SearchResponse> Result = new TaskCompletionSource<SearchResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationToken Token;
        }
        public List<Call> Searches { get; } = new List<Call>();
        public List<string> Extracted { get; } = new List<string>();
        public Func<string, string, ExtractResponse>? OnExtract { get; set; }
        public IReadOnlyList<ArchiveAccount> Accounts { get; set; } = new ArchiveAccount[0];
        public Exception? AccountsError { get; set; }

        public Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken ct)
        {
            var call = new Call { Request = request, Token = ct };
            ct.Register(() => call.Result.TrySetCanceled());
            lock (Searches) Searches.Add(call);
            return call.Result.Task;
        }

        public Task<IReadOnlyList<ArchiveAccount>> AccountsAsync(CancellationToken ct)
        {
            if (AccountsError != null) throw AccountsError;
            return Task.FromResult(Accounts);
        }

        public Task<ExtractResponse> ExtractAsync(string sha256, string outFile, CancellationToken ct)
        {
            lock (Extracted) Extracted.Add(sha256 + " -> " + outFile);
            if (OnExtract == null) return Task.FromResult(new ExtractResponse { Path = outFile, Format = "msg" });
            try { return Task.FromResult(OnExtract(sha256, outFile)); }
            catch (Exception ex) { var t = new TaskCompletionSource<ExtractResponse>(); t.SetException(ex); return t.Task; }
        }

        public sealed class PreviewCall
        {
            public string Sha = "";
            public TaskCompletionSource<MailPreview> Result = new TaskCompletionSource<MailPreview>(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationToken Token;
        }
        public List<PreviewCall> Previews { get; } = new List<PreviewCall>();

        public Task<MailPreview> PreviewAsync(string sha256, CancellationToken ct)
        {
            var call = new PreviewCall { Sha = sha256, Token = ct };
            ct.Register(() => call.Result.TrySetCanceled());
            lock (Previews) Previews.Add(call);
            return call.Result.Task;
        }

        public PreviewCall WaitForPreview(int index, int timeoutMs = 5000)
        {
            var until = Environment.TickCount + timeoutMs;
            while (Environment.TickCount < until)
            {
                lock (Previews) if (Previews.Count > index) return Previews[index];
                Thread.Sleep(5);
            }
            throw new TimeoutException("preview " + index + " was not started");
        }

        public int PreviewCount { get { lock (Previews) return Previews.Count; } }

        public Call WaitForSearch(int index, int timeoutMs = 5000)
        {
            var until = Environment.TickCount + timeoutMs;
            while (Environment.TickCount < until)
            {
                lock (Searches) if (Searches.Count > index) return Searches[index];
                Thread.Sleep(5);
            }
            throw new TimeoutException("search " + index + " was not started");
        }

        public int SearchCount { get { lock (Searches) return Searches.Count; } }
    }

    internal sealed class FakeProcessRunner : IProcessRunner
    {
        public List<(string Exe, IReadOnlyList<string> Args, TimeSpan Timeout)> Calls { get; } = new List<(string, IReadOnlyList<string>, TimeSpan)>();
        public Func<IReadOnlyList<string>, ProcessResult>? Respond { get; set; }
        public Exception? Throw { get; set; }
        public Task<ProcessResult> RunAsync(string exe, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
        {
            Calls.Add((exe, args, timeout));
            if (Throw != null) throw Throw;
            return Task.FromResult(Respond!(args));
        }
    }

    internal sealed class FakeOpener : IMailOpener
    {
        public List<string> Opened { get; } = new List<string>();
        public Exception? Throw { get; set; }
        public string? Subject { get; set; } = "Betreff";
        public string? Open(string path, string format)
        {
            if (Throw != null) throw Throw;
            Opened.Add(path + "|" + format);
            return Subject;
        }
    }

    internal sealed class FakePanes : IPaneService
    {
        public List<string?> Queries { get; } = new List<string?>();
        public bool Result { get; set; } = true;
        public Exception? Throw { get; set; }
        public int Hidden { get; private set; }
        public bool Visible { get; set; }
        public bool ShowPane(string? query)
        {
            if (Throw != null) throw Throw;
            Queries.Add(query);
            if (Result) Visible = true;
            return Result;
        }
        public bool TogglePane() { if (Visible) { HidePane(); return false; } return ShowPane(null); }
        public void HidePane() { Hidden++; Visible = false; }
        public bool IsPaneVisible { get { return Visible; } }
    }

    internal sealed class FakePaneSettings : IPaneSettings
    {
        public int Width { get; set; } = 420;
    }
}
