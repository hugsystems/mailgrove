using System;
using System.Drawing;
using Microsoft.Win32;

namespace Mailgrove.OutlookAddin.Pane
{
    /// <summary>Colours of the pane. Accent: Mailgrove green #078468 (light), #37DFAC (dark).</summary>
    internal sealed class PaneTheme
    {
        public bool Dark { get; set; }
        public Color Back { get; set; }
        public Color Surface { get; set; }
        public Color Hover { get; set; }
        public Color Selected { get; set; }
        public Color SelectedText { get; set; }
        public Color Text { get; set; }
        public Color SubText { get; set; }
        public Color Border { get; set; }
        public Color Accent { get; set; }
        public Color AccentText { get; set; }
        public Color Error { get; set; }
        /// <summary>Background of the matched words in the hit list (quiet green on the list background).</summary>
        public Color Highlight { get; set; }
        /// <summary>Windows high-contrast mode: system colours only, no tints.</summary>
        public bool HighContrast { get; set; }

        public static readonly PaneTheme Light = new PaneTheme
        {
            Dark = false,
            Back = Color.FromArgb(0xFF, 0xFF, 0xFF), Surface = Color.FromArgb(0xF5, 0xF5, 0xF5), Hover = Color.FromArgb(0xEC, 0xF5, 0xF2),
            Selected = Color.FromArgb(0xD5, 0xEE, 0xE7), SelectedText = Color.FromArgb(0x1B, 0x1B, 0x1B),
            Text = Color.FromArgb(0x1B, 0x1B, 0x1B), SubText = Color.FromArgb(0x5C, 0x5C, 0x5C), Border = Color.FromArgb(0xD0, 0xD0, 0xD0),
            Accent = Color.FromArgb(0x07, 0x84, 0x68), AccentText = Color.White, Error = Color.FromArgb(0xB0, 0x2A, 0x1E),
            Highlight = Color.FromArgb(0xCF, 0xEB, 0xE3),
        };

        public static readonly PaneTheme DarkTheme = new PaneTheme
        {
            Dark = true,
            Back = Color.FromArgb(0x1F, 0x1F, 0x1F), Surface = Color.FromArgb(0x2B, 0x2B, 0x2B), Hover = Color.FromArgb(0x2A, 0x36, 0x33),
            Selected = Color.FromArgb(0x1F, 0x4A, 0x40), SelectedText = Color.FromArgb(0xF2, 0xF2, 0xF2),
            Text = Color.FromArgb(0xF2, 0xF2, 0xF2), SubText = Color.FromArgb(0xB4, 0xB4, 0xB4), Border = Color.FromArgb(0x4A, 0x4A, 0x4A),
            Accent = Color.FromArgb(0x37, 0xDF, 0xAC), AccentText = Color.FromArgb(0x10, 0x10, 0x10), Error = Color.FromArgb(0xFF, 0x8A, 0x7A),
            Highlight = Color.FromArgb(0x2C, 0x5E, 0x51),
        };

        /// <summary>High-contrast theme from the current system colours (read when the pane is shown, so a theme change is picked up).</summary>
        public static PaneTheme FromSystemColors()
        {
            return new PaneTheme
            {
                Dark = SystemColors.Window.GetBrightness() < 0.5f, HighContrast = true,
                Back = SystemColors.Window, Surface = SystemColors.Window, Hover = SystemColors.Window,
                Selected = SystemColors.Highlight, SelectedText = SystemColors.HighlightText,
                Text = SystemColors.WindowText, SubText = SystemColors.WindowText, Border = SystemColors.WindowText,
                Accent = SystemColors.HotTrack, AccentText = SystemColors.HighlightText, Error = SystemColors.WindowText,
                Highlight = SystemColors.Highlight,
            };
        }
    }

    /// <summary>
    /// Light or dark from the Office theme (HKCU\Software\Microsoft\Office\16.0\Common\UI Theme: 0 Colorful, 3 Dark Gray, 4 Black,
    /// 5 White, 6 Use system setting) and, for "system", the Windows app mode. Reader injected for tests.
    /// </summary>
    internal static class ThemeDetector
    {
        public static PaneTheme Detect(Func<string, string, object?>? readValue = null)
        {
            if (readValue == null && System.Windows.Forms.SystemInformation.HighContrast) return PaneTheme.FromSystemColors();
            readValue = readValue ?? ReadRegistry;
            return IsDark(readValue) ? PaneTheme.DarkTheme : PaneTheme.Light;
        }

        internal static bool IsDark(Func<string, string, object?> read)
        {
            object? office = read(@"Software\Microsoft\Office\16.0\Common", "UI Theme");
            if (office is int)
            {
                var v = (int)office;
                if (v == 3 || v == 4) return true;
                if (v == 0 || v == 5) return false;
            }
            // 6 or unknown: follow Windows
            object? apps = read(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme");
            return apps is int && (int)apps == 0;
        }

        private static object? ReadRegistry(string path, string name)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(path)) return key == null ? null : key.GetValue(name);
            }
            catch (Exception) { return null; }
        }
    }
}
