using System;
using System.Drawing;
using Microsoft.Win32;

namespace Mailgrove.OutlookAddin.Pane
{
    /// <summary>
    /// Colours of the pane, taken from classic Outlook's own window, so that the pane reads as a part of it. Two surfaces, like in Outlook:
    /// the frame (search box, filters, status line, header of the preview) and the message list. They differ only in the Dark Gray theme.
    /// The accent is the only colour of Mailgrove here: its green, in a step per theme that is readable as text. Selection, pointer and focus
    /// frame of the list stay as in Outlook. The values of list, selection and separators are measured in published screenshots of Outlook;
    /// Office offers no interface for them.
    /// </summary>
    internal sealed class PaneTheme
    {
        /// <summary>Dark surroundings: dark scroll bars.</summary>
        public bool Dark { get; set; }

        // frame
        public Color Frame { get; set; }
        public Color FrameText { get; set; }
        public Color FrameSubText { get; set; }
        public Color FrameHover { get; set; }
        public Color FrameError { get; set; }
        /// <summary>The green of Mailgrove: links, a filter in use and the focused search box (on the frame). Never a fill, never in the list.</summary>
        public Color Accent { get; set; }
        public Color Field { get; set; }
        public Color FieldText { get; set; }
        public Color FieldSubText { get; set; }
        public Color FieldBorder { get; set; }

        // message list
        public Color Back { get; set; }
        public Color Text { get; set; }
        public Color SubText { get; set; }
        public Color Hover { get; set; }
        /// <summary>The selected row while the focus is elsewhere.</summary>
        public Color Selected { get; set; }
        /// <summary>The selected row while the list has the focus.</summary>
        public Color SelectedActive { get; set; }
        public Color SelectedText { get; set; }
        public Color SelectedSubText { get; set; }
        /// <summary>Line around the selected row while the list has the focus.</summary>
        public Color FocusLine { get; set; }
        public Color Border { get; set; }
        public Color Error { get; set; }
        /// <summary>Behind the matched words, like Outlook's own search results (yellow).</summary>
        public Color Highlight { get; set; }
        public Color HighlightText { get; set; }

        // text of the preview, menus
        public Color Body { get; set; }
        public Color BodyText { get; set; }
        public Color Menu { get; set; }
        public Color MenuText { get; set; }
        public Color MenuHover { get; set; }
        public Color MenuHoverText { get; set; }
        public Color MenuBorder { get; set; }

        /// <summary>Windows high-contrast mode: system colours only, no tints.</summary>
        public bool HighContrast { get; set; }

        private static Color Rgb(int rgb) { return Color.FromArgb(0xFF, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF); }

        /// <summary>White and Colorful: the same inside the window, Colorful only tints the strip above the ribbon.</summary>
        public static readonly PaneTheme Light = new PaneTheme
        {
            Frame = Rgb(0xFFFFFF), FrameText = Rgb(0x262626), FrameSubText = Rgb(0x595959), FrameHover = Rgb(0xF0F0F0), FrameError = Rgb(0xA80000),
            Accent = Rgb(0x077A60), Field = Rgb(0xFFFFFF), FieldText = Rgb(0x262626), FieldSubText = Rgb(0x595959), FieldBorder = Rgb(0x8A8A8A),
            Back = Rgb(0xFFFFFF), Text = Rgb(0x262626), SubText = Rgb(0x595959), Hover = Rgb(0xE6F2FA),
            Selected = Rgb(0xE1E1E1), SelectedActive = Rgb(0xCDE6F7), SelectedText = Rgb(0x262626), SelectedSubText = Rgb(0x595959), FocusLine = Rgb(0x0F6CBD),
            Border = Rgb(0xE0E0E0), Error = Rgb(0xA80000), Highlight = Rgb(0xFFE97A), HighlightText = Rgb(0x262626),
            Body = Rgb(0xFFFFFF), BodyText = Rgb(0x262626),
            Menu = Rgb(0xFFFFFF), MenuText = Rgb(0x262626), MenuHover = Rgb(0xE6E6E6), MenuHoverText = Rgb(0x262626), MenuBorder = Rgb(0xC6C6C6),
        };

        /// <summary>Dark Gray: a dark frame around a light grey list, the text of a mail stays on white.</summary>
        public static readonly PaneTheme DarkGray = new PaneTheme
        {
            Dark = true,
            Frame = Rgb(0x666666), FrameText = Rgb(0xFFFFFF), FrameSubText = Rgb(0xF2F2F2), FrameHover = Rgb(0x595959), FrameError = Rgb(0xFFE3E1),
            Accent = Rgb(0xA9F5DC), Field = Rgb(0xD4D4D4), FieldText = Rgb(0x262626), FieldSubText = Rgb(0x444444), FieldBorder = Rgb(0x444444),
            Back = Rgb(0xD4D4D4), Text = Rgb(0x262626), SubText = Rgb(0x444444), Hover = Rgb(0xC6C6C6),
            Selected = Rgb(0xB9B9B9), SelectedActive = Rgb(0xB9B9B9), SelectedText = Rgb(0x262626), SelectedSubText = Rgb(0x444444), FocusLine = Rgb(0x262626),
            Border = Rgb(0xE4E4E4), Error = Rgb(0x8B0000), Highlight = Rgb(0xFFE97A), HighlightText = Rgb(0x262626),
            Body = Rgb(0xFFFFFF), BodyText = Rgb(0x262626),
            Menu = Rgb(0xD4D4D4), MenuText = Rgb(0x262626), MenuHover = Rgb(0xB9B9B9), MenuHoverText = Rgb(0x262626), MenuBorder = Rgb(0x444444),
        };

