using System.Globalization;
using System.Reflection;
using System.Xml.Linq;
using Mailgrove.Localization;

namespace Mailgrove.App.Helpers;

/// <summary>
/// Typed access to the UI texts of the app in the current language. The texts live in <c>Strings\en-US\Resources.resw</c> (neutral, English)
/// and <c>Strings\de-DE\Resources.resw</c>. XAML uses them through <c>x:Uid</c> (MRT Core); code reads the same files through this class,
/// which keeps view models and their tests free of WinUI types. Text that comes from the shared libraries uses <see cref="Loc"/> instead.
/// An unknown key shows as "[key]" and is caught by the resource tests.
/// </summary>
public static class L10n
{
    private static readonly Dictionary<string, Dictionary<string, string>> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    /// <summary>The text for <paramref name="key"/>; German when the current language is German, English otherwise.</summary>
    public static string Get(string key)
    {
        var language = Loc.IsGerman ? "de-DE" : "en-US";
        if (Table(language).TryGetValue(key, out var text)) return text;
        if (language != "en-US" && Table("en-US").TryGetValue(key, out text)) return text;
        return "[" + key + "]";
    }

    /// <summary>Like <see cref="Get"/> with <c>{0}</c>, <c>{1}</c> placeholders, formatted with the current culture.</summary>
    public static string Format(string key, params object?[] args) => string.Format(Loc.Culture, Get(key), args);

    /// <summary>Picks <c>key.One</c> for 1 and <c>key.Other</c> otherwise; <c>{0}</c> is the number, formatted with the current culture.</summary>
    public static string Plural(string key, long count, params object?[] more)
    {
        var args = new object?[more.Length + 1];
        args[0] = count;
        Array.Copy(more, 0, args, 1, more.Length);
        return string.Format(Loc.Culture, Get(count == 1 ? key + ".One" : key + ".Other"), args);
    }

    /// <summary>All keys of a language (for the tests that compare the languages).</summary>
    public static IReadOnlyDictionary<string, string> Keys(string language) => Table(language);

    private static Dictionary<string, string> Table(string language)
    {
        lock (Gate)
        {
            if (Cache.TryGetValue(language, out var table)) return table;
            table = new Dictionary<string, string>(StringComparer.Ordinal);
            var assembly = typeof(L10n).Assembly;
            using var stream = assembly.GetManifestResourceStream("Strings." + language + ".Resources.resw");
            if (stream is not null)
                foreach (var data in XDocument.Load(stream).Root!.Elements("data"))
                    table[(string)data.Attribute("name")!] = (string?)data.Element("value") ?? "";
            Cache[language] = table;
            return table;
        }
    }
}
