using Mailgrove.Localization;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Mailgrove.Contracts;
using Mailgrove.Store;

namespace Mailgrove.Composition;

public enum StorageTestLevel { Ok, Warning, Failed }

/// <summary>One line of the result list: ✓ (Ok), ! (Warning) or ✗ (Failed), with measured values in <see cref="Detail"/>.</summary>
public sealed record StorageTestStep(string Name, StorageTestLevel Level, string Detail)
{
    public string Symbol => Level switch { StorageTestLevel.Ok => "✓", StorageTestLevel.Warning => "!", _ => "✗" };
}

public sealed record StorageTestReport(
    StorageTarget Target,
    IReadOnlyList<StorageTestStep> Steps,
    double? WriteMegabytesPerSecond,
    double? ReadMegabytesPerSecond,
    string? Assessment,
    string? SuggestedPath,
    bool Cancelled)
{
    /// <summary>No step failed (warnings do not count).</summary>
    public bool Ok => !Cancelled && Steps.All(s => s.Level != StorageTestLevel.Failed);
}

/// <summary>Progress of the throughput measurement (the other steps are short).</summary>
public sealed record StorageTestProgress(string Phase, double Fraction);

public sealed record StorageTestOptions
{
    public int ThroughputMegabytes { get; init; } = 256;
    public int LatencyFiles { get; init; } = 20;
    public int LatencyFileBytes { get; init; } = 4096;
    public TimeSpan ReachTimeout { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>Size of the first import used for the time estimate.</summary>
    public int ImportGigabytes { get; init; } = 200;
}

/// <summary>
/// "Test storage location": reachable and logon, create folder / write / read back and compare hash / atomic rename / delete,
/// free space, latency of many small files and throughput of one large file. Everything happens in one subfolder
/// <c>.mailgrove-storagetest-&lt;random&gt;</c> of the target, which is removed completely afterwards (also on failure or cancel).
/// Files that were not created by the test are never touched.
/// </summary>
public static class StorageTester
{
    public const string TestFolderPrefix = ".mailgrove-storagetest-";
    private const int Block = 1024 * 1024;

