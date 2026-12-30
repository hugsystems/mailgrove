using System.Collections.Concurrent;
using System.Diagnostics;
using Mailgrove.App.Services;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Store;
using Xunit;

namespace Mailgrove.App.Tests;

/// <summary>"Check archive now" records its result in verify-state.json. Whoever holds that file must not freeze the window.</summary>
public sealed class VerifyInBackgroundTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailgrove-app-verify-" + Guid.NewGuid().ToString("N"));
    private readonly StorageTarget _target;

    public VerifyInBackgroundTests()
    {
        Directory.CreateDirectory(_dir);
        _target = new StorageTarget { Id = "a", DisplayName = "a", Kind = StorageKind.LocalFolder, Path = Path.Combine(_dir, "archive") };
        Directory.CreateDirectory(_target.Path);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private sealed class OneTarget(StorageTarget t, bool broken) : IMaintenanceService
    {
        public Task RebuildIndexAsync(IProgress<string>? progress, CancellationToken ct) => Task.CompletedTask;
        public Task<VerifyReport> VerifyArchiveAsync(bool deep, CancellationToken ct) => throw new NotSupportedException();
        public Task<long> EstimateDeletionAsync(string accountId, int olderThanDays, CancellationToken ct) => Task.FromResult(0L);
        public Task<ReplicaVerifyReport?> VerifyPerTargetAsync(bool deep, CancellationToken ct) =>
            Task.FromResult<ReplicaVerifyReport?>(new ReplicaVerifyReport([new TargetVerifyResult(new StoreTarget(t.Id, t.DisplayName, t.Path, true), true, 1, 1, 1, broken ? null! : [])], 1));   // null: recording the result throws
    }

    /// <summary>One thread that runs everything posted to it, like the UI thread of a window.</summary>
    private sealed class UiThread : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<Action> _work = [];
        private readonly Thread _thread;
        public UiThread()
        {
            _thread = new Thread(() => { SetSynchronizationContext(this); foreach (var a in _work.GetConsumingEnumerable()) a(); }) { IsBackground = true };
            _thread.Start();
        }
        public int Id => _thread.ManagedThreadId;
        public override void Post(SendOrPostCallback d, object? state) => _work.Add(() => d(state));
        public Task<T> Run<T>(Func<T> f)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _work.Add(() => { try { done.SetResult(f()); } catch (Exception ex) { done.SetException(ex); } });
            return done.Task;
        }
        public void Dispose() => _work.CompleteAdding();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_locked_check_state_does_not_block_the_window(bool fails)
    {
        var state = Path.Combine(_dir, "verify-state.json");
        File.WriteAllText(state, "{}");
        var settings = new StubSettings(new AppSettings { LocalDataDir = _dir, Storages = [_target] });
        using var ui = new UiThread();
        var vm = await ui.Run(() => new SettingsViewModel(settings, new StubStorageService(), new OneTarget(_target, fails), new MemoryCreds(), new StubCatalog(), new UiPreferences()) { DeepVerify = true });
        var threads = new ConcurrentBag<int>();
        vm.PropertyChanged += (_, _) => threads.Add(Environment.CurrentManagedThreadId);

        var held = new FileStream(state, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Run(async () => { await Task.Delay(4000); held.Dispose(); });
        var blocked = TimeSpan.Zero;
        var clock = Stopwatch.StartNew();
        var check = await ui.Run(() => vm.VerifyArchiveCommand.ExecuteAsync(null));
        while (!release.IsCompleted)                                                 // does the window answer all the time?
        {
            await ui.Run(() => 0);
            if (clock.Elapsed > blocked) blocked = clock.Elapsed;
            if (!release.IsCompleted) Assert.True(vm.IsBusy);
            await Task.Delay(50);
            clock.Restart();
        }

        Assert.True(blocked < TimeSpan.FromSeconds(2), $"the window was blocked for {blocked.TotalSeconds:0.0} s");
        await check;

        Assert.False(vm.IsBusy);
        Assert.Equal(fails, vm.MaintenanceIsError);
        Assert.NotEqual("", vm.MaintenanceText);
        Assert.All(threads, id => Assert.Equal(ui.Id, id));                          // result and error are shown from the UI thread
        if (!fails) Assert.True(new VerificationStateStore(_dir).Read("a").LastOk);
    }
}
