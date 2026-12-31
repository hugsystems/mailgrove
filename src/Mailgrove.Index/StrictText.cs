using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace Mailgrove.Index;

/// <summary>
/// Decoding without loss, for comparing messages. A normal decoder puts something in place of what it does not know ("?", a dot, U+FFFD) or drops it, so that two different
/// messages can look the same. Here the answer is then "not possible", and the caller compares the bytes.
/// </summary>
internal static class StrictText
{
    static StrictText() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>The text of these bytes, or null when the charset is not known or the text does not lead back to exactly these bytes.</summary>
    public static string? Decode(byte[] bytes, string? charset)
    {
        try
        {
            var encoding = Encoding.GetEncoding(string.IsNullOrWhiteSpace(charset) ? "us-ascii" : charset.Trim(), EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            var text = encoding.GetString(bytes);
            return encoding.GetBytes(text).AsSpan().SequenceEqual(bytes) ? text : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return null; }   // an unknown charset, or bytes it does not have
    }

    private static readonly Regex EncodedWord = new(@"=\?([^?*\s]+)(?:\*[^?\s]*)?\?([bBqQ])\?([^?]*)\?=", RegexOptions.Compiled);

    /// <summary>The bytes of a header as they are written; every byte is one character.</summary>
    public static string Raw(Header header) => ContentPrinter.Collapse(Encoding.Latin1.GetString(header.RawValue));

    /// <summary>The decoded value of the header says everything that its bytes say.</summary>
    public static bool IsLossless(Header header)
    {
        var bytes = header.RawValue;
        if (bytes.Any(b => b >= 0x80) && Decode(bytes, "utf-8") is null) return false;
        var raw = Encoding.Latin1.GetString(bytes);
        if (header.Id is HeaderId.ContentType or HeaderId.ContentDisposition && Regex.IsMatch(raw, @"\*\d*\*?\s*=")) return false;   // names in pieces or with a charset of their own (RFC 2231)
        var words = EncodedWord.Matches(raw);
        return words.Count == raw.Split("=?").Length - 1 && words.All(w => Payload(w.Groups[2].Value, w.Groups[3].Value) is { } payload && Decode(payload, w.Groups[1].Value) is not null);
    }

    private const string Quoted = "\"(?:\\\\.|[^\"\\\\])*\"";
    private static readonly Regex ParameterList = new("^[^\\s;=\"]+ ?(?:; ?(?:[^\\s;=\"]+ ?= ?(?:" + Quoted + "|[^\\s;\"]+) ?)?)*$", RegexOptions.NonBacktracking);
    private static readonly Regex QuotedText = new(Quoted, RegexOptions.NonBacktracking), ParameterName = new("; ?([^\\s;=]+) ?=", RegexOptions.Compiled);

    /// <summary>"value; name=value; name=value" with every name once and nothing else.</summary>
    public static bool IsPlainParameterList(Header header)
    {
        var raw = Raw(header);
        if (!ParameterList.IsMatch(raw)) return false;
        var names = ParameterName.Matches(QuotedText.Replace(raw, "\"\"")).Select(m => m.Groups[1].Value.ToLowerInvariant()).ToList();
        return names.Distinct().Count() == names.Count;
    }

    private static byte[]? Payload(string encoding, string text)
    {
        if (encoding is "b" or "B")
        {
            try { return Convert.FromBase64String(text); } catch (FormatException) { return null; }
        }
        var bytes = new List<byte>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '_') bytes.Add((byte)' ');
            else if (text[i] != '=') bytes.Add((byte)text[i]);
            else if (i + 2 < text.Length && char.IsAsciiHexDigit(text[i + 1]) && char.IsAsciiHexDigit(text[i + 2])) { bytes.Add(Convert.ToByte(text.Substring(i + 1, 2), 16)); i += 2; }
            else return null;
        }
        return bytes.ToArray();
    }

    /// <summary>The decoded content of the part says everything that its encoded text says. Base64 decoders skip what is not base64; UUEncode has text around the content.</summary>
    public static bool IsWellEncoded(MimePart part)
    {
        if (part.ContentTransferEncoding == ContentEncoding.UUEncode) return false;
        if (part.ContentTransferEncoding != ContentEncoding.Base64) return true;
        long digits = 0, ends = 0;
        foreach (var c in Encoded(part))
        {
            if (c is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') continue;
            if (c == (byte)'=') { ends++; continue; }
            if (ends > 0 || !(char.IsAsciiLetterOrDigit((char)c) || c is (byte)'+' or (byte)'/')) return false;
            digits++;
        }
        return ends <= 2 && (digits + ends) % 4 == 0;
    }

    /// <summary>Hash of the encoded text, without the line ends.</summary>
    public static string RawHash(MimePart part) =>
        Convert.ToHexString(SHA256.HashData(Encoded(part).Where(c => c is not ((byte)'\r' or (byte)'\n')).ToArray())).ToLowerInvariant();

    private static IEnumerable<byte> Encoded(MimePart part)
    {
        if (part.Content?.Stream is not { } stream) yield break;
        stream.Position = 0;
        var buffer = new byte[81920];
        for (int read; (read = stream.Read(buffer)) > 0;)
            for (var i = 0; i < read; i++) yield return buffer[i];
        stream.Position = 0;
    }
}
