using Mailgrove.App.Helpers;
namespace Mailgrove.App.ViewModels;

/// <summary>State of the auto-save shown next to the heading of the settings.</summary>
public enum SaveState { Idle, Pending, Saving, Saved, Failed }

/// <summary>One-sentence explanations of the schedule modes (assistant and settings).</summary>
public static class ScheduleTexts
{
    public static string Hourly => L10n.Get("Schedule.Hourly");
    public static string Daily => L10n.Get("Schedule.Daily");
    public static string Manual => L10n.Get("Schedule.Manual");

    public static string Explanation(int mode) => mode switch
    {
        1 => L10n.Get("Schedule.DailyHint"),
        2 => L10n.Get("Schedule.ManualHint"),
        _ => L10n.Get("Schedule.HourlyHint"),
    };

    public static string Name(int mode) => mode switch { 1 => Daily, 2 => Manual, _ => Hourly };
}
