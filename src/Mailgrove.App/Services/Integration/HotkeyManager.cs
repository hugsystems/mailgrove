using Mailgrove.App.Helpers;
using Mailgrove.Localization;
namespace Mailgrove.App.Services.Integration;

public readonly record struct HotkeyRegisterResult(bool Ok, int ErrorCode)
{
    public const int ErrorHotkeyAlreadyRegistered = 1409;
    public bool IsConflict => !Ok && ErrorCode == ErrorHotkeyAlreadyRegistered;
}

/// <summary>Seam for RegisterHotKey/UnregisterHotKey so that the logic is testable without taking real hotkeys.</summary>
public interface IHotkeyApi
{
    HotkeyRegisterResult TryRegister(int id, HotkeyModifiers modifiers, int virtualKey);
    void Unregister(int id);
}

public enum HotkeyState { Disabled, Active, Invalid, Conflict, Error }

/// <summary>Outcome of applying the hotkey setting. <see cref="Suggestion"/> is a free alternative (stored text) after a conflict.</summary>
public sealed record HotkeyStatus(HotkeyState State, string Message, string? Suggestion = null)
{
    public bool IsActive => State == HotkeyState.Active;
    public bool IsProblem => State is HotkeyState.Invalid or HotkeyState.Conflict or HotkeyState.Error;
    public static HotkeyStatus Off { get; } = new(HotkeyState.Disabled, L10n.Get("Hotkey.Off"));
}

/// <summary>Owns the one global hotkey of the quick search: (re-)registers it from the settings and explains problems.</summary>
public sealed class HotkeyManager : IDisposable
{
    public const int HotkeyId = 0x4D54;

    private readonly IHotkeyApi _api;
    private bool _registered;

    public HotkeyManager(IHotkeyApi api) => _api = api;

    public HotkeyStatus Current { get; private set; } = HotkeyStatus.Off;

    public HotkeyStatus Apply(bool enabled, string? hotkeyText)
    {
        Unregister();
        if (!enabled) return Current = HotkeyStatus.Off;

        if (!Hotkey.TryParse(hotkeyText, out var hotkey, out var error))
            return Current = new HotkeyStatus(HotkeyState.Invalid, error ?? L10n.Get("Hotkey.Invalid"));

        var result = _api.TryRegister(HotkeyId, hotkey.Modifiers, hotkey.VirtualKey);
        if (result.Ok)
        {
            _registered = true;
            return Current = new HotkeyStatus(HotkeyState.Active, L10n.Format("Hotkey.Active", hotkey.ToDisplayString()));
        }
        if (result.IsConflict)
        {
            var alt = FindFreeAlternative(hotkey);
            var text = L10n.Format("Hotkey.Taken", NoBreak(hotkey.ToDisplayString()));
            text += alt is { } a
                ? " " + L10n.Format("Hotkey.Suggestion", NoBreak(a.ToDisplayString()))
                : " " + L10n.Get("Hotkey.ChooseOther");
            return Current = new HotkeyStatus(HotkeyState.Conflict, text, alt?.ToStorageString());
        }
        return Current = new HotkeyStatus(HotkeyState.Error,
            L10n.Format("Hotkey.Error", hotkey.ToDisplayString(), result.ErrorCode));
    }

    /// <summary>"Strg+Alt+S" must not wrap at "+": U+2060 WORD JOINER after each plus keeps the shortcut on one line.</summary>
    private static string NoBreak(string shortcut) => shortcut.Replace("+", "+\u2060");

    /// <summary>Tries the alternatives for a moment (register and release at once) and returns the first free one.</summary>
    private Hotkey? FindFreeAlternative(Hotkey taken)
    {
        foreach (var candidate in Hotkey.Alternatives)
        {
            if (candidate == taken) continue;
            var r = _api.TryRegister(HotkeyId, candidate.Modifiers, candidate.VirtualKey);
            if (!r.Ok) continue;
            _api.Unregister(HotkeyId);
            return candidate;
        }
        return null;
    }

    private void Unregister()
    {
        if (!_registered) return;
        _api.Unregister(HotkeyId);
        _registered = false;
    }

    public void Dispose()
    {
        Unregister();
        Current = HotkeyStatus.Off;
    }
}
