using System.Diagnostics;
using Mailgrove.Contracts;

namespace Mailgrove.Store;

/// <summary>A pack of one storage location: id, creation day (from the id) and size. Listing it opens no pack.</summary>
public sealed record PackFileInfo(string Id, DateTimeOffset Created, long Size);

public sealed record PackVerifyProgress(int PacksDone, int PacksPlanned, long BytesRead, long BytesPlanned, string PackId);

/// <summary>What <see cref="PackArchiveStore.VerifyPacksAsync"/> checks and how gently.</summary>
public sealed record PackVerifyOptions
{
    /// <summary>true = every entry is read and hashed; false = only the ZIP directory and the journal are compared.</summary>
    public bool Deep { get; init; }
    /// <summary>Only these packs (a sample). null = all.</summary>
    public IReadOnlySet<string>? OnlyPackIds { get; init; }
    /// <summary>Cursor of a resumable full check: only packs with an id after this one (ordinal order).</summary>
    public string? AfterPackId { get; init; }
    /// <summary>Stop between two packs once this much time has passed.</summary>
    public TimeSpan? Budget { get; init; }
    /// <summary>Stop between two packs once this many bytes were read.</summary>
    public long? MaxBytes { get; init; }
    /// <summary>Read throttle (bytes per second) so the PC and the network stay usable. null = unlimited.</summary>
    public long? BytesPerSecond { get; init; }
    /// <summary>Write verify/last-verify.json on the share (only done for a complete check of all packs).</summary>
    public bool WriteStatusFile { get; init; } = true;
    public IProgress<PackVerifyProgress>? Progress { get; init; }
}

/// <param name="BytesRead">Pack bytes actually read.</param>
/// <param name="PacksPlanned">Packs that match the options (before a budget stopped the check).</param>
/// <param name="LastPackId">Last pack that was checked completely: the cursor for the next slice.</param>
/// <param name="Completed">false = the budget stopped the check, <see cref="LastPackId"/> is the cursor.</param>
public sealed record PackVerifyResult(VerifyReport Report, long BytesRead, TimeSpan Elapsed, int PacksPlanned, long BytesPlanned, string? LastPackId, bool Completed)
{
    public static PackVerifyResult Failed(IReadOnlyList<string> problems) =>
        new(new VerifyReport(0, 0, problems), 0, TimeSpan.Zero, 0, 0, null, true);

    public double MegabytesPerSecond => Elapsed.TotalSeconds <= 0 ? 0 : BytesRead / 1_048_576.0 / Elapsed.TotalSeconds;
}

/// <summary>Keeps the average read speed of one check under a limit by letting the reader wait.</summary>
internal sealed class ReadThrottle(long bytesPerSecond)
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _total;

    /// <summary>How long the caller has to wait after having read <paramref name="bytes"/> more.</summary>
    public TimeSpan Consume(long bytes)
    {
        var total = Interlocked.Add(ref _total, bytes);
        var ahead = TimeSpan.FromSeconds((double)total / bytesPerSecond) - _clock.Elapsed;
        return ahead > TimeSpan.FromMilliseconds(5) ? ahead : TimeSpan.Zero;
    }
}

/// <summary>Read-only pass-through that counts the bytes and slows reading down. The ZIP reader seeks, so everything else is forwarded.</summary>
internal sealed class CountingReadStream(Stream inner, ReadThrottle? throttle, Action<long>? onBytes) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var n = inner.Read(buffer);
        if (n > 0)
        {
            onBytes?.Invoke(n);
            if (throttle?.Consume(n) is { } wait && wait > TimeSpan.Zero) Thread.Sleep(wait);
        }
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var n = await inner.ReadAsync(buffer, ct).ConfigureAwait(false);
        if (n > 0)
        {
            onBytes?.Invoke(n);
            if (throttle?.Consume(n) is { } wait && wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
        }
        return n;
    }

    // The inner stream is owned (and disposed) by the caller.
    protected override void Dispose(bool disposing) { }
}
