namespace Mailgrove.Engine;

/// <summary>
/// Engine-internal name for <see cref="Mailgrove.Contracts.AtomicFile"/> (the one public implementation). Kept so existing Engine code
/// compiles unchanged; new code uses the Contracts class.
/// </summary>
internal static class AtomicFile
{
    public static void WriteAllText(string path, string text) => Contracts.AtomicFile.WriteAllText(path, text);

    public static Task WriteAllTextAsync(string path, string text, CancellationToken ct) => Contracts.AtomicFile.WriteAllTextAsync(path, text, ct);

    public static void Replace(string tmp, string path) => Contracts.AtomicFile.Replace(tmp, path);

    public static string PrepareTemp(string path) => Contracts.AtomicFile.PrepareTemp(path);

    public static void TryDelete(string path) => Contracts.AtomicFile.TryDelete(path);
}
