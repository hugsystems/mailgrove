using Mailgrove.App.Services.Integration;

namespace Mailgrove.App.Tests;

public class HotkeyTests
{
    [Theory]
    [InlineData("Win+Shift+F", HotkeyModifiers.Win | HotkeyModifiers.Shift, 'F')]
    [InlineData("win+shift+f", HotkeyModifiers.Win | HotkeyModifiers.Shift, 'F')]
    [InlineData("Umschalt+Win+F", HotkeyModifiers.Win | HotkeyModifiers.Shift, 'F')]   // L10N-DATA: German key name
    [InlineData("Strg + Alt + 7", HotkeyModifiers.Control | HotkeyModifiers.Alt, '7')]
    [InlineData("Ctrl+Alt+Space", HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x20)]
    [InlineData("Ctrl+F12", HotkeyModifiers.Control, 0x7B)]
    [InlineData("Alt+F1", HotkeyModifiers.Alt, 0x70)]
    [InlineData("Ctrl+F24", HotkeyModifiers.Control, 0x87)]
    public void Parses_english_and_german_names(string text, HotkeyModifiers mods, int vk)
    {
        Assert.True(Hotkey.TryParse(text, out var h, out var error), error);
        Assert.Equal(new Hotkey(mods, vk), h);
    }

    [Theory]
    [InlineData("", "Enter a shortcut")]
    [InlineData("   ", "Enter a shortcut")]
    [InlineData("F", "at least Ctrl, Alt or Win")]
    [InlineData("Shift+F", "at least Ctrl, Alt or Win")]
    [InlineData("Win+Shift", "Add a key as well")]
    [InlineData("Ctrl+A+B", "only one key")]
    [InlineData("Ctrl+Enter", "is not allowed")]
    [InlineData("Ctrl+F25", "is not allowed")]
    [InlineData("Ctrl++F", "incomplete")]
    public void Rejects_unusable_hotkeys_with_a_reason(string text, string reasonPart)
    {
        Assert.False(Hotkey.TryParse(text, out _, out var error));
        Assert.Contains(reasonPart, error);
    }

    [Fact]
    public void Storage_form_is_canonical_and_display_form_is_german()
    {
        var h = new Hotkey(HotkeyModifiers.Shift | HotkeyModifiers.Win | HotkeyModifiers.Control, 'F');
        Assert.Equal("Win+Ctrl+Shift+F", h.ToStorageString());
        Assert.Equal("Win+Ctrl+Shift+F", h.ToDisplayString());
        Assert.Equal("Ctrl+Alt+F5", new Hotkey(HotkeyModifiers.Alt | HotkeyModifiers.Control, 0x74).ToStorageString());
    }

    [Fact]
    public void Storage_form_roundtrips_and_Normalize_turns_german_into_canonical()
    {
        Assert.Equal("Win+Shift+F", Hotkey.Default.ToStorageString());
        Assert.Equal("Win+Ctrl+Shift+Space", Hotkey.Normalize("strg + umschalt + win + leertaste"));
        Assert.Equal("kaputt", Hotkey.Normalize(" kaputt "));
    }

    [Fact]
    public void Every_alternative_is_valid_and_different_from_the_default()
    {
        foreach (var alt in Hotkey.Alternatives)
        {
            Assert.True(Hotkey.IsValid(alt.ToStorageString()), alt.ToStorageString());
            Assert.NotEqual(Hotkey.Default, alt);
        }
        Assert.Equal(Hotkey.Alternatives.Count, Hotkey.Alternatives.Distinct().Count());
    }
}

internal sealed class FakeHotkeyApi : IHotkeyApi
{
    /// <summary>Hotkeys that are "taken by someone else".</summary>
    public HashSet<(HotkeyModifiers, int)> Taken { get; } = [];
    public int FailWithCode { get; set; }
    public HashSet<int> Registered { get; } = [];
    public List<string> Log { get; } = [];
    public (HotkeyModifiers Mods, int Vk)? Last { get; private set; }

    public HotkeyRegisterResult TryRegister(int id, HotkeyModifiers modifiers, int virtualKey)
    {
        Log.Add($"reg {modifiers}+{virtualKey:X}");
        if (FailWithCode != 0) return new(false, FailWithCode);
        if (Taken.Contains((modifiers, virtualKey)) || Registered.Contains(id) && Last is { } l && l == (modifiers, virtualKey))
            return new(false, HotkeyRegisterResult.ErrorHotkeyAlreadyRegistered);
        Registered.Add(id);
        Last = (modifiers, virtualKey);
        return new(true, 0);
    }

