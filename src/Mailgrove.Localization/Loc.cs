using System;
using System.Globalization;
using System.Resources;
using System.Threading;

namespace Mailgrove.Localization
{
    /// <summary>
    /// Typed access to the shared UI texts. <see cref="Get(string)"/> reads Messages.resx (English, neutral) or Messages.de.resx.
    /// Log files do not use this class: they stay English so that support can read them.
    /// </summary>
    public static class Loc
    {
        private static readonly ResourceManager MessageResources = new ResourceManager("Mailgrove.Localization.Resources.Messages", typeof(Loc).Assembly);
        private static readonly ResourceManager AddinResources = new ResourceManager("Mailgrove.Localization.Resources.Addin", typeof(Loc).Assembly);
        private static CultureInfo? _culture;
        private static readonly AsyncLocal<CultureInfo?> Scoped = new AsyncLocal<CultureInfo?>();

        /// <summary>
        /// The language of all texts and the format provider for numbers, dates and sizes. Defaults to the Windows display language
        /// (see <see cref="UiLanguage.Resolve"/>); <see cref="Apply"/> sets it from the user's setting.
        /// </summary>
        public static CultureInfo Culture
        {
            get => Scoped.Value ?? Volatile.Read(ref _culture) ?? UiLanguage.Resolve(null);
            set => Volatile.Write(ref _culture, value);
        }

        /// <summary>Applies the language setting for this process (app, agent, add-in) and makes it the default culture of all threads.</summary>
        public static void Apply(string? setting, CultureInfo? systemUi = null)
        {
            var culture = UiLanguage.Resolve(setting, systemUi);
            Culture = culture;
            CultureInfo.DefaultThreadCurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }

        /// <summary>
        /// Uses the language of <paramref name="setting"/> ("en", "de" or "system") for the current logical call context only, until the result is disposed.
        /// For tests and for code that must render a text in a specific language without touching the process-wide setting.
        /// </summary>
        public static IDisposable Scope(string? setting, CultureInfo? systemUi = null)
        {
            var previous = Scoped.Value;
            Scoped.Value = UiLanguage.Resolve(setting, systemUi);
            return new Restore(() => Scoped.Value = previous);
        }

        private sealed class Restore : IDisposable
        {
            private readonly Action _action;
            public Restore(Action action) { _action = action; }
            public void Dispose() { _action(); }
        }

        public static bool IsGerman => UiLanguage.IsGerman(Culture);

        /// <summary>The text for a key of Messages.resx in the current language. An unknown key shows as "[key]" instead of crashing.</summary>
        public static string Get(string key) => MessageResources.GetString(key, Culture) ?? "[" + key + "]";

        /// <summary>Like <see cref="Get(string)"/> with <c>{0}</c>, <c>{1}</c> placeholders, formatted with the current culture.</summary>
        public static string Format(string key, params object?[] args) => string.Format(Culture, Get(key), args);

        /// <summary>Picks <c>key.One</c> for 1 and <c>key.Other</c> otherwise; <c>{0}</c> is the number, <c>{1}</c>… are the extra arguments.</summary>
        public static string Plural(string key, long count, params object?[] more)
        {
            var args = new object?[more.Length + 1];
            args[0] = count;
            Array.Copy(more, 0, args, 1, more.Length);
            return string.Format(Culture, Get(count == 1 ? key + ".One" : key + ".Other"), args);
        }

        /// <summary>Texts of the Outlook add-in (Addin.resx), same rules as <see cref="Get(string)"/>.</summary>
        public static string Addin(string key) => AddinResources.GetString(key, Culture) ?? "[" + key + "]";

        public static string AddinFormat(string key, params object?[] args) => string.Format(Culture, Addin(key), args);

        /// <summary>All keys of a resource (for the tests that compare the languages).</summary>
        public static ResourceManager Resources(bool addin) => addin ? AddinResources : MessageResources;
    }
}
