using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Mailgrove.Links
{
    /// <summary>Builds and parses links like mailgrove://search?q=...&amp;from=...&amp;subject=...&amp;account=...&amp;messageId=...</summary>
    public static class SearchLinks
    {
        public const int MaxLength = 2000;
        public const int MaxQueryLength = 500;
        public const int MaxFromLength = 320;
        public const int MaxSubjectLength = 300;
        public const int MaxAccountLength = 128;
        public const int MaxMessageIdLength = 998;

        private const string HostSearch = "search";
        private const string HostOpen = "open";

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private sealed class Field
        {
            public Field(string name, string? value, int max, bool shortenable)
            {
                Name = name; Max = max; Shortenable = shortenable;
                Value = Cap(Sanitize(value), max);
            }
            public string Name { get; }
            public string Value { get; set; }
            public int Max { get; }
            public bool Shortenable { get; }
            public int EncodedLength => Value.Length == 0 ? 0 : Name.Length + 2 + Uri.EscapeDataString(Value).Length;
        }

        /// <summary>The link that just opens the archive window.</summary>
        public static string BuildOpen() { return AppIdentity.ProtocolScheme + "://" + HostOpen; }

        /// <summary>
        /// Builds a link. Values are sanitized, percent-encoded as UTF-8 and shortened so the whole link
        /// never exceeds <see cref="MaxLength"/> (free text first, then subject, sender, account; the message id last).
        /// </summary>
        public static string Build(SearchLink link)
        {
            if (link == null) throw new ArgumentNullException(nameof(link));
            var fields = new List<Field>
            {
                new Field("q", link.Query, MaxQueryLength, true),
                new Field("from", link.From, MaxFromLength, true),
                new Field("subject", link.Subject, MaxSubjectLength, true),
                new Field("account", link.Account, MaxAccountLength, true),
                new Field("messageId", link.MessageId, MaxMessageIdLength, false),
            };

            var prefix = AppIdentity.ProtocolScheme + "://" + HostSearch;
            while (true)
            {
                var text = Compose(prefix, fields);
                if (text.Length <= MaxLength) return text;

                Field? target = null;
                foreach (var f in fields)
                    if (f.Shortenable && f.Value.Length > 0 && (target == null || f.EncodedLength > target.EncodedLength)) target = f;
                if (target == null)
                {
                    // only the message id is left and it still does not fit: drop it
                    foreach (var f in fields) f.Value = "";
                    return Compose(prefix, fields);
                }

                var excess = text.Length - MaxLength;
                var cut = Math.Max(1, excess / 9); // 9 = worst case encoded size per UTF-16 unit that is not a pair
                target.Value = Cap(target.Value, Math.Max(0, target.Value.Length - cut));
            }
        }

        private static string Compose(string prefix, List<Field> fields)
        {
            var sb = new StringBuilder(prefix);
            var first = true;
            foreach (var f in fields)
            {
                if (f.Value.Length == 0) continue;
                sb.Append(first ? '?' : '&').Append(f.Name).Append('=').Append(Uri.EscapeDataString(f.Value));
                first = false;
            }
            return sb.ToString();
        }

        /// <summary>
        /// Parses a link. Returns false (and null) for anything invalid: wrong scheme or host, links that are too long,
        /// broken percent-encoding, invalid UTF-8, control characters. Unknown parameters are ignored, the first
        /// occurrence of a parameter wins, values are trimmed and capped.
        /// </summary>
        public static bool TryParse(string? url, out SearchLink? link)
        {
            link = null;
            if (url == null) return false;
            url = url.Trim();
            if (url.Length == 0 || url.Length > MaxLength) return false;

            var schemePrefix = AppIdentity.ProtocolScheme + "://";
            if (!url.StartsWith(schemePrefix, StringComparison.OrdinalIgnoreCase)) return false;
            var rest = url.Substring(schemePrefix.Length);

            foreach (var c in rest)
                if (c <= ' ' || c == '\u007f' || c == '"' || c == '<' || c == '>' || c == '\\' || c == '`') return false;

            var hash = rest.IndexOf('#');
            if (hash >= 0) rest = rest.Substring(0, hash);

            string host, query = "";
            var q = rest.IndexOf('?');
            var hostAndPath = q >= 0 ? rest.Substring(0, q) : rest;
            if (q >= 0) query = rest.Substring(q + 1);
            host = hostAndPath.TrimEnd('/');
            if (hostAndPath.Length - host.Length > 1 || host.IndexOf('/') >= 0) return false;

            var isOpen = string.Equals(host, HostOpen, StringComparison.OrdinalIgnoreCase);
            if (!isOpen && !string.Equals(host, HostSearch, StringComparison.OrdinalIgnoreCase)) return false;

            var result = new SearchLink();
            if (!isOpen)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in query.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    var rawKey = eq >= 0 ? pair.Substring(0, eq) : pair;
                    var rawValue = eq >= 0 ? pair.Substring(eq + 1) : "";
                    if (!TryDecode(rawKey, out var key) || !TryDecode(rawValue, out var value)) return false;
                    if (!seen.Add(key)) continue;

                    switch (key.ToLowerInvariant())
                    {
                        case "q": result.Query = Cap(value.Trim(), MaxQueryLength); break;
                        case "from": result.From = Cap(value.Trim(), MaxFromLength); break;
                        case "subject": result.Subject = Cap(value.Trim(), MaxSubjectLength); break;
                        case "account": result.Account = Cap(value.Trim(), MaxAccountLength); break;
                        case "messageid": result.MessageId = Cap(value.Trim(), MaxMessageIdLength); break;
                    }
                }
            }
            link = result;
            return true;
        }

        /// <summary>
        /// Turns the link into the text for the search box of the app (the Text of a SearchQuery).
        /// Sender and subject become quoted terms; quotes are removed from the values so a value can never
        /// end its own term and inject further operators.
        /// </summary>
        public static string ToSearchText(SearchLink link)
        {
            if (link == null) throw new ArgumentNullException(nameof(link));
            var parts = new List<string>();
            var from = Sanitize(link.From).Replace("\"", "").Trim();
            if (from.Length > 0) parts.Add("from:\"" + from + "\"");
            var subject = Sanitize(link.Subject).Replace("\"", "").Trim();
            if (subject.Length > 0) parts.Add("subject:\"" + subject + "\"");
            var q = Sanitize(link.Query);
            if (q.Length > 0) parts.Add(q);
            return string.Join(" ", parts);
        }

        /// <summary>Removes control characters and lone surrogates, collapses nothing else.</summary>
        internal static string Sanitize(string? value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(value!.Length);
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) { sb.Append(c).Append(value[i + 1]); i++; }
                    continue;
                }
                if (char.IsLowSurrogate(c)) continue;
                if (char.IsControl(c)) { sb.Append(' '); continue; }
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        /// <summary>Cuts to max UTF-16 units without leaving half a surrogate pair.</summary>
        internal static string Cap(string value, int max)
        {
            if (value.Length <= max) return value;
            var len = max;
            if (len > 0 && char.IsHighSurrogate(value[len - 1])) len--;
            return value.Substring(0, len).TrimEnd();
        }

        private static bool TryDecode(string raw, out string decoded)
        {
            decoded = "";
            try
            {
                using (var ms = new MemoryStream())
                {
                    var run = new StringBuilder();
                    void Flush()
                    {
                        if (run.Length == 0) return;
                        var b = Encoding.UTF8.GetBytes(run.ToString());
                        ms.Write(b, 0, b.Length);
                        run.Clear();
                    }
                    for (var i = 0; i < raw.Length; i++)
                    {
                        var c = raw[i];
                        if (c == '%')
                        {
                            if (i + 2 >= raw.Length) return false;
                            var h1 = HexValue(raw[i + 1]);
                            var h2 = HexValue(raw[i + 2]);
                            if (h1 < 0 || h2 < 0) return false;
                            Flush();
                            ms.WriteByte((byte)(h1 * 16 + h2));
                            i += 2;
                        }
                        else if (c == '+') { Flush(); ms.WriteByte((byte)' '); }
                        else run.Append(c);
                    }
                    Flush();
                    var text = StrictUtf8.GetString(ms.ToArray());
                    foreach (var ch in text) if (char.IsControl(ch)) return false;
                    decoded = text;
                    return true;
                }
            }
            catch (ArgumentException) { return false; } // invalid UTF-8 / lone surrogate
        }

        private static int HexValue(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }
    }
}
