using Mailgrove.Composition;
using Mailgrove.Contracts;
using Xunit;

namespace Mailgrove.Engine.Tests;

/// <summary>B-12: the status checks never block their caller (the UI thread) while a dead network path answers.</summary>
public sealed class StorageProbeAsyncTests : IDisposable
{
    private readonly ManualResetEventSlim _release = new(false);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mg-probe-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        _release.Set();      // frees any pool thread still parked in a fake folder check
        _release.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class NoCredentials : ICredentialStore
    {
        public (string User, string Secret)? Read(string target) => null;
        public void Write(string target, string user, string secret) { }
        public void Delete(string target) { }
    }

    private static StorageTarget Local(string path) =>
        new() { Id = "lokal", DisplayName = "lokal", Kind = StorageKind.LocalFolder, Path = path, Required = true };

    private StorageConnections Hanging() => new(new NoCredentials(), exists: _ => { _release.Wait(TimeSpan.FromSeconds(30)); return true; });

    [Fact]
    public async Task CheckReachableAsync_returns_to_the_caller_at_once_while_the_folder_check_hangs()
    {
        using var connections = Hanging();

        var pending = connections.CheckReachableAsync(Local(_dir), TimeSpan.FromSeconds(5));

        Assert.False(pending.IsCompleted);          // the call itself did not wait for the folder check
        _release.Set();
        Assert.True((await pending.WaitAsync(TimeSpan.FromSeconds(10))).Ready);
    }

    [Fact]
    public async Task CheckAsync_reports_a_target_that_does_not_answer_in_time_and_does_not_hang()
    {
        using var connections = Hanging();
        var settings = new AppSettings { LocalDataDir = _dir, Storages = [Local(_dir)] };

        var started = DateTime.UtcNow;
        var status = await StorageProbe.CheckAsync(settings, connections, TimeSpan.FromMilliseconds(300)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(8));
        var only = Assert.Single(status);
        Assert.False(only.Reachable);
        Assert.False(string.IsNullOrWhiteSpace(only.Message));
    }

    [Fact]
    public async Task CheckAsync_stops_when_the_caller_cancels()
    {
        using var connections = Hanging();
        var settings = new AppSettings { LocalDataDir = _dir, Storages = [Local(_dir)] };
        using var cts = new CancellationTokenSource();

        var pending = StorageProbe.CheckAsync(settings, connections, TimeSpan.FromSeconds(30), cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task AnyPathReachableAsync_is_true_for_an_existing_folder_and_false_after_the_deadline_for_none()
    {
        Directory.CreateDirectory(_dir);
        var reachable = new AppSettings { LocalDataDir = _dir, Storages = [Local(_dir)] };
        var missing = new AppSettings { LocalDataDir = _dir, Storages = [Local(Path.Combine(_dir, "gibt-es-nicht"))] };

        Assert.True(await StorageProbe.AnyPathReachableAsync(reachable, TimeSpan.FromSeconds(5)));
        Assert.False(await StorageProbe.AnyPathReachableAsync(missing, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ExistsAsync_answers_for_an_existing_and_a_missing_folder()
    {
        Directory.CreateDirectory(_dir);
        Assert.True(await StorageConnections.ExistsAsync(_dir, TimeSpan.FromSeconds(5)));
        Assert.False(await StorageConnections.ExistsAsync(Path.Combine(_dir, "nope"), TimeSpan.FromSeconds(5)));
    }
}
