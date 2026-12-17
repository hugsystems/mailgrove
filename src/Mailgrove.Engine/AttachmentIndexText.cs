using Mailgrove.Contracts;

namespace Mailgrove.Engine;

/// <summary>Wiring: attachment text for the index, when the parser offers it (<see cref="IAttachmentTextSource"/>).</summary>
internal static class AttachmentIndexText
{
    /// <summary>Extracted text, "" if the parser cannot extract or nothing was found. Problems are logged as warnings, never thrown.</summary>
    public static async Task<string> ExtractAsync(IMessageParser parser, Stream content, MessageFormat format, ILog log, string what, CancellationToken ct)
    {
        if (parser is not IAttachmentTextSource source) return "";
        try
        {
            if (content.CanSeek) content.Position = 0;
            var result = await source.ExtractAttachmentTextAsync(content, format, ct);
            foreach (var problem in result.Problems) log.Warn($"{what}: attachment {problem}");
            return result.Text;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn($"{what}: attachment text not readable ({ex.GetType().Name})");
            return "";
        }
        finally
        {
            if (content.CanSeek) content.Position = 0;
        }
    }

    public static string Combine(string names, string text) =>
        string.IsNullOrEmpty(text) ? names : names.Length == 0 ? text : names + "\n" + text;
}
