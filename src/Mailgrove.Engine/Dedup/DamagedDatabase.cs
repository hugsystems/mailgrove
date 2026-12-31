using Microsoft.Data.Sqlite;

namespace Mailgrove.Engine;

/// <summary>A local database that only saves work must not stop a run when its file is damaged: it is put aside under another name, and a new one begins.</summary>
internal static class DamagedDatabase
{
    private const int Error = 1, IoError = 10, Corrupt = 11, NotADatabase = 26, ShortRead = 522;

    /// <summary>The file holds something else than expected. A file that is locked, or a disk that is full, is no damage.</summary>
    public static bool Is(SqliteException ex) => ex.SqliteErrorCode is Corrupt or NotADatabase or Error || ex.SqliteErrorCode == IoError && ex.SqliteExtendedErrorCode == ShortRead;

    /// <summary>The bytes of the file are not those of a database. Stricter than <see cref="Is"/>, for a file whose loss costs something.</summary>
    public static bool IsBroken(SqliteException ex) => Is(ex) && ex.SqliteErrorCode != Error;

    /// <summary>Renames the file and returns its new name. Null: it could not be moved, so nothing may be written in its place.</summary>
    public static string? PutAside(string path)
    {
        try
        {
            var name = $"{Path.GetFileNameWithoutExtension(path)}.damaged-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}{Path.GetExtension(path)}";
            foreach (var suffix in new[] { "-wal", "-shm" }) File.Delete(path + suffix);
            if (File.Exists(path)) File.Move(path, Path.Combine(Path.GetDirectoryName(path)!, name));
            return name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
