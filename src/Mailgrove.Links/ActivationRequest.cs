using System;
using System.Collections.Generic;
using System.Text;

namespace Mailgrove.Links
{
    /// <summary>
    /// What a start or a redirected start of the app asks for: a search link (mailgrove://...) and/or --search "text".
    /// The same parser serves the first instance (process arguments) and later instances (arguments redirected by the
    /// Windows App SDK). Invalid links are ignored, never executed.
    /// </summary>
    public sealed class ActivationRequest
    {
        private ActivationRequest(SearchLink? link, string? searchText, bool tray, bool ignoredInvalidLink)
        {
            Link = link; SearchText = searchText; Tray = tray; IgnoredInvalidLink = ignoredInvalidLink;
        }

        /// <summary>Valid link from the arguments (an empty link means: just show the window).</summary>
        public SearchLink? Link { get; }
        /// <summary>Text of --search.</summary>
        public string? SearchText { get; }
        /// <summary>--tray: start hidden in the notification area.</summary>
        public bool Tray { get; }
        /// <summary>A token looked like our link but did not parse.</summary>
        public bool IgnoredInvalidLink { get; }

        public bool HasWork { get { return Link != null || SearchText != null; } }

        /// <summary>The request as one link (the link wins over --search), or null if there is none.</summary>
        public SearchLink? ToSearchLink()
        {
            if (Link != null) return Link;
            if (SearchText != null) return new SearchLink { Query = SearchText };
            return null;
        }

        public static ActivationRequest Parse(IReadOnlyList<string> args)
        {
            SearchLink? link = null;
            string? search = null;
            var tray = false; var ignored = false;
            var prefix = AppIdentity.ProtocolScheme + "://";
            for (var i = 0; i < args.Count; i++)
            {
                var a = args[i] ?? "";
                if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    if (link == null && SearchLinks.TryParse(a, out var parsed)) link = parsed;
                    else if (link == null) ignored = true;
                }
                else if (string.Equals(a, "--search", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        var text = SearchLinks.Cap(SearchLinks.Sanitize(args[++i]), SearchLinks.MaxQueryLength);
                        if (search == null && text.Length > 0) search = text;
                    }
                }
                else if (string.Equals(a, AppIdentity.AutostartTrayArgument, StringComparison.OrdinalIgnoreCase)) tray = true;
            }
            return new ActivationRequest(link, search, tray, ignored);
        }

        /// <summary>Parses a whole command line (or the argument string of a redirected activation).</summary>
        public static ActivationRequest ParseCommandLine(string? commandLine)
        {
            return Parse(SplitCommandLine(commandLine));
        }

        /// <summary>Splits a command line with the rules of CommandLineToArgvW (quotes, backslashes before quotes).</summary>
        public static string[] SplitCommandLine(string? commandLine)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(commandLine)) return result.ToArray();
            var sb = new StringBuilder();
            var inQuotes = false; var hasToken = false;
            var i = 0; var n = commandLine!.Length;
            while (i < n)
            {
                var c = commandLine[i];
                if (c == '\\')
                {
                    var slashes = 0;
                    while (i < n && commandLine[i] == '\\') { slashes++; i++; }
                    if (i < n && commandLine[i] == '"')
                    {
                        sb.Append('\\', slashes / 2);
                        if (slashes % 2 == 1) { sb.Append('"'); i++; }
                        // an even number of backslashes: the quote is handled by the next loop round
                    }
                    else sb.Append('\\', slashes);
                    hasToken = true;
                    continue;
                }
                if (c == '"') { inQuotes = !inQuotes; hasToken = true; i++; continue; }
                if ((c == ' ' || c == '\t') && !inQuotes)
                {
                    if (hasToken) { result.Add(sb.ToString()); sb.Clear(); hasToken = false; }
                    i++;
                    continue;
                }
                sb.Append(c); hasToken = true; i++;
            }
            if (hasToken) result.Add(sb.ToString());
            return result.ToArray();
        }
    }
}
