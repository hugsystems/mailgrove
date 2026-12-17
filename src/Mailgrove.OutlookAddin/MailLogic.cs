using System;
using System.Text.RegularExpressions;

namespace Mailgrove.OutlookAddin
{
    /// <summary>Access to the properties of one mail, wrapped so it can be faked. Dispose releases COM objects.</summary>
    internal interface IMailItemData : IDisposable
    {
        string? SenderEmailType { get; }
        string? SenderEmailAddress { get; }
        string? SenderName { get; }
        string? Subject { get; }
        string? ConversationTopic { get; }
        /// <summary>PrimarySmtpAddress of the Exchange user behind the sender, or null.</summary>
        string? GetExchangePrimarySmtp();
        /// <summary>SMTP address via MAPI property (PR_SENDER_SMTP_ADDRESS), or null.</summary>
        string? GetPropertyAccessorSmtp();
    }

    internal static class SubjectNormalizer
    {
        // AW: / RE: / WG: / FW: / FWD:, also Re[2]:, repeated and in any case.
        private static readonly Regex Prefixes = new Regex(@"^\s*(?:(?:aw|re|wg|fw|fwd)(?:\[\d+\])?\s*:\s*)+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static string StripPrefixes(string? subject)
        {
            if (string.IsNullOrWhiteSpace(subject)) return "";
            return Prefixes.Replace(subject!, "").Trim();
        }
    }

    internal static class SenderResolver
    {
        /// <summary>
        /// SMTP address of the sender. For Exchange senders (type EX) the stored address is an X.500 path,
        /// so the SMTP address is taken from the Exchange user or a MAPI property. Last resort: display name.
        /// </summary>
        public static string? Resolve(IMailItemData mail)
        {
            var isSmtp = string.Equals((mail.SenderEmailType ?? "").Trim(), "SMTP", StringComparison.OrdinalIgnoreCase);
            if (isSmtp && LooksLikeAddress(mail.SenderEmailAddress)) return mail.SenderEmailAddress!.Trim();

            var viaExchange = mail.GetExchangePrimarySmtp();
            if (LooksLikeAddress(viaExchange)) return viaExchange!.Trim();
            var viaProperty = mail.GetPropertyAccessorSmtp();
            if (LooksLikeAddress(viaProperty)) return viaProperty!.Trim();
            if (!isSmtp && LooksLikeAddress(mail.SenderEmailAddress)) return mail.SenderEmailAddress!.Trim();

            return string.IsNullOrWhiteSpace(mail.SenderName) ? null : mail.SenderName!.Trim();
        }

        private static bool LooksLikeAddress(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            var t = s!.Trim();
            return t.IndexOf('@') > 0 && t.IndexOf(' ') < 0 && !t.StartsWith("/", StringComparison.Ordinal);
        }
    }
}
