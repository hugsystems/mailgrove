namespace Mailgrove.App.Helpers;

/// <summary>
/// One highlight color pair for hit list, subject and mail text: derived from the system accent color so it fits the
/// theme, and always readable (contrast of text on background at least 4.5:1) in light and dark mode. Pure logic.
/// </summary>
public static class MarkColors
{
    public readonly record struct Rgb(byte R, byte G, byte B)
    {
        public string ToCss() => $"#{R:x2}{G:x2}{B:x2}";
    }

    /// <summary>Mailgrove green from the logo (#06BE94): the base of the highlight color, independent of the Windows accent color.</summary>
    public static readonly Rgb Accent = new(0x06, 0xBE, 0x94);

    /// <summary>Opacity of the highlight: a gentle wash of green over the text, not a solid marker.</summary>
    public const double HighlightAlpha = 0.28;

    /// <summary>Page colors the highlighted text can sit on (window, card, list, black as the worst case): the contrast is checked against all of them.</summary>
    public static readonly Rgb[] LightPages = [new(255, 255, 255), new(249, 249, 249), new(243, 243, 243)];
    public static readonly Rgb[] DarkPages = [new(0, 0, 0), new(32, 32, 32), new(43, 43, 43)];

    public static readonly Rgb LightText = new(0x1B, 0x1B, 0x1B);
    public static readonly Rgb DarkText = new(0xFF, 0xFF, 0xFF);
    public const double MinContrast = 4.5;

    /// <summary>Light theme: accent tinted towards white with dark text. Dark theme: accent shaded towards black with white text.</summary>
    public static (Rgb Background, Rgb Foreground) For(Rgb accent, bool dark)
    {
        var target = dark ? new Rgb(0, 0, 0) : new Rgb(255, 255, 255);
        var fg = dark ? DarkText : LightText;
        // Start with a clearly visible accent tint and move towards the target until the text is readable.
        for (var mix = dark ? 0.35 : 0.55; mix <= 1.0; mix += 0.05)
        {
            var bg = Mix(accent, target, mix);
            if (Contrast(fg, bg) >= MinContrast) return (bg, fg);
        }
        return (target, fg);
    }

    /// <summary>
    /// The highlight as a translucent color (about 28 % opacity) plus the text color: light green on light pages, a brighter green on dark pages.
    /// Text on the result keeps at least <see cref="MinContrast"/> on every page color (see <see cref="LightPages"/>, <see cref="DarkPages"/>).
    /// </summary>
    public static (Rgb Color, double Alpha, Rgb Foreground) Tint(Rgb accent, bool dark) =>
        (dark ? Mix(accent, new Rgb(255, 255, 255), 0.25) : accent, HighlightAlpha, dark ? DarkText : LightText);

    /// <summary>The color that appears when <paramref name="color"/> with <paramref name="alpha"/> lies on <paramref name="page"/>.</summary>
    public static Rgb Composite(Rgb color, double alpha, Rgb page) => Mix(page, color, alpha);

    /// <summary>"rgba(6, 190, 148, 0.28)" for the mail view (CSS).</summary>
    public static string ToCssRgba(Rgb color, double alpha) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"rgba({color.R}, {color.G}, {color.B}, {alpha:0.##})");

    public static Rgb Mix(Rgb a, Rgb b, double t) => new(
        (byte)Math.Round(a.R + (b.R - a.R) * t),
        (byte)Math.Round(a.G + (b.G - a.G) * t),
        (byte)Math.Round(a.B + (b.B - a.B) * t));

    public static double Luminance(Rgb c)
    {
        static double Lin(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    public static double Contrast(Rgb a, Rgb b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        var (hi, lo) = la > lb ? (la, lb) : (lb, la);
        return (hi + 0.05) / (lo + 0.05);
    }
}
