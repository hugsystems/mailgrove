namespace Mailgrove.Engine.Gobd;

/// <summary>What Mailgrove can see of a storage location's protection. It detects and reports; it does not enforce or promise anything.</summary>
/// <param name="Kind">local, network, removable or unknown.</param>
/// <param name="ReadOnlyAttribute">The read-only attribute sticks on this location (null = could not test, for example no write access).</param>
public sealed record StorageProtection(string Path, string Kind, bool? ReadOnlyAttribute);

public static class GobdStorageProbe
{
    public static StorageProtection Probe(string path)
    {
        var kind = "unknown";
        try
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) kind = "network";
            else
            {
                var root = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(root))
                    kind = new DriveInfo(root).DriveType switch
                    {
                        DriveType.Fixed => "local",
                        DriveType.Network => "network",
                        DriveType.Removable => "removable",
                        _ => "unknown",
                    };
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { }

        bool? readOnly = null;
        string? probe = null;
        try
        {
            if (Directory.Exists(path))
            {
                probe = System.IO.Path.Combine(path, ".mailgrove-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllText(probe, "x");
                File.SetAttributes(probe, FileAttributes.ReadOnly);
                readOnly = (File.GetAttributes(probe) & FileAttributes.ReadOnly) != 0;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { readOnly = null; }
        finally
        {
            if (probe is not null)
                try { File.SetAttributes(probe, FileAttributes.Normal); File.Delete(probe); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return new StorageProtection(path, kind, readOnly);
    }
}