        /// <summary>Black.</summary>
        public static readonly PaneTheme DarkTheme = new PaneTheme
        {
            Dark = true,
            Frame = Rgb(0x262626), FrameText = Rgb(0xF0F0F0), FrameSubText = Rgb(0xC8C8C8), FrameHover = Rgb(0x3A3A3A), FrameError = Rgb(0xFF9A8D),
            Accent = Rgb(0x37DFAC), Field = Rgb(0x262626), FieldText = Rgb(0xF0F0F0), FieldSubText = Rgb(0xC8C8C8), FieldBorder = Rgb(0x8A8A8A),
            Back = Rgb(0x262626), Text = Rgb(0xF0F0F0), SubText = Rgb(0xC8C8C8), Hover = Rgb(0x333333),
            Selected = Rgb(0x424242), SelectedActive = Rgb(0x424242), SelectedText = Rgb(0xF0F0F0), SelectedSubText = Rgb(0xC8C8C8), FocusLine = Rgb(0x969696),
            Border = Rgb(0x4D4D4D), Error = Rgb(0xFF9A8D), Highlight = Rgb(0x5C5200), HighlightText = Rgb(0xF0F0F0),
            Body = Rgb(0x262626), BodyText = Rgb(0xF0F0F0),
            Menu = Rgb(0x2E2E2E), MenuText = Rgb(0xF0F0F0), MenuHover = Rgb(0x4A4A4A), MenuHoverText = Rgb(0xF0F0F0), MenuBorder = Rgb(0x696969),
        };

        /// <summary>High-contrast theme from the current system colours (read again when the colours change).</summary>
        public static PaneTheme FromSystemColors()
        {
            return HighContrastFrom(SystemColors.Window, SystemColors.WindowText, SystemColors.Highlight, SystemColors.HighlightText, SystemColors.HotTrack);
        }

        internal static PaneTheme HighContrastFrom(Color window, Color text, Color highlight, Color highlightText, Color link)
        {
            return new PaneTheme
            {
                Dark = window.GetBrightness() < 0.5f, HighContrast = true,
                Frame = window, FrameText = text, FrameSubText = text, FrameHover = window, FrameError = text,
                Accent = link, Field = window, FieldText = text, FieldSubText = text, FieldBorder = text,
                Back = window, Text = text, SubText = text, Hover = window,
                Selected = highlight, SelectedActive = highlight, SelectedText = highlightText, SelectedSubText = highlightText, FocusLine = highlightText,
                Border = text, Error = text, Highlight = highlight, HighlightText = highlightText,
                Body = window, BodyText = text,
                Menu = window, MenuText = text, MenuHover = highlight, MenuHoverText = highlightText, MenuBorder = text,
            };
        }
    }

    /// <summary>
    /// The theme of the pane from the Office theme: HKCU\Software\Microsoft\Office\16.0\Common, value "UI Theme". 0 Colorful, 3 Dark Gray,
    /// 4 Black, 5 White (the numbers of Microsoft's policy "Default Office theme"), 6 Use system setting, 7 Colorful in current versions.
    /// 6 or no value (a new installation) follows Windows: light is White, dark is Black. Reader injected for tests.
    /// </summary>
    internal static class ThemeDetector
    {
        internal const string OfficeKey = @"Software\Microsoft\Office\16.0\Common";
        internal const string WindowsKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

        public static PaneTheme Detect(Func<string, string, object?>? readValue = null)
        {
            if (readValue == null && System.Windows.Forms.SystemInformation.HighContrast) return PaneTheme.FromSystemColors();
            readValue = readValue ?? ReadRegistry;
            object? office = readValue(OfficeKey, "UI Theme");
            if (office is int)
            {
                switch ((int)office)
                {
                    case 0: case 5: case 7: return PaneTheme.Light;
                    case 3: return PaneTheme.DarkGray;
                    case 4: return PaneTheme.DarkTheme;
                }
            }
            object? apps = readValue(WindowsKey, "AppsUseLightTheme");
            return apps is int && (int)apps == 0 ? PaneTheme.DarkTheme : PaneTheme.Light;
        }

        internal static bool IsDark(Func<string, string, object?> read) { return Detect(read).Dark; }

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
