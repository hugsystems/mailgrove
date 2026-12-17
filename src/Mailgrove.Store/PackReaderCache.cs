using System.IO.Compression;

namespace Mailgrove.Store;

/// <summary>
/// LRU cache of opened pack files (file handle + parsed ZIP central directory). Reading one mail from a 512 MB pack on
/// an SMB share otherwise costs a new open plus a re-read of the whole directory every time. Only immutable packs on
/// the share are cached. Capacity 0 disables the cache (every call opens and closes the pack).
/// An entry in use is never closed: eviction only marks it, the last user disposes it.
/// </summary>
internal sealed class PackReaderCache : IDisposable
{
    private readonly int _capacity;
    private readonly int _bufferSize;
    private readonly object _lock = new();
    private readonly LinkedList<Entry> _lru = new();           // most recently used first
    private readonly Dictionary<string, LinkedListNode<Entry>> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public PackReaderCache(int capacity, int bufferSize)
    {
        _capacity = Math.Max(0, capacity);
        _bufferSize = bufferSize;
    }

    /// <summary>Number of packs currently held open (for tests).</summary>
    public int Count
    {
        get { lock (_lock) return _byPath.Count; }
    }

    /// <summary>Runs <paramref name="action"/> with the opened pack. Calls on the same pack are serialized (ZipArchive is not thread safe).</summary>
    public async Task<T> UseAsync<T>(string path, Func<ZipArchive, Task<T>> action)
    {
        var entry = Acquire(path);
        try
        {
            await entry.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await action(entry.Zip).ConfigureAwait(false);
            }
            finally
            {
                entry.Gate.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // A broken handle (share dropped, file replaced) must not stay in the cache.
            Invalidate(path, entry);
            throw;
        }
        finally
        {
            Release(entry);
        }
    }

    public void Invalidate(string path) => Invalidate(path, null);

    private void Invalidate(string path, Entry? only)
    {
        Entry? toClose = null;
        lock (_lock)
        {
            if (_byPath.TryGetValue(path, out var node) && (only is null || ReferenceEquals(node.Value, only)))
            {
                _byPath.Remove(path);
                _lru.Remove(node);
                node.Value.Evicted = true;
                if (node.Value.Users == 0) toClose = node.Value;
            }
        }
        toClose?.Close();
    }

    private Entry Acquire(string path)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_capacity > 0 && _byPath.TryGetValue(path, out var hit))
            {
                _lru.Remove(hit);
                _lru.AddFirst(hit);
                hit.Value.Users++;
                return hit.Value;
            }
        }

        // Open outside the lock: a slow share must not block users of other packs.
        var created = Entry.Open(path, _bufferSize);
        List<Entry> closing = [];
        var disposed = false;
        lock (_lock)
        {
            if (_disposed)
            {
                disposed = true;
                created.Evicted = true;
                closing.Add(created);
            }
            else if (_capacity == 0)
            {
                created.Evicted = true;          // closed by the single user in Release
            }
            else if (_byPath.TryGetValue(path, out var raced))
            {
                // Another caller opened the same pack meanwhile: use theirs, drop ours.
                created.Evicted = true;
                closing.Add(created);
                created = raced.Value;
            }
            else
            {
                _byPath[path] = _lru.AddFirst(created);
                while (_byPath.Count > _capacity)
                {
                    var last = _lru.Last!;
                    _lru.RemoveLast();
                    _byPath.Remove(last.Value.Path);
                    last.Value.Evicted = true;
                    if (last.Value.Users == 0) closing.Add(last.Value);
                }
            }
            if (!disposed) created.Users++;
        }
        foreach (var c in closing) c.Close();
        if (disposed) throw new ObjectDisposedException(nameof(PackReaderCache));
        return created;
    }

    private void Release(Entry entry)
    {
        bool close;
        lock (_lock)
        {
            entry.Users--;
            close = entry.Evicted && entry.Users == 0;
        }
        if (close) entry.Close();
    }

    public void Dispose()
    {
        List<Entry> closing = [];
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var node in _byPath.Values)
            {
                node.Value.Evicted = true;
                if (node.Value.Users == 0) closing.Add(node.Value);
            }
            _byPath.Clear();
            _lru.Clear();
        }
        foreach (var e in closing) e.Close();
    }

    private sealed class Entry
    {
        private Entry(string path, FileStream fs, ZipArchive zip)
        {
            Path = path;
            Fs = fs;
            Zip = zip;
        }

        public string Path { get; }
        public FileStream Fs { get; }
        public ZipArchive Zip { get; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users;
        public bool Evicted;

        public static Entry Open(string path, int bufferSize)
        {
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize, FileOptions.Asynchronous | FileOptions.RandomAccess);
            try
            {
                return new Entry(path, fs, new ZipArchive(fs, ZipArchiveMode.Read));
            }
            catch
            {
                fs.Dispose();
                throw;
            }
        }

        public void Close()
        {
            try { Zip.Dispose(); } catch (Exception ex) when (ex is IOException or InvalidDataException) { }
            try { Fs.Dispose(); } catch (IOException) { }
        }
    }
}
