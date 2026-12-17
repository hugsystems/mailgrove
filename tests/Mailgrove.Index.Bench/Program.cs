using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Mailgrove.Contracts;
using Mailgrove.Index;

// Synthetic benchmark for SqliteSearchIndex. Usage: dotnet run -c Release --project <this> -- [docCount] [dbDir]
// No real mail data: documents are generated from a random vocabulary.
var count = args.Length > 0 ? int.Parse(args[0]) : 200_000;
var dir = args.Length > 1 ? args[1] : Path.Combine(Path.GetTempPath(), "mailgrove-bench-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);
var dbPath = Path.Combine(dir, "index.db");
const int Batch = 10_000;

var rnd = new Random(42);
// Letter-based pseudo words (German-like letter frequencies), Zipf-distributed word frequency.
const string Letters = "eeeeeeeeeeennnnnnnnniiiiiiissssssrrrrrrraaaaaatttttddddhhhhuuullllcccggmmooobbwwffkkzzppvüäöß";
var vocab = new string[60_000];
var seen = new HashSet<string>();
for (int i = 0; i < vocab.Length; i++)
{
    string w;
    do
    {
        var len = rnd.Next(3, 13);
        var sb = new StringBuilder(len);
        for (int k = 0; k < len; k++) sb.Append(Letters[rnd.Next(Letters.Length)]);
        w = sb.ToString();
    } while (!seen.Add(w));
    vocab[i] = w;
}
// Zipf (s=1): P(rank <= k) ~ ln(k) / ln(N). Index 0 = most frequent word.
string Word() => vocab[Math.Min(vocab.Length - 1, (int)Math.Pow(vocab.Length, rnd.NextDouble()) - 1)];
var names = Enumerable.Range(0, 500).Select(i => $"{vocab[20000 + i * 3]} {vocab[20000 + i * 3 + 1]} <{vocab[20000 + i * 3]}.{vocab[20000 + i * 3 + 1]}@example.test>").ToArray();
var folders = new[] { "Posteingang", "Gesendet", "Posteingang/Rechnungen", "Posteingang/Projekte/Alpha", "Posteingang/Projekte/Beta", "Archiv/2019", "Archiv/2020", "Archiv/2021" };
var accounts = new[] { "lima", "outlook", "pst-2019" };
var start = new DateTimeOffset(2008, 1, 1, 0, 0, 0, TimeSpan.Zero);

IEnumerable<IndexDocument> Generate(int from, int to)
{
    for (int i = from; i < to; i++)
    {
        var words = rnd.Next(40, 400);
        var body = new StringBuilder(words * 8);
        for (int w = 0; w < words; w++) body.Append(Word()).Append(w % 17 == 16 ? ".\n" : " ");
        var subject = string.Join(' ', Enumerable.Range(0, rnd.Next(2, 8)).Select(_ => Word()));
        var from_ = names[rnd.Next(names.Length)];
        var hasAtt = rnd.Next(100) < 25;
        var env = new MessageEnvelope
        {
            AccountId = accounts[rnd.Next(accounts.Length)], FolderPath = folders[rnd.Next(folders.Length)], Source = SourceKind.Imap,
            SourceItemId = i.ToString(), Format = MessageFormat.Eml, Date = start.AddMinutes(rnd.NextInt64(0, 18L * 365 * 24 * 60)),
            Subject = subject, From = from_, To = [names[rnd.Next(names.Length)]], HasAttachments = hasAtt,
        };
        var sha = Convert.ToHexString(SHA256.HashData(BitConverter.GetBytes(i))).ToLowerInvariant();
        yield return new IndexDocument(new ArchivedMessage(sha, 8000, env, "pack-" + i / 5000), body.ToString(),
            hasAtt ? $"{Word()}.pdf" : "");
    }
}

string Cpu()
{
    try { return !OperatingSystem.IsWindows() ? "?" : Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null)?.ToString()?.Trim() ?? "?"; }
    catch { return "?"; }
}

Console.WriteLine($"CPU: {Cpu()} ({Environment.ProcessorCount} logical)");
Console.WriteLine($"OS: {RuntimeInformation.OSDescription}, .NET {Environment.Version}, RAM total: {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1L << 30)} GiB");
Console.WriteLine($"DB dir: {dir}");