    public static async Task<StorageTestReport> RunAsync(StorageTarget target, ICredentialStore credentials, StorageTestOptions? options,
        IProgress<StorageTestProgress>? progress, CancellationToken ct, ISmbApi? smb = null)
    {
        options ??= new StorageTestOptions();
        using var connections = new StorageConnections(credentials, smb);
        var steps = new List<StorageTestStep>();
        string? suggested = null;

        StorageTestReport Done(double? write = null, double? read = null, string? assessment = null, bool cancelled = false) =>
            new(target, steps, write, read, assessment, suggested, cancelled);

        // IMAP (A3): connect, log in, write a probe mail through the real path, read it back, remove the test folder.
        if (target.IsImap)
        {
            if (StorageValidation.FirstProblem(target) is { } invalid)
            {
                steps.Add(new(Loc.Get("Test.Settings"), StorageTestLevel.Failed, invalid));
                return Done();
            }
            var imap = StoreTargets.ToStoreTarget(target, credentials).Imap!;
            var imapSteps = await ImapStoreTester.RunAsync(imap, ct).ConfigureAwait(false);
            foreach (var s in imapSteps)
                steps.Add(new(s.Name, s.Level switch { ImapTestLevel.Ok => StorageTestLevel.Ok, ImapTestLevel.Warning => StorageTestLevel.Warning, _ => StorageTestLevel.Failed }, s.Detail));
            steps.Add(new(Loc.Get("Test.Note"), StorageTestLevel.Ok, Loc.Format("Test.ImapNote", target.ImapBaseFolder)));
            return Done(cancelled: imapSteps.Any(s => s.Name == Loc.Get("Test.Cancelled")));
        }

        // 1. reachable / logon
        var prep = await Task.Run(() => connections.PrepareOne(target), CancellationToken.None).ConfigureAwait(false);
        if (!prep.Ready)
        {
            var logon = target.Kind == StorageKind.SmbShare && !string.IsNullOrWhiteSpace(target.CredentialTarget);
            steps.Add(new(logon ? Loc.Get("Test.ReachableLogon") : Loc.Get("Test.Reachable"), StorageTestLevel.Failed, prep.Message ?? Loc.Get("Test.NotReachable")));
            return Done();
        }
        var path = target.Path.Trim();
        steps.Add(new(target.Kind == StorageKind.SmbShare && !string.IsNullOrWhiteSpace(target.CredentialTarget) ? Loc.Get("Test.ReachableLogon") : Loc.Get("Test.Reachable"),
            StorageTestLevel.Ok, path));

        var testDir = Path.Combine(path, TestFolderPrefix + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            // Foreign files: a folder with content that is not a Mailgrove archive.
            suggested = CheckForeignFiles(path, steps);

            // 2. folder, write, read + hash, rename, delete
            if (!await BasicOperationsAsync(testDir, steps, ct).ConfigureAwait(false)) return Done();

            // 3. free space
            FreeSpace(path, steps);

            // 4. latency
            await LatencyAsync(testDir, options, steps, ct).ConfigureAwait(false);

            // 5. throughput
            var (write, read) = await ThroughputAsync(testDir, options, steps, progress, ct).ConfigureAwait(false);

            return Done(write, read, Assess(write, read, options));
        }
        catch (OperationCanceledException)
        {
            steps.Add(new(Loc.Get("Test.Cancelled"), StorageTestLevel.Warning, Loc.Get("Test.CancelledFiles")));
            return Done(cancelled: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            steps.Add(new("Test", StorageTestLevel.Failed, ex.Message));
            return Done();
        }
        finally
        {
            RemoveTestFolder(testDir, steps);
            // The test leaves nothing behind, not even an empty folder: in the place of a renamed archive the next run would start a new one in it.
            if (prep.Created)
            {
                try { Directory.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* somebody else has put something in it */ }
            }
        }
    }

    // ------------------------------------------------------------------ steps

    /// <summary>Warning when the folder has content but no archive (format.json); returns the suggested own subfolder.</summary>
    private static string? CheckForeignFiles(string path, List<StorageTestStep> steps)
    {
        try
        {
            if (File.Exists(Path.Combine(path, "format.json")))
            {
                steps.Add(new(Loc.Get("Test.FolderContent"), StorageTestLevel.Ok, Loc.Get("Test.HasArchive")));
                return null;
            }
            var foreign = Directory.EnumerateFileSystemEntries(path)
                .Any(e => !Path.GetFileName(e).StartsWith(TestFolderPrefix, StringComparison.Ordinal));
            if (!foreign)
            {
                steps.Add(new(Loc.Get("Test.FolderContent"), StorageTestLevel.Ok, Loc.Get("Test.EmptyFolder")));
                return null;
            }
            var suggestion = Path.Combine(path, "Mailgrove");
            steps.Add(new(Loc.Get("Test.FolderContent"), StorageTestLevel.Warning, Loc.Format("Test.ForeignFiles", suggestion)));
            return suggestion;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            steps.Add(new(Loc.Get("Test.FolderContent"), StorageTestLevel.Warning, Loc.Format("Test.ContentUnreadable", ex.Message)));
            return null;
        }
    }

    private static async Task<bool> BasicOperationsAsync(string testDir, List<StorageTestStep> steps, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(testDir);
            steps.Add(new(Loc.Get("Test.CreateFolder"), StorageTestLevel.Ok, Path.GetFileName(testDir)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            steps.Add(new(Loc.Get("Test.CreateFolder"), StorageTestLevel.Failed, Loc.Format("Test.NoCreateRights", ex.Message)));
            return false;
        }

        var payload = new byte[64 * 1024];
        RandomNumberGenerator.Fill(payload);
        var expected = Convert.ToHexString(SHA256.HashData(payload));
        var tmp = Path.Combine(testDir, "probe.tmp");
        var final = Path.Combine(testDir, "probe.dat");
        try
        {
            await File.WriteAllBytesAsync(tmp, payload, ct).ConfigureAwait(false);
            steps.Add(new(Loc.Get("Test.Write"), StorageTestLevel.Ok, $"{payload.Length / 1024} KB"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            steps.Add(new(Loc.Get("Test.Write"), StorageTestLevel.Failed, Loc.Format("Test.NoWriteRights", ex.Message)));
            return false;
        }

        try
        {
            var actual = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(tmp, ct).ConfigureAwait(false)));
            steps.Add(actual == expected
                ? new(Loc.Get("Test.ReadChecksum"), StorageTestLevel.Ok, Loc.Get("Test.ShaOk"))
                : new(Loc.Get("Test.ReadChecksum"), StorageTestLevel.Failed, Loc.Get("Test.ReadBackDiffers")));
            if (actual != expected) return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            steps.Add(new(Loc.Get("Test.ReadChecksum"), StorageTestLevel.Failed, ex.Message));
            return false;
        }

        try
        {
            File.Move(tmp, final);   // the store's atomic publish step: never overwrites
            steps.Add(new(Loc.Get("Test.Rename"), StorageTestLevel.Ok, Loc.Get("Test.RenameDetail")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            steps.Add(new(Loc.Get("Test.Rename"), StorageTestLevel.Failed, ex.Message));
            return false;
        }

        try
        {
            File.Delete(final);
            steps.Add(new(Loc.Get("Test.Delete"), StorageTestLevel.Ok, Loc.Get("Test.DeleteDetail")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            steps.Add(new(Loc.Get("Test.Delete"), StorageTestLevel.Failed, ex.Message));
            return false;
        }
        return true;
    }

    private static void FreeSpace(string path, List<StorageTestStep> steps)
    {
        var probe = path.EndsWith('\\') ? path : path + "\\";
        if (GetDiskFreeSpaceEx(probe, out var free, out var total, out _))
        {
            var level = free < 10L * 1024 * 1024 * 1024 ? StorageTestLevel.Warning : StorageTestLevel.Ok;
            steps.Add(new(Loc.Get("Test.FreeSpace"), level,
                Loc.Format("Test.FreeDetail", Gigabytes(free), Gigabytes(total)) + (level == StorageTestLevel.Warning ? " " + Loc.Get("Test.LowSpace") : "")));
        }
        else
        {
            steps.Add(new(Loc.Get("Test.FreeSpace"), StorageTestLevel.Warning, Loc.Format("Test.FreeUnknown", Marshal.GetLastWin32Error())));
        }
    }

    private static async Task LatencyAsync(string testDir, StorageTestOptions o, List<StorageTestStep> steps, CancellationToken ct)
    {
        var dir = Path.Combine(testDir, "latency");
        Directory.CreateDirectory(dir);
        var data = new byte[o.LatencyFileBytes];
        RandomNumberGenerator.Fill(data);
        var create = new List<double>();
        var read = new List<double>();
        var delete = new List<double>();
        var sw = new Stopwatch();

        for (var i = 0; i < o.LatencyFiles; i++)
        {
            ct.ThrowIfCancellationRequested();
            var f = Path.Combine(dir, $"f{i:D3}.dat");
            sw.Restart();
            await File.WriteAllBytesAsync(f, data, ct).ConfigureAwait(false);
            create.Add(sw.Elapsed.TotalMilliseconds);
        }
        for (var i = 0; i < o.LatencyFiles; i++)
        {
            ct.ThrowIfCancellationRequested();
            sw.Restart();
            var back = await File.ReadAllBytesAsync(Path.Combine(dir, $"f{i:D3}.dat"), ct).ConfigureAwait(false);
            read.Add(sw.Elapsed.TotalMilliseconds);
            if (back.Length != data.Length) throw new IOException("The small file was read back incompletely.");
        }
        for (var i = 0; i < o.LatencyFiles; i++)
        {
            sw.Restart();
            File.Delete(Path.Combine(dir, $"f{i:D3}.dat"));
            delete.Add(sw.Elapsed.TotalMilliseconds);
        }

        var c = create.Average();
        var level = c > 100 ? StorageTestLevel.Warning : StorageTestLevel.Ok;
        steps.Add(new(Loc.Format("Test.Latency", o.LatencyFiles, o.LatencyFileBytes / 1024), level,
            Loc.Format("Test.LatencyDetail", Ms(c), Ms(read.Average()), Ms(delete.Average())) +
            (level == StorageTestLevel.Warning ? " " + Loc.Get("Test.HighLatency") : "")));
    }

    private static async Task<(double? Write, double? Read)> ThroughputAsync(string testDir, StorageTestOptions o, List<StorageTestStep> steps,
        IProgress<StorageTestProgress>? progress, CancellationToken ct)
    {
        var file = Path.Combine(testDir, "throughput.bin");
        var blocks = Math.Max(1, o.ThroughputMegabytes);
        var buffer = new byte[Block];
        RandomNumberGenerator.Fill(buffer);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sw = Stopwatch.StartNew();
        await using (var fs = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, Block,
                         FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            for (var i = 0; i < blocks; i++)
            {
                ct.ThrowIfCancellationRequested();
                // The block content changes a little per block so a deduplicating share cannot shortcut the measurement.
                BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), i);
                hasher.AppendData(buffer);
                await fs.WriteAsync(buffer, ct).ConfigureAwait(false);
                progress?.Report(new("Schreiben", 0.5 * (i + 1) / blocks));
            }
            await fs.FlushAsync(ct).ConfigureAwait(false);
        }
        var writeSeconds = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        var expected = hasher.GetHashAndReset();

        sw.Restart();
        var readBuffer = new byte[Block];
        long total = 0;
        await using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, Block, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            int n;
            while ((n = await fs.ReadAsync(readBuffer, ct).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(readBuffer, 0, n);
                total += n;
                progress?.Report(new("Lesen", 0.5 + 0.5 * total / ((double)blocks * Block)));
            }
        }
        var readSeconds = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
        var actual = hasher.GetHashAndReset();

        var write = blocks / writeSeconds;
        var read = blocks / readSeconds;
        var same = actual.AsSpan().SequenceEqual(expected);
        steps.Add(new(Loc.Format("Test.Throughput", blocks), same ? StorageTestLevel.Ok : StorageTestLevel.Failed,
            same ? Loc.Format("Test.ThroughputDetail", write.ToString("0.#", Loc.Culture), read.ToString("0.#", Loc.Culture))
                 : Loc.Get("Test.FileDiffers")));
        return (write, read);
    }

    private static string Assess(double? write, double? read, StorageTestOptions o)
    {
        if (write is not { } w || read is not { } r) return "";
        // The store uploads a pack and reads it back to verify it: both directions count.
        var seconds = o.ImportGigabytes * 1024.0 / w + o.ImportGigabytes * 1024.0 / r;
        var duration = seconds >= 3600
            ? Loc.Format("Test.Hours", (seconds / 3600).ToString("0.#", Loc.Culture))
            : Loc.Format("Test.Minutes", Math.Max(1, Math.Round(seconds / 60)).ToString("0", Loc.Culture));
        var text = Loc.Format("Test.Assess", o.ImportGigabytes, duration);
        if (w < 5) text += " " + Loc.Get("Test.AssessSlow");
        else if (w < 30) text += " " + Loc.Get("Test.AssessOk");
        else text += " " + Loc.Get("Test.AssessFast");
        return text;
    }

    private static void RemoveTestFolder(string testDir, List<StorageTestStep> steps)
    {
        // Only the folder this test created (by its unique name) is removed, nothing else.
        if (!Path.GetFileName(testDir).StartsWith(TestFolderPrefix, StringComparison.Ordinal)) return;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(testDir)) Directory.Delete(testDir, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 4)
                {
                    steps.Add(new(Loc.Get("Test.Cleanup"), StorageTestLevel.Warning, Loc.Format("Test.CleanupFailed", Path.GetFileName(testDir), ex.Message)));
                    return;
                }
                Thread.Sleep(200);
            }
        }
    }

    private static string Ms(double v) => v.ToString("0.#", Loc.Culture);

    private static string Gigabytes(long bytes) => (bytes / (1024.0 * 1024 * 1024)).ToString("0.#", Loc.Culture) + " GB";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out long freeBytesAvailable, out long totalBytes, out long totalFreeBytes);
}
