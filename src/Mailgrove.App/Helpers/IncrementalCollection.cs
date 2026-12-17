using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Microsoft.UI.Xaml.Data;

namespace Mailgrove.App.Helpers;

/// <summary>
/// ObservableCollection with incremental loading for ListView (ISupportIncrementalLoading).
/// The first page is added by the owner; further pages come from the loader on scroll.
/// </summary>
public sealed class IncrementalCollection<T> : ObservableCollection<T>, ISupportIncrementalLoading
{
    private readonly Func<int, CancellationToken, Task<IReadOnlyList<T>>> _loadPage;
    private readonly CancellationToken _ct;
    private bool _busy;

    public IncrementalCollection(long totalCount, Func<int, CancellationToken, Task<IReadOnlyList<T>>> loadPage, CancellationToken ct)
    {
        TotalCount = totalCount;
        _loadPage = loadPage;
        _ct = ct;
    }

    public long TotalCount { get; }
    public bool HasMoreItems => !_ct.IsCancellationRequested && Count < TotalCount;

    public void AddRange(IEnumerable<T> items) { foreach (var i in items) Add(i); }

    public IAsyncOperation<LoadMoreItemsResult> LoadMoreItemsAsync(uint count) =>
        AsyncInfo.Run(async ct =>
        {
            if (_busy || !HasMoreItems) return new LoadMoreItemsResult { Count = 0 };
            _busy = true;
            try
            {
                var page = await _loadPage(Count, _ct);
                if (_ct.IsCancellationRequested) return new LoadMoreItemsResult { Count = 0 };
                if (page.Count == 0) return new LoadMoreItemsResult { Count = 0 };
                AddRange(page);
                return new LoadMoreItemsResult { Count = (uint)page.Count };
            }
            catch (OperationCanceledException) { return new LoadMoreItemsResult { Count = 0 }; }
            finally { _busy = false; }
        });
}
