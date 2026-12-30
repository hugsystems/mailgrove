using Mailgrove.App.Services.Integration;

namespace Mailgrove.App.Tests;

/// <summary>Windows can refuse the tray icon (no taskbar yet at sign-in, Explorer hangs). The app starts anyway and never hides its window without an icon.</summary>
public class TrayPresenceTests
{
    private sealed class ScriptedIcon(int failures) : ITrayIcon
    {
        public int Attempts { get; private set; }
        public bool IsCreated { get; set; }
        public void Create()
        {
            Attempts++;
            if (Attempts <= failures) throw new InvalidOperationException("TryCreate failed.");
            IsCreated = true;
        }
    }

    private readonly List<string> _log = [];

    [Fact]
    public void A_refused_icon_does_not_stop_the_start_and_is_logged()
    {
        var tray = new TrayPresence(new ScriptedIcon(int.MaxValue), _log.Add);

        Assert.False(tray.TryShow());

        Assert.False(tray.IsVisible);
        Assert.Contains("TryCreate failed.", Assert.Single(_log));
    }

    [Fact]
    public void A_later_attempt_brings_the_icon_and_the_log_holds_one_line_for_the_failures_and_one_for_the_success()
    {
        var icon = new ScriptedIcon(3);
        var tray = new TrayPresence(icon, _log.Add);

        Assert.Equal([false, false, false, true], Enumerable.Range(0, 4).Select(_ => tray.TryShow()));

        Assert.True(tray.IsVisible);
        Assert.Equal(2, _log.Count);
        Assert.True(tray.TryShow());
        Assert.Equal(4, icon.Attempts);   // an icon that is there is not created again
    }

    [Theory]
    [InlineData(true, 0, true)]             // the icon is there: hide
    [InlineData(true, 1, true)]             // it was missing, but the attempt on closing brings it: hide
    [InlineData(true, int.MaxValue, false)] // no icon: closing ends the app
    [InlineData(false, 0, false)]           // the user does not want the tray
    public void Closing_hides_the_window_only_with_an_icon(bool minimizeToTray, int failures, bool hides)
    {
        var tray = new TrayPresence(new ScriptedIcon(failures), _log.Add);
        tray.TryShow();

        Assert.Equal(hides, tray.HidesOnClose(minimizeToTray));
    }

    /// <summary>Explorer restarted and the icon did not come back: the state now counts, not the one at the start.</summary>
    [Fact]
    public void An_icon_that_was_lost_counts_as_missing()
    {
        var icon = new ScriptedIcon(0);
        var tray = new TrayPresence(icon, _log.Add);
        Assert.True(tray.TryShow());

        icon.IsCreated = false;

        Assert.False(tray.IsVisible);
        Assert.True(tray.HidesOnClose(true));
        Assert.Equal(2, icon.Attempts);
    }

    /// <summary>Started with --tray, or hidden before the icon was lost: after some attempts the window has to come back.</summary>
    [Fact]
    public void A_hidden_window_is_needed_again_after_some_failed_attempts_and_not_once_the_icon_is_there()
    {
        var tray = new TrayPresence(new ScriptedIcon(TrayPresence.AttemptsBeforeWindow), _log.Add);
        for (var i = 1; i < TrayPresence.AttemptsBeforeWindow; i++) { tray.TryShow(); Assert.False(tray.NeedsWindow); }

        tray.TryShow();
        Assert.True(tray.NeedsWindow);

        tray.TryShow();
        Assert.False(tray.NeedsWindow);
    }

    [Fact]
    public void A_refused_tooltip_is_logged_and_does_not_escape()
    {
        var tray = new TrayPresence(new ScriptedIcon(0), _log.Add);

        tray.Update(() => throw new InvalidOperationException("UpdateToolTip failed."));

        Assert.Contains("UpdateToolTip failed.", Assert.Single(_log));
    }
}
