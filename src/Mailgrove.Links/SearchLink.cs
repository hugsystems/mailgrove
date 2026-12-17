namespace Mailgrove.Links
{
    /// <summary>
    /// Parameters of a search link. All values are plain data: they are never interpreted as code.
    /// All properties null/empty means "just open the archive".
    /// </summary>
    public sealed class SearchLink
    {
        /// <summary>Free text (q).</summary>
        public string? Query { get; set; }
        /// <summary>Sender address or name (from).</summary>
        public string? From { get; set; }
        public string? Subject { get; set; }
        /// <summary>Archive account id (account).</summary>
        public string? Account { get; set; }
        /// <summary>Internet message id (messageId).</summary>
        public string? MessageId { get; set; }

        public bool IsEmpty =>
            string.IsNullOrWhiteSpace(Query) && string.IsNullOrWhiteSpace(From) && string.IsNullOrWhiteSpace(Subject) &&
            string.IsNullOrWhiteSpace(Account) && string.IsNullOrWhiteSpace(MessageId);
    }
}
