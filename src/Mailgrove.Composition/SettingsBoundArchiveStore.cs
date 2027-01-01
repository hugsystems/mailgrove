using Mailgrove.Localization;
using Mailgrove.Contracts;

namespace Mailgrove.Composition;

/// <summary>
/// Archive store for long-running processes (the app): created on first use from the current settings and recreated
/// when the storage targets or local data folder change. Without a storage target every call fails with a clear message
/// instead of failing the whole app at startup.
/// </summary>
public sealed class SettingsBoundArchiveStore(Func<AppSettings> settings) : IArchiveStore
{
    private readonly object _gate = new();
    private IArchiveStore? _store;
    private string _key = "";
    private bool _disposed;

    private IArchiveStore Store()
    {
        var s = settings();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var active = s.ActiveStorages();
            if (active.Count == 0)
                throw new InvalidOperationException(Loc.Get("Store.NoneConfigured"));
            var key = string.Join(";", active.Select(t => $"{t.Id}|{t.Kind}|{t.Path}|{t.CredentialTarget}|{t.Required}|{t.ImapHost}|{t.ImapPort}|{t.ImapSsl}|{t.ImapUser}|{t.ImapBaseFolder}"))
                      + "|" + s.LocalDataDir + "|" + string.Join(",", s.Accounts.Select(a => a.Id + "=" + a.DisplayName));
            if (_store is null || key != _key)
            {
                // The previous instance is only used for reading here; let it go (handles are closed by its finalizers/cache).
                _ = _store?.DisposeAsync();
                _store = RealBackend.CreateStore(s);
                _key = key;
            }
            return _store;
        }
    }

    public Task<StorePutResult> PutAsync(MessageEnvelope envelope, Stream rawContent, CancellationToken ct) => Store().PutAsync(envelope, rawContent, ct);
    public Task FlushAsync(CancellationToken ct) => Store().FlushAsync(ct);
    public Task<IReadOnlySet<string>?> MissingAsync(IReadOnlyCollection<string> sha256, CancellationToken ct) => Store().MissingAsync(sha256, ct);
    public Task<bool> IsDurableAsync(string sha256, CancellationToken ct) => Store().IsDurableAsync(sha256, ct);
    public Task<IReadOnlySet<string>> VerifyDurableOnShareAsync(IReadOnlyList<string> sha256, CancellationToken ct) => Store().VerifyDurableOnShareAsync(sha256, ct);
    public Task<string?> GetArchiveIdAsync(CancellationToken ct) => Store().GetArchiveIdAsync(ct);
    public Task<Stream> OpenAsync(string sha256, CancellationToken ct) => Store().OpenAsync(sha256, ct);
    public Task LocateAsync(string sha256, MessageEnvelope envelope, MailMarks? marks, CancellationToken ct) => Store().LocateAsync(sha256, envelope, marks, ct);
    public Task TombstoneAsync(string sha256, string reason, CancellationToken ct) => Store().TombstoneAsync(sha256, reason, ct);
    public IAsyncEnumerable<JournalEvent> ReadJournalAsync(CancellationToken ct) => Store().ReadJournalAsync(ct);
    public Task<VerifyReport> VerifyAsync(bool deep, CancellationToken ct) => Store().VerifyAsync(deep, ct);

    public async ValueTask DisposeAsync()
    {
        IArchiveStore? s;
        lock (_gate)
        {
            _disposed = true;
            s = _store;
            _store = null;
        }
        if (s is not null) await s.DisposeAsync();
    }
}
