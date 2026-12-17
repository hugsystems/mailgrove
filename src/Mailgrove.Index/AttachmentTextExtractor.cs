using System.IO.Compression;
using System.Text;
using System.Xml;
using UglyToad.PdfPig;

namespace Mailgrove.Index;

/// <summary>
/// Text from attachments for the full-text index: TXT/CSV and similar, HTML, PDF (PdfPig, Apache-2.0),
/// DOCX/XLSX/PPTX (ZIP + XML from the framework, no extra package). Static and thread-safe.
/// </summary>
public static class AttachmentTextExtractor
{
    /// <summary>Attachments larger than this (decoded) are not read.</summary>
    public const long MaxAttachmentBytes = 20L * 1024 * 1024;
    /// <summary>Upper bound for the extracted text of one message (characters).</summary>
    public const int MaxTextCharsPerMessage = 2 * 1024 * 1024;
    /// <summary>Time limit per file.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> PlainText = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".csv", ".tsv", ".log", ".md", ".json", ".xml", ".ini", ".cfg", ".yaml", ".yml", ".rtf", ".ics", ".vcf", ".eml.txt" };

    static AttachmentTextExtractor() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private enum Kind { None, Text, Html, Pdf, Docx, Xlsx, Pptx }

    public static bool IsSupported(string? fileName, string? mimeType) => Detect(fileName, mimeType) != Kind.None;

    private static Kind Detect(string? fileName, string? mime)
    {
        var ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
        switch (ext)
        {
            case ".pdf": return Kind.Pdf;
            case ".docx" or ".docm": return Kind.Docx;
            case ".xlsx" or ".xlsm": return Kind.Xlsx;
            case ".pptx" or ".pptm": return Kind.Pptx;
            case ".html" or ".htm" or ".xhtml": return Kind.Html;
        }
        if (PlainText.Contains(ext)) return ext == ".rtf" ? Kind.None : Kind.Text;   // RTF: control words would pollute the index
        if (ext.Length > 0) return Kind.None;                                         // a known other extension wins over the mime type

        return (mime ?? "").ToLowerInvariant() switch
        {
            "application/pdf" => Kind.Pdf,
            "text/plain" or "text/csv" or "text/tab-separated-values" => Kind.Text,
            "text/html" => Kind.Html,
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => Kind.Docx,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => Kind.Xlsx,
            "application/vnd.openxmlformats-officedocument.presentationml.presentation" => Kind.Pptx,
            _ => Kind.None,
        };
    }

    /// <summary>
    /// Text of one attachment, at most <paramref name="maxChars"/> characters. Throws for broken files
    /// (the caller records the problem and goes on). Returns "" for unsupported types.
    /// </summary>
    public static string Extract(string? fileName, string? mimeType, byte[] data, int maxChars, CancellationToken ct)
    {
        if (maxChars <= 0) return "";
        if (data.LongLength > MaxAttachmentBytes) throw new InvalidDataException("Attachment larger than 20 MB");
        var kind = Detect(fileName, mimeType);
        var sb = new StringBuilder();
        switch (kind)
        {
            case Kind.None: return "";
            case Kind.Text: sb.Append(Trim(DecodeText(data), maxChars)); break;
            case Kind.Html: sb.Append(Trim(HtmlText.Extract(DecodeText(data)), maxChars)); break;
            case Kind.Pdf: ReadPdf(data, sb, maxChars, ct); break;
            case Kind.Docx: ReadDocx(data, sb, maxChars, ct); break;
            case Kind.Xlsx: ReadXlsx(data, sb, maxChars, ct); break;
            case Kind.Pptx: ReadPptx(data, sb, maxChars, ct); break;
        }
        return sb.ToString();
    }

