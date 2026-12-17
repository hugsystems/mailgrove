using Mailgrove.App.Helpers;
using Mailgrove.Localization;
using System.Globalization;
using Mailgrove.Contracts;

namespace Mailgrove.App.Services.Integration;

[Flags]
public enum HotkeyModifiers { None = 0, Alt = 1, Control = 2, Shift = 4, Win = 8 }

/// <summary>A global hotkey: modifiers plus one key (Windows virtual-key code). Stored as text like "Win+Shift+F".</summary>
public readonly record struct Hotkey(HotkeyModifiers Modifiers, int VirtualKey)
{
    public static Hotkey Default => TryParse(IntegrationSettings.DefaultQuickSearchHotkey, out var h, out _) ? h : default;

    /// <summary>
    /// Accepts English and German modifier names (Ctrl/Strg, Alt, Shift/Umschalt, Win), any case, around "+".
    /// Requires one key (A-Z, 0-9, F1-F24, Space) and at least one of Ctrl, Alt or Win: a hotkey with only Shift or nothing
    /// would take over normal typing.
    /// </summary>
    public static bool TryParse(string? text, out Hotkey hotkey, out string? error)
    {
        hotkey = default;
        if (string.IsNullOrWhiteSpace(text)) { error = L10n.Get("Hotkey.Enter"); return false; }
        var mods = HotkeyModifiers.None;
        var key = 0;
        foreach (var raw in text.Split('+', StringSplitOptions.TrimEntries))
        {
            if (raw.Length == 0) { error = L10n.Get("Hotkey.Incomplete"); return false; }
            var token = raw.ToLowerInvariant();
            switch (token)
            {
                // L10N-DATA: the German key names (strg, umschalt, umsch, leertaste) are accepted as input
                case "ctrl" or "control" or "strg": mods |= HotkeyModifiers.Control; continue;
                case "alt": mods |= HotkeyModifiers.Alt; continue;
                case "shift" or "umschalt" or "umsch": mods |= HotkeyModifiers.Shift; continue;
                case "win" or "windows" or "super": mods |= HotkeyModifiers.Win; continue;
            }
            if (key != 0) { error = L10n.Get("Hotkey.OneKey"); return false; }
            key = KeyFromName(token);
            if (key == 0) { error = L10n.Format("Hotkey.KeyNotAllowed", raw); return false; }
        }
        if (key == 0) { error = L10n.Get("Hotkey.NeedKey"); return false; }
        if ((mods & (HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Win)) == 0)
        {
            error = L10n.Get("Hotkey.NeedModifier");
            return false;
        }
        hotkey = new Hotkey(mods, key);
        error = null;
        return true;
    }

    public static bool IsValid(string? text) => TryParse(text, out _, out _);

    /// <summary>Canonical text for settings.json: modifiers in the order Win, Ctrl, Alt, Shift, then the key.</summary>
    public string ToStorageString() => Format("Win", "Ctrl", "Alt", "Shift");

    /// <summary>Text for the UI: the key names of the current language (Ctrl/Strg, Shift/Umschalt).</summary>
    public string ToDisplayString() => Mailgrove.Localization.Loc.IsGerman ? Format("Win", "Strg", "Alt", "Umschalt") : Format("Win", "Ctrl", "Alt", "Shift");

    public override string ToString() => ToStorageString();

    private string Format(string win, string ctrl, string alt, string shift)
    {
        var parts = new List<string>();
        if ((Modifiers & HotkeyModifiers.Win) != 0) parts.Add(win);
        if ((Modifiers & HotkeyModifiers.Control) != 0) parts.Add(ctrl);
        if ((Modifiers & HotkeyModifiers.Alt) != 0) parts.Add(alt);
        if ((Modifiers & HotkeyModifiers.Shift) != 0) parts.Add(shift);
        parts.Add(KeyName(VirtualKey));
        return string.Join("+", parts);
    }

    /// <summary>Normalizes user text to the stored form; returns the input unchanged if it does not parse.</summary>
    public static string Normalize(string? text) => TryParse(text, out var h, out _) ? h.ToStorageString() : text?.Trim() ?? "";

    public static string KeyName(int vk) => vk switch
    {
        >= 0x41 and <= 0x5A or >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x70 and <= 0x87 => "F" + (vk - 0x6F).ToString(CultureInfo.InvariantCulture),
        0x20 => "Space",
        _ => "0x" + vk.ToString("X2", CultureInfo.InvariantCulture),
    };

    private static int KeyFromName(string token)
    {
        if (token.Length == 1)
        {
            var c = char.ToUpperInvariant(token[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') return c;
        }
        if (token is "space" or "leertaste") return 0x20;   // L10N-DATA: German key name
        if (token.Length is 2 or 3 && token[0] == 'f' && int.TryParse(token.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 24)
            return 0x6F + n;
        return 0;
    }

    /// <summary>
    /// Keys to suggest when the wanted hotkey is taken, most memorable first. Only combinations that Windows itself does not use
    /// (no Win+letter beyond F, no Ctrl+Alt+Del family).
    /// </summary>
    public static IReadOnlyList<Hotkey> Alternatives { get; } =
    [
        new(HotkeyModifiers.Control | HotkeyModifiers.Alt, 'F'),
        new(HotkeyModifiers.Win | HotkeyModifiers.Alt, 'F'),
        new(HotkeyModifiers.Control | HotkeyModifiers.Alt, 'S'),
        new(HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, 'F'),
        new(HotkeyModifiers.Control | HotkeyModifiers.Alt, 'M'),
        new(HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x20),
        new(HotkeyModifiers.Win | HotkeyModifiers.Alt, 'S'),
    ];
}