if (File.Exists(dbPath)) Console.WriteLine("INSERT skipped: database already exists (reusing)");
else using (var ix = new SqliteSearchIndex(dbPath))
{
    var sw = Stopwatch.StartNew();
    for (int from = 0; from < count; from += Batch)
    {
        var to = Math.Min(count, from + Batch);
        var docs = Generate(from, to).ToList();
        var t = Stopwatch.StartNew();
        await ix.AddAsync(docs, CancellationToken.None);
        Console.WriteLine($"  inserted {to,8} docs  (batch {t.ElapsedMilliseconds} ms)");
    }
    sw.Stop();
    Console.WriteLine($"INSERT_TOTAL_MS {sw.ElapsedMilliseconds} (incl. generation) for {count} docs");
}
foreach (var f in Directory.GetFiles(dir)) Console.WriteLine($"FILE {Path.GetFileName(f)} {new FileInfo(f).Length / (1024 * 1024)} MiB");

using var index = new SqliteSearchIndex(dbPath);
// Word ranks (0 = most frequent): realistic search words are rarely stop words.
var veryCommon = vocab[20]; var common = vocab[200]; var mid = vocab[2000]; var rare = vocab[20000]; var rare2 = vocab[40000];
var nameWord = names[7].Split('<')[0].Trim().Split(' ')[0];
var queries = new (string Name, SearchQuery Q)[]
{
    ("sehr häufiges Wort (Rang 20)", new() { Text = veryCommon }),
    ("häufiges Wort (Rang 200)", new() { Text = common }),
    ("mittleres Wort (Rang 2000)", new() { Text = mid }),
    ("seltenes Wort (Rang 20000)", new() { Text = rare }),
    ("zwei Wörter (Rang 200 + 2000)", new() { Text = $"{common} {mid}" }),
    ("häufiges Wort, Relevanz", new() { Text = common, Sort = SearchSort.Relevance }),
    ("mittleres Wort, Relevanz", new() { Text = mid, Sort = SearchSort.Relevance }),
    ("Phrase aus 2 häufigen Wörtern", new() { Text = $"\"{common} {vocab[201]}\"" }),
    ("Präfix 3 Zeichen", new() { Text = mid[..3] }),
    ("Präfix 4 Zeichen", new() { Text = mid[..4] }),
    ("from:", new() { Text = $"from:{nameWord}" }),
    ("to:", new() { Text = $"to:{nameWord}" }),
    ("subject:", new() { Text = $"subject:{common}" }),
    ("Wort + has:attachment", new() { Text = $"{common} has:attachment" }),
    ("Wort + Konto", new() { Text = common, AccountId = "lima" }),
    ("Wort + Ordner-Präfix", new() { Text = common, FolderPath = "Posteingang/Projekte" }),
    ("Wort + Zeitraum (1 Jahr)", new() { Text = common, From = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), To = new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero) }),
    ("nur Filter Konto+Ordner (ohne Text)", new() { AccountId = "outlook", FolderPath = "Archiv" }),
    ("nur has:attachment", new() { Text = "has:attachment" }),
    ("Sonderzeichen-Eingabe", new() { Text = "\"foo (bar) AND* NEAR(" }),
};

var tree = Stopwatch.StartNew();
var nodes = await index.GetFolderTreeAsync(CancellationToken.None);
Console.WriteLine($"FOLDERTREE_MS {tree.ElapsedMilliseconds} ({nodes.Count} accounts)");

// warm-up with an unrelated query so file cache / connection are initialised, but not the measured queries
await index.SearchAsync(new SearchQuery { Text = "warmup" }, CancellationToken.None);

Console.WriteLine("\n| # | Suche | Treffer | wie getippt (letztes Wort als Präfix) ms | Wort fertig (Leerzeichen am Ende) ms |");
Console.WriteLine("|---|---|---:|---:|---:|");
var typed = new List<double>(); var exact = new List<double>();
int idx = 0;
foreach (var (name, q) in queries)
{
    idx++;
    var q1 = q with { Take = 200 };
    var w = Stopwatch.StartNew();
    var r = await index.SearchAsync(q1, CancellationToken.None);
    var t1 = w.Elapsed.TotalMilliseconds;
    w.Restart();
    var r2 = await index.SearchAsync(q1 with { Text = q1.Text + " " }, CancellationToken.None);
    var t2 = w.Elapsed.TotalMilliseconds;
    typed.Add(t1); exact.Add(t2);
    Console.WriteLine($"| {idx} | {name} | {r.TotalCount} ({r2.TotalCount}) | {t1:F1} | {t2:F1} |");
}
static double Median(List<double> l) { var s = l.OrderBy(x => x).ToList(); return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2; }
Console.WriteLine($"\nGETIPPT median {Median(typed):F1} ms, max {typed.Max():F1} ms");
Console.WriteLine($"FERTIG median {Median(exact):F1} ms, max {exact.Max():F1} ms");

if (args.Length < 2)
{
    index.Dispose();
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    try { Directory.Delete(dir, true); Console.WriteLine("temp dir removed"); } catch (Exception e) { Console.WriteLine("cleanup failed: " + e.Message); }
}