    /// <summary>
    /// <see cref="Extract"/> with a time limit. A reader that does not react to cancellation is abandoned (its thread ends
    /// with the file); the caller gets a <see cref="TimeoutException"/> and moves on.
    /// </summary>
    public static async Task<string> ExtractWithTimeoutAsync(string? fileName, string? mimeType, byte[] data, int maxChars, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var work = Task.Run(() => Extract(fileName, mimeType, data, maxChars, cts.Token), cts.Token);
        try
        {
            return await work.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            cts.Cancel();
            _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);   // observe the late failure
            throw new TimeoutException($"Time limit ({timeout.TotalSeconds:F0} s) exceeded");
        }
    }

    // ------------------------------------------------------------------ text

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max];

    private static string DecodeText(byte[] data)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) return Encoding.UTF8.GetString(data, 3, data.Length - 3);
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE) return Encoding.Unicode.GetString(data, 2, data.Length - 2);
        if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(data); }
        catch (DecoderFallbackException) { return Encoding.GetEncoding(1252).GetString(data); }
    }

    // ------------------------------------------------------------------ PDF

    private static void ReadPdf(byte[] data, StringBuilder sb, int max, CancellationToken ct)
    {
        using var doc = PdfDocument.Open(data, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
        foreach (var page in doc.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            Append(sb, page.Text, max);
            if (sb.Length >= max) return;
        }
    }

    // ------------------------------------------------------------------ Office (OpenXML)

    private static void ReadDocx(byte[] data, StringBuilder sb, int max, CancellationToken ct)
    {
        using var zip = Open(data);
        var parts = zip.Entries
            .Where(e => e.FullName == "word/document.xml" || IsNumbered(e.FullName, "word/header", ".xml") || IsNumbered(e.FullName, "word/footer", ".xml")
                        || e.FullName is "word/footnotes.xml" or "word/endnotes.xml" or "word/comments.xml")
            .OrderBy(e => e.FullName == "word/document.xml" ? 0 : 1).ThenBy(e => e.FullName, StringComparer.Ordinal);
        foreach (var e in parts)
        {
            ReadRuns(e, "t", "p", sb, max, ct);
            if (sb.Length >= max) return;
        }
    }

    private static void ReadPptx(byte[] data, StringBuilder sb, int max, CancellationToken ct)
    {
        using var zip = Open(data);
        var slides = zip.Entries
            .Where(e => IsNumbered(e.FullName, "ppt/slides/slide", ".xml") || IsNumbered(e.FullName, "ppt/notesSlides/notesSlide", ".xml"))
            .OrderBy(e => e.FullName.Contains("notesSlide") ? 1 : 0).ThenBy(e => NumberOf(e.FullName)).Take(1000);
        foreach (var e in slides)
        {
            ReadRuns(e, "t", "p", sb, max, ct);
            if (sb.Length >= max) return;
        }
    }

    private static void ReadXlsx(byte[] data, StringBuilder sb, int max, CancellationToken ct)
    {
        using var zip = Open(data);
        // Text cells live in the shared string table; inline strings (t="inlineStr") sit in the sheets.
        if (zip.GetEntry("xl/sharedStrings.xml") is { } shared) ReadRuns(shared, "t", "si", sb, max, ct);
        foreach (var e in zip.Entries.Where(e => IsNumbered(e.FullName, "xl/worksheets/sheet", ".xml")).OrderBy(e => NumberOf(e.FullName)).Take(200))
        {
            if (sb.Length >= max) return;
            ReadRuns(e, "t", "is", sb, max, ct, onlyInside: "is");
        }
    }

    private static ZipArchive Open(byte[] data) => new(new MemoryStream(data, writable: false), ZipArchiveMode.Read);

    private static bool IsNumbered(string name, string prefix, string suffix) =>
        name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
        && name[prefix.Length..^suffix.Length].All(char.IsDigit);

    private static int NumberOf(string name)
    {
        var digits = new string(name.Where(char.IsDigit).ToArray());
        return int.TryParse(digits, out var n) ? n : 0;
    }

    /// <summary>
    /// Streams the XML part: text of every <paramref name="textElement"/>, a space after each <paramref name="blockElement"/>.
    /// Never loads the whole part; stops at the character limit (also protects against decompression bombs).
    /// </summary>
    private static void ReadRuns(ZipArchiveEntry entry, string textElement, string blockElement, StringBuilder sb, int max, CancellationToken ct, string? onlyInside = null)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            CheckCharacters = false,
        };
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, settings);
        var insideText = 0;
        var depthInside = 0;
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    if (onlyInside is not null && reader.LocalName == onlyInside && !reader.IsEmptyElement) depthInside++;
                    if (reader.LocalName == textElement && !reader.IsEmptyElement && (onlyInside is null || depthInside > 0)) insideText++;
                    break;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace:
                    if (insideText > 0)
                    {
                        // Runs of one paragraph are glued together (Word splits words into runs); blocks are separated below.
                        var room = max - sb.Length;
                        var v = reader.Value;
                        sb.Append(v.Length <= room ? v : v[..room]);
                        if (sb.Length >= max) return;
                    }
                    break;
                case XmlNodeType.EndElement:
                    if (reader.LocalName == textElement && insideText > 0) insideText--;
                    if (reader.LocalName == blockElement) sb.Append(' ');
                    if (onlyInside is not null && reader.LocalName == onlyInside) depthInside = Math.Max(0, depthInside - 1);
                    break;
            }
        }
    }

    private static void Append(StringBuilder sb, string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return;
        var room = max - sb.Length;
        if (room <= 0) return;
        sb.Append(text.Length <= room ? text : text[..room]);
        if (sb.Length < max) sb.Append(' ');
    }
}
