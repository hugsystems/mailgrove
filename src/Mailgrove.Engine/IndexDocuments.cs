using System.Security.Cryptography;
using Mailgrove.Contracts;
using Mailgrove.Localization;

namespace Mailgrove.Engine;

/// <summary>Builds the index document of an archived message from the archive.</summary>
internal static class IndexDocuments
{
    /// <summary>What the journal knows about a message, for one whose content is damaged: it stays visible, but its text cannot be found and it cannot be opened.</summary>
    public static IndexDocument HeaderOnly(string sha256, MessageEnvelope envelope, string packId) => new(new ArchivedMessage(sha256, envelope.Size ?? 0, envelope, packId), "", "");

    /// <summary>Throws when the message cannot be read, also when its bytes are not the ones that were archived. One that cannot be parsed is indexed with its header data; <paramref name="onProblem"/> hears why.</summary>
    public static async Task<IndexDocument> BuildAsync(IArchiveStore store, IMessageParser parser, string sha256, MessageEnvelope envelope, string packId, ILog log,
        Action<Exception>? onProblem, CancellationToken ct)
    {
        await using var stream = await store.OpenAsync(sha256, ct);
        if (stream.CanSeek && sha256.Length == 64)
        {
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
            if (hash != sha256) throw new InvalidDataException(Loc.Get("Index.Damaged"));
            stream.Position = 0;
        }
        var archived = new ArchivedMessage(sha256, stream.CanSeek ? stream.Length : 0, envelope, packId);
        try
        {
            var parsed = parser.Parse(stream, envelope.Format, envelope);
            var names = string.Join(' ', parsed.Attachments.Select(a => a.FileName));
            var text = await AttachmentIndexText.ExtractAsync(parser, stream, envelope.Format, log, sha256, ct);
            return new IndexDocument(archived, parsed.TextBody, AttachmentIndexText.Combine(names, text)) { DeliveredTo = parsed.DeliveredTo };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            onProblem?.Invoke(ex);
            return new IndexDocument(archived, "", "");
        }
    }
}
