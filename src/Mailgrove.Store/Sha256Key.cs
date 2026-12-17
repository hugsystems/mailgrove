using System.Buffers.Binary;

namespace Mailgrove.Store;

/// <summary>Compact 32-byte key for a SHA-256 hash (keeps the in-memory lookup small for millions of mails).</summary>
internal readonly record struct Sha256Key(ulong A, ulong B, ulong C, ulong D)
{
    /// <summary>Parses 64 hex characters (either case).</summary>
    public static bool TryParse(string? hex, out Sha256Key key)
    {
        key = default;
        if (hex is null || hex.Length != 64) return false;
        foreach (var c in hex)
            if (!char.IsAsciiHexDigit(c)) return false;
        key = FromBytes(Convert.FromHexString(hex));
        return true;
    }

    public static Sha256Key FromBytes(ReadOnlySpan<byte> hash) => new(
        BinaryPrimitives.ReadUInt64LittleEndian(hash[..8]),
        BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(8, 8)),
        BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(16, 8)),
        BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(24, 8)));

    /// <summary>Lower-case hex form.</summary>
    public string ToHex()
    {
        Span<byte> buf = stackalloc byte[32];
        BinaryPrimitives.WriteUInt64LittleEndian(buf[..8], A);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(8, 8), B);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(16, 8), C);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(24, 8), D);
        return Convert.ToHexString(buf).ToLowerInvariant();
    }

    public override string ToString() => ToHex();
}
