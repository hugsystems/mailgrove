using Mailgrove.Composition;
using Mailgrove.Localization;
using System.Globalization;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Store;

namespace Mailgrove.Agent
{
    // "sync", "verify" and "status" with one entry per storage target (package S2).
    public static partial class AgentProgram
    {
        // --------------------------------------------------------------- helpers

        private static string Plural(int n, string key) => Loc.Plural(key, n);

        /// <summary>"476 KB", "1,2 GB".</summary>
        internal static string ByteText(long bytes) => bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{(bytes / 1024.0).ToString("0", Loc.Culture)} KB",
            < 1024L * 1024 * 1024 => $"{(bytes / (1024.0 * 1024)).ToString("0.#", Loc.Culture)} MB",
            _ => $"{(bytes / (1024.0 * 1024 * 1024)).ToString("0.#", Loc.Culture)} GB",
        };

        private static string Fmt(DateTimeOffset? t) => t is null ? "-" : t.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

        private sealed class StorageProgress : IProgress<StorageTestProgress>
        {
            private DateTime _last = DateTime.MinValue;

            public void Report(StorageTestProgress p)
            {
                var now = DateTime.UtcNow;
                if (now - _last < TimeSpan.FromSeconds(1)) return;
                _last = now;
                var text = $"{p.Phase} {p.Fraction * 100:0} %";
                if (Console.IsOutputRedirected) Console.Error.WriteLine("  … " + text);
                else Console.Error.Write($"\r  … {text}      ");
            }
        }

        /// <summary>Progress of a run or index rebuild. Quiet with --json: stdout carries only the result object.</summary>
        private sealed class ConsoleProgress(bool quiet = false) : IProgress<RunProgress>
        {
            private DateTime _last = DateTime.MinValue;

            public void Report(RunProgress p)
            {
                if (quiet) return;
                var now = DateTime.UtcNow;
                if (now - _last < TimeSpan.FromSeconds(1)) return;
                _last = now;
                // Console: one updating line. Redirected (the app reads the output): one line per second.
                if (Console.IsOutputRedirected) Console.WriteLine($"{p.Phase}: {p.Processed}");
                else Console.Write($"\r{p.Phase}: {p.Processed}        ");
            }
        }
    }
}
