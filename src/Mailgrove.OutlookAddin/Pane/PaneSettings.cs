using System;
using System.Globalization;
using System.IO;

namespace Mailgrove.OutlookAddin.Pane
{
    /// <summary>What the pane remembers between Outlook sessions: its width.</summary>
    internal interface IPaneSettings
    {
        int Width { get; set; }
    }

    /// <summary>
    /// Width in <c>%LOCALAPPDATA%\Mailgrove\outlook-pane.txt</c> (<c>width=NNN</c>). Outlook keeps no width for add-in panes itself.
    /// Never throws: a missing or damaged file means the default width.
    /// </summary>
    internal sealed class FilePaneSettings : IPaneSettings
    {
        public const int DefaultWidth = 420;
        public const int MinWidth = 300;
        public const int MaxWidth = 1000;
        private readonly string _path;
        private int? _width;

        public FilePaneSettings(string? path = null)
        {
            _path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mailgrove", "outlook-pane.txt");
        }

        public static int Clamp(int width) { return Math.Max(MinWidth, Math.Min(MaxWidth, width)); }

        public int Width
        {
            get
            {
                if (_width.HasValue) return _width.Value;
                var w = DefaultWidth;
                try
                {
                    if (File.Exists(_path))
                        foreach (var line in File.ReadAllLines(_path))
                            if (line.StartsWith("width=", StringComparison.Ordinal) && int.TryParse(line.Substring(6).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v)) w = Clamp(v);
                }
                catch (Exception) { }
                _width = w;
                return w;
            }
            set
            {
                var w = Clamp(value);
                if (_width == w) return;
                _width = w;
                try
                {
                    var dir = Path.GetDirectoryName(_path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(_path, "width=" + w.ToString(CultureInfo.InvariantCulture) + Environment.NewLine);
                }
                catch (Exception) { }
            }
        }
    }
}
