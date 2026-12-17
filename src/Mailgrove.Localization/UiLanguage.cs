using System;
using System.Globalization;

namespace Mailgrove.Localization
{
    /// <summary>
    /// Which language the user interface uses. The setting (<c>ui.language</c> in settings.json) is "system" (default), "en" or "de" (culture names such as "en-US" or "de-AT" count as "en" and "de").
    /// "system" follows the Windows display language: German for every <c>de-*</c> culture, English for everything else.
    /// </summary>
    public static class UiLanguage
    {
        public const string System = "system";
        public const string English = "en";
        public const string German = "de";

        /// <summary>Maps an unknown or empty setting to "system".</summary>
        public static string Normalize(string? setting)
        {
            var s = (setting ?? "").Trim().ToLowerInvariant();
            // A culture name ("en-US", "de-AT") is accepted as well: --lang en-US must switch the UI.
            if (s == English || s.StartsWith(English + "-", StringComparison.Ordinal)) return English;
            if (s == German || s.StartsWith(German + "-", StringComparison.Ordinal)) return German;
            return System;
        }

        /// <summary>
        /// The culture the UI texts and all number, date and size formats use.
        /// An explicit "en" or "de" wins over the system language. With "system", a German system culture (de-AT, de-CH, ...) is kept,
        /// an English one (en-GB, ...) is kept too, and every other language falls back to English (en-US).
        /// </summary>
        public static CultureInfo Resolve(string? setting, CultureInfo? systemUi = null)
        {
            switch (Normalize(setting))
            {
                case English: return CultureInfo.GetCultureInfo("en-US");
                case German: return CultureInfo.GetCultureInfo("de-DE");
            }
            var system = systemUi ?? CultureInfo.CurrentUICulture;
            var language = system.TwoLetterISOLanguageName;
            if (language == "de" || language == "en") return system.IsNeutralCulture ? CultureInfo.GetCultureInfo(language == "de" ? "de-DE" : "en-US") : system;
            return CultureInfo.GetCultureInfo("en-US");
        }

        public static bool IsGerman(CultureInfo culture) => culture.TwoLetterISOLanguageName == "de";
    }
}
