using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Mailgrove.Localization.Tests;

/// <summary>Every text exists in both languages, every key used in code exists, and no German is hard-coded in src/.</summary>
public class ResourceTests
{
    static readonly string Root = FindRoot();

    static string FindRoot()
    {
        // 1. the repo root embedded at build time (works with the build output outside the tree), 2. an env var, 3. walk up from the output folder
        var embedded = System.Reflection.CustomAttributeExtensions.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(typeof(ResourceTests).Assembly)
            .FirstOrDefault(a => a.Key == "RepoRoot")?.Value;
        foreach (var candidate in new[] { embedded, Environment.GetEnvironmentVariable("MAILGROVE_REPO_ROOT") })
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(Path.Combine(candidate, "Mailgrove.sln"))) return candidate;

        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Mailgrove.sln"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("Mailgrove.sln not found (embedded RepoRoot, MAILGROVE_REPO_ROOT and the walk up from the output folder all failed).");
    }

    static string Src(params string[] parts) => Path.Combine(new[] { Root, "src" }.Concat(parts).ToArray());

    static Dictionary<string, string> ReadResx(string path) =>
        XDocument.Load(path).Root!.Elements("data").ToDictionary(e => (string)e.Attribute("name")!, e => (string?)e.Element("value") ?? "");

    static Dictionary<string, string> ReadResw(string language) => ReadResx(Src("Mailgrove.App", "Strings", language, "Resources.resw"));

    static IEnumerable<string> SourceFiles(params string[] extensions) =>
        Directory.EnumerateFiles(Src(), "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains(@"\bin\") && !f.Contains(@"\obj\") && extensions.Contains(Path.GetExtension(f)));

    [Theory]
    [InlineData("Messages")]
    [InlineData("Addin")]
    public void Library_resx_has_the_same_keys_in_English_and_German_and_no_empty_text(string name)
    {
        var en = ReadResx(Src("Mailgrove.Localization", "Resources", name + ".resx"));
        var de = ReadResx(Src("Mailgrove.Localization", "Resources", name + ".de.resx"));
        Assert.Empty(en.Keys.Except(de.Keys));
        Assert.Empty(de.Keys.Except(en.Keys));
        Assert.Empty(en.Where(kv => kv.Value.Length == 0).Select(kv => kv.Key));
        Assert.Empty(de.Where(kv => kv.Value.Length == 0).Select(kv => kv.Key));
    }

    [Theory]
    [InlineData("Messages")]
    [InlineData("Addin")]
    public void Placeholders_match_between_the_languages(string name)
    {
        var en = ReadResx(Src("Mailgrove.Localization", "Resources", name + ".resx"));
        var de = ReadResx(Src("Mailgrove.Localization", "Resources", name + ".de.resx"));
        AssertSamePlaceholders(en, de);
    }

    [Fact]
    public void App_resw_has_the_same_keys_in_English_and_German_and_the_same_placeholders()
    {
        var en = ReadResw("en-US");
        var de = ReadResw("de-DE");
        Assert.Empty(en.Keys.Except(de.Keys));
        Assert.Empty(de.Keys.Except(en.Keys));
        AssertSamePlaceholders(en, de);
    }

    static void AssertSamePlaceholders(Dictionary<string, string> en, Dictionary<string, string> de)
    {
        static string Ph(string s) => string.Join(",", Regex.Matches(s, @"\{(\d+)[^}]*\}").Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x));
        var bad = en.Where(kv => de.TryGetValue(kv.Key, out var d) && Ph(kv.Value) != Ph(d)).Select(kv => kv.Key).ToList();
        Assert.Empty(bad);
    }

    [Fact]
    public void No_text_forms_a_plural_with_parentheses_and_no_German_text_uses_the_Sie_form()
    {
        var all = new List<(string File, Dictionary<string, string> Texts, bool German)>
        {
            ("Messages", ReadResx(Src("Mailgrove.Localization", "Resources", "Messages.resx")), false),
            ("Messages.de", ReadResx(Src("Mailgrove.Localization", "Resources", "Messages.de.resx")), true),
            ("Addin", ReadResx(Src("Mailgrove.Localization", "Resources", "Addin.resx")), false),
            ("Addin.de", ReadResx(Src("Mailgrove.Localization", "Resources", "Addin.de.resx")), true),
            ("resw en", ReadResw("en-US"), false),
            ("resw de", ReadResw("de-DE"), true),
        };
        var bad = new List<string>();
        foreach (var (file, texts, german) in all)
            foreach (var (key, value) in texts)
            {
                if (Regex.IsMatch(value, @"\w\((s|e|n|en)\)")) bad.Add(file + ": " + key + " uses (s)/(e) for a plural");
                if (german && Regex.IsMatch(value, @"\b(Sie|Ihnen)\b") && !Regex.IsMatch(value, @"\bSie (ist|sind|hat|haben|wird|werden|lässt|bleibt|kann|können|enthält)\b"))
                    bad.Add(file + ": " + key + " addresses the user with Sie");
            }
        Assert.Empty(bad);
    }

    [Fact]
    public void The_GoBD_texts_do_not_use_the_words_the_glossary_keeps_out_of_the_UI()
    {
        var bad = new List<string>();
        foreach (var (file, texts) in new[]
        {
            ("resw en", ReadResw("en-US")), ("resw de", ReadResw("de-DE")),
        })
            foreach (var (key, value) in texts.Where(kv => kv.Key.StartsWith("Gobd.", StringComparison.Ordinal) || kv.Key.StartsWith("Runs.Audit", StringComparison.Ordinal) || kv.Key.StartsWith("Audit.", StringComparison.Ordinal)))
                if (Regex.IsMatch(value, @"\b(hash|Hash|journal|Journal|Prüfprotokoll|audit log)\b")) bad.Add(file + ": " + key);
        Assert.Empty(bad);
    }

    [Fact]
    public void Every_message_key_used_in_code_exists_in_Messages_resx()
    {
        var keys = ReadResx(Src("Mailgrove.Localization", "Resources", "Messages.resx")).Keys.ToHashSet();
        AssertKeysExist(@"Loc\.(?:Get|Format)\(\s*""([A-Za-z0-9_.]+)""", @"Loc\.Plural\(\s*""([A-Za-z0-9_.]+)""", keys, excludeL10n: false);
    }

    [Fact]
    public void Every_add_in_key_used_in_code_exists_in_Addin_resx()
    {
        var keys = ReadResx(Src("Mailgrove.Localization", "Resources", "Addin.resx")).Keys.ToHashSet();
        AssertKeysExist(@"Loc\.Addin(?:Format)?\(\s*""([A-Za-z0-9_.]+)""", null, keys, excludeL10n: false);
    }

    [Fact]
    public void Every_app_key_used_in_code_exists_in_the_resw_files()
    {
        var en = ReadResw("en-US").Keys.ToHashSet();
        var used = new SortedSet<string>();
        var missing = new List<string>();
        foreach (var f in SourceFiles(".cs"))
        {
            var text = File.ReadAllText(f);
            foreach (Match m in Regex.Matches(text, @"L10n\.(?:Get|Format)\(\s*""([A-Za-z0-9_.]+)"""))
                if (!en.Contains(m.Groups[1].Value)) missing.Add(Path.GetFileName(f) + ": " + m.Groups[1].Value);
            foreach (Match m in Regex.Matches(text, @"L10n\.Plural\(\s*""([A-Za-z0-9_.]+)"""))
                foreach (var suffix in new[] { ".One", ".Other" })
                    if (!en.Contains(m.Groups[1].Value + suffix)) missing.Add(Path.GetFileName(f) + ": " + m.Groups[1].Value + suffix);
        }
        Assert.Empty(missing);
    }

    [Fact]
    public void Every_x_Uid_in_XAML_has_at_least_one_resw_entry()
    {
        var en = ReadResw("en-US").Keys.ToList();
        var missing = new List<string>();
        foreach (var f in SourceFiles(".xaml"))
            foreach (Match m in Regex.Matches(File.ReadAllText(f), @"x:Uid=""([A-Za-z0-9_]+)"""))
                if (!en.Any(k => k.StartsWith(m.Groups[1].Value + ".", StringComparison.Ordinal))) missing.Add(Path.GetFileName(f) + ": " + m.Groups[1].Value);
        Assert.Empty(missing);
    }

    static void AssertKeysExist(string simplePattern, string? pluralPattern, HashSet<string> keys, bool excludeL10n)
    {
        var missing = new List<string>();
        foreach (var f in SourceFiles(".cs"))
        {
            var isApp = f.Contains(@"\Mailgrove.App\");
            var text = File.ReadAllText(f);
            foreach (Match m in Regex.Matches(text, simplePattern))
            {
                if (excludeL10n && m.Value.StartsWith("L10n", StringComparison.Ordinal)) continue;
                if (!keys.Contains(m.Groups[1].Value)) missing.Add(Path.GetFileName(f) + ": " + m.Groups[1].Value);
            }
            if (pluralPattern is null) continue;
            foreach (Match m in Regex.Matches(text, pluralPattern))
            {
                if (m.Value.StartsWith("L10n", StringComparison.Ordinal)) continue;
                foreach (var suffix in new[] { ".One", ".Other" })
                    if (!keys.Contains(m.Groups[1].Value + suffix)) missing.Add(Path.GetFileName(f) + ": " + m.Groups[1].Value + suffix);
            }
            _ = isApp;
        }
        Assert.Empty(missing);
    }

    // ---- no German hard-coded in src/ ----

    static readonly HashSet<string> StrongGerman = new(
        ("und oder nicht wird werden wurde wurden für fuer zum zur eine einen keine kein ist sind noch auch wenn dass nur beim vom über ueber wieder weil damit sowie " +
         "ohne gegen bereits aber dann sich kann können muss müssen soll gibt hat haben diese dieser durch datei dateien ordner konto konten fehler hinweis speicherort " +
         "speicherorte archivlauf passwort benutzer bitte hier jetzt läuft lauf läufe suche einstellungen löschen gelöscht gespeichert vollständig unbekannt zurück " +
         "abbrechen schließen öffnen wählen auswählen anhang anhänge absender betreff empfänger treffer vorschau markieren zeitplan aufbewahrung quelle quellen prüfen " +
         "geprüft erreichbar beispiel hinzufügen kopieren zeigen immer nie einem einer").Split(' '));

    // A literal that is just one of these words is German UI text, too ("Pflicht", "Hinweis: ").
    static readonly HashSet<string> SingleGermanWords = new(
        ("pflicht hinweis fertig heute gestern nein aktiv inaktiv alle keine abbrechen schließen speichern löschen bearbeiten entfernen weiter zurück starten " +
         "ordner datei konto konten quelle ziel speicherort fehler warnung läuft bereit ja").Split(' '));

    [Fact]
    public void No_German_text_is_hard_coded_in_src_outside_resources_and_marked_test_data()
    {
        var hits = new List<string>();
        var quoted = new Regex("\"((?:[^\"\\\\]|\\\\.)*)\"");
        var comment = new Regex(@"(//+|<!--)\s*(.*)$");
        var umlaut = new Regex("[äöüÄÖÜß]");
        foreach (var f in SourceFiles(".cs", ".xaml", ".ps1", ".csproj", ".props", ".xml"))
        {
            if (f.Contains(@"\Strings\") || f.Contains(@"\Resources\")) continue;
            var lines = File.ReadAllLines(f);
            if (lines.Take(6).Any(l => l.Contains("L10N-DATA-FILE"))) continue;
            for (var i = 0; i < lines.Length; i++)
            {
                var l = lines[i];
                if (l.Contains("L10N-DATA", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = new List<string>();
                if (f.EndsWith(".xaml"))
                {
                    parts.AddRange(Regex.Matches(l, "=\"([^\"]*)\"").Select(m => m.Groups[1].Value));
                    parts.AddRange(Regex.Matches(l, ">([^<]+)<").Select(m => m.Groups[1].Value));
                }
                else
                {
                    parts.AddRange(quoted.Matches(l).Select(m => m.Groups[1].Value));
                    var cm = comment.Match(l);
                    if (cm.Success) parts.Add(cm.Groups[2].Value);
                }
                foreach (var t in parts)
                {
                    var words = Regex.Matches(t.ToLowerInvariant(), "[a-zäöüß]+").Select(m => m.Value).ToList();
                    var strong = words.Count(w => StrongGerman.Contains(w));
                    var single = words.Count == 1 && SingleGermanWords.Contains(words[0]);
                    if (single || umlaut.IsMatch(t) || (strong >= 1 && words.Count >= 2) || strong >= 2)
                    {
                        hits.Add($"{Path.GetRelativePath(Root, f)}:{i + 1}: {t}");
                        break;
                    }
                }
            }
        }
        Assert.True(hits.Count == 0, "German text outside resources (mark synthetic test data with L10N-DATA):\n" + string.Join("\n", hits.Take(40)));
    }
}