    public void Unregister(int id) { Log.Add("unreg"); Registered.Remove(id); }
}

public class HotkeyManagerTests
{
    [Fact]
    public void Enabled_valid_hotkey_is_registered_and_reported_active()
    {
        var api = new FakeHotkeyApi();
        using var m = new HotkeyManager(api);
        var st = m.Apply(true, "Win+Shift+F");
        Assert.Equal(HotkeyState.Active, st.State);
        Assert.Contains("Win+Shift+F", st.Message);
        Assert.Equal((HotkeyModifiers.Win | HotkeyModifiers.Shift, (int)'F'), api.Last);
        Assert.Single(api.Registered);
    }

    [Fact]
    public void Disabled_unregisters_and_reports_off()
    {
        var api = new FakeHotkeyApi();
        using var m = new HotkeyManager(api);
        m.Apply(true, "Win+Shift+F");
        var st = m.Apply(false, "Win+Shift+F");
        Assert.Equal(HotkeyState.Disabled, st.State);
        Assert.Empty(api.Registered);
    }

    [Fact]
    public void Changing_the_hotkey_releases_the_old_one_first()
    {
        var api = new FakeHotkeyApi();
        using var m = new HotkeyManager(api);
        m.Apply(true, "Win+Shift+F");
        m.Apply(true, "Ctrl+Alt+K");
        Assert.Equal(3, api.Log.Count);
        Assert.StartsWith("reg ", api.Log[0]);
        Assert.Equal("unreg", api.Log[1]);
        Assert.StartsWith("reg ", api.Log[2]);
        Assert.Equal((HotkeyModifiers.Control | HotkeyModifiers.Alt, (int)'K'), api.Last);
        Assert.Single(api.Registered);
    }

    [Fact]
    public void Invalid_text_is_reported_and_nothing_is_registered()
    {
        var api = new FakeHotkeyApi();
        using var m = new HotkeyManager(api);
        var st = m.Apply(true, "F");
        Assert.Equal(HotkeyState.Invalid, st.State);
        Assert.True(st.IsProblem);
        Assert.Empty(api.Log);
    }

    [Fact]
    public void Taken_hotkey_gives_a_clear_message_and_the_first_free_alternative()
    {
        var api = new FakeHotkeyApi();
        api.Taken.Add((HotkeyModifiers.Win | HotkeyModifiers.Shift, 'F'));
        api.Taken.Add((Hotkey.Alternatives[0].Modifiers, Hotkey.Alternatives[0].VirtualKey));   // first suggestion is taken too
        using var m = new HotkeyManager(api);

        var st = m.Apply(true, "Win+Shift+F");

        Assert.Equal(HotkeyState.Conflict, st.State);
        Assert.Contains("already in use", st.Message);
        Assert.Contains("Win+Shift+F", st.Message);
        Assert.Equal(Hotkey.Alternatives[1].ToStorageString(), st.Suggestion);
        Assert.Contains(Hotkey.Alternatives[1].ToDisplayString(), st.Message);
        Assert.Empty(api.Registered);   // the probe released the alternative again, nothing stays registered
    }

    [Fact]
    public void Taken_hotkey_without_any_free_alternative_says_so()
    {
        var api = new FakeHotkeyApi();
        api.Taken.Add((HotkeyModifiers.Win | HotkeyModifiers.Shift, 'F'));
        foreach (var a in Hotkey.Alternatives) api.Taken.Add((a.Modifiers, a.VirtualKey));
        using var m = new HotkeyManager(api);
        var st = m.Apply(true, "Win+Shift+F");
        Assert.Equal(HotkeyState.Conflict, st.State);
        Assert.Null(st.Suggestion);
        Assert.Contains("another shortcut", st.Message);
    }

    [Fact]
    public void Other_windows_errors_are_reported_with_the_code()
    {
        var api = new FakeHotkeyApi { FailWithCode = 87 };
        using var m = new HotkeyManager(api);
        var st = m.Apply(true, "Win+Shift+F");
        Assert.Equal(HotkeyState.Error, st.State);
        Assert.Contains("87", st.Message);
    }

    [Fact]
    public void Dispose_releases_the_hotkey()
    {
        var api = new FakeHotkeyApi();
        var m = new HotkeyManager(api);
        m.Apply(true, "Win+Shift+F");
        m.Dispose();
        Assert.Empty(api.Registered);
    }
}
