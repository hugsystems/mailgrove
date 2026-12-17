using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Mailgrove.Localization;

namespace Mailgrove.OutlookAddin
{
    /// <summary>
    /// Picks the language of the add-in. The Mailgrove setting (<c>ui.language</c> in settings.json: "system", "en" or "de") wins.
    /// With "system" the language of Office's user interface decides (<c>LanguageSettings.LanguageID(msoLanguageIDUI)</c>), and
    /// Windows' display language is the fallback. Never throws.
    /// </summary>
    internal static class AddinLanguage
    {
        private const int MsoLanguageIdUi = 2;
        private static readonly Regex UiLanguageSetting = new Regex("\"ui\"\\s*:\\s*\\{[^}]*?\"language\"\\s*:\\s*\"([A-Za-z-]*)\"", RegexOptions.Compiled);

        public static void Apply(object? application, string? settingsPath = null)
        {
            try
            {
                var setting = ReadSetting(settingsPath);
                Loc.Apply(setting, setting == Mailgrove.Localization.UiLanguage.System ? OfficeCulture(application) : null);
            }
            catch (Exception) { /* keep the default: Windows' display language */ }
        }

        /// <summary>The <c>ui.language</c> value of settings.json, or "system".</summary>
        internal static string ReadSetting(string? settingsPath = null)
        {
            try
            {
                var path = settingsPath ?? DefaultSettingsPath();
                if (!File.Exists(path)) return Mailgrove.Localization.UiLanguage.System;
                var m = UiLanguageSetting.Match(File.ReadAllText(path));
                return m.Success ? Mailgrove.Localization.UiLanguage.Normalize(m.Groups[1].Value) : Mailgrove.Localization.UiLanguage.System;
            }
            catch (Exception) { return Mailgrove.Localization.UiLanguage.System; }
        }

        private static string DefaultSettingsPath()
        {
            var dir = Environment.GetEnvironmentVariable("MAILGROVE_DATA_DIR");
            if (string.IsNullOrWhiteSpace(dir)) dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mailgrove");
            return Path.Combine(dir, "settings.json");
        }

        /// <summary>The culture of Office's UI language, or null if Office does not answer.</summary>
        internal static CultureInfo? OfficeCulture(object? application)
        {
            try
            {
                if (application == null) return null;
                dynamic app = application;
                int lcid = app.LanguageSettings.LanguageID(MsoLanguageIdUi);
                return lcid > 0 ? CultureInfo.GetCultureInfo(lcid) : null;
            }
            catch (Exception) { return null; }
        }
    }
}
