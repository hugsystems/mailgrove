using Mailgrove.Localization;

namespace Mailgrove.Engine;

public enum SettingsHealthState { Ok, Missing, Damaged }

/// <summary>Result of <see cref="SettingsService.Inspect"/>. <paramref name="BackupUsable"/>: settings.json.bak exists and can be read.</summary>
public sealed record SettingsHealth(SettingsHealthState State, string? Problem, bool BackupUsable)
{
    public bool CanRestoreLastWorking => State == SettingsHealthState.Damaged && BackupUsable;
}

/// <summary>
/// D-03: a damaged settings.json made "run" exit 1 without a trace; the app kept showing the last success. This writes what a run
/// would have written: State=Failed with a plain message in status.json, a history entry and a log line. The last success time stays.
/// </summary>
public static class SettingsFailureReport
{
    /// <returns>The plain message that was written (also shown by the app).</returns>
    public static string Write(string settingsPath, string technicalDetail, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        var message = Loc.Get("Settings.Damaged");
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(settingsPath))!;
            var log = new FileLog(Path.Combine(dir, "logs"), clock);
            log.Error($"settings.json is damaged: {technicalDetail}");
            var status = new RunStatusStore(dir, log);
            var now = clock.GetUtcNow();
            var previous = status.Read();
            status.Write((previous ?? new RunStatus()) with
            {
                State = RunState.Failed,
                StartedAt = now,
                FinishedAt = now,
                Phase = null,
                CurrentAccountId = null,
                CurrentItem = null,
                Added = 0,
                Duplicates = 0,
                Deleted = 0,
                Errors = [message],
            });
            new RunHistory(dir).AppendAsync(new RunHistoryEntry(now, now, RunState.Failed, 0, 0, 0, 0, [message], false)).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Reporting must not hide the original error from the caller.
        }
        return message;
    }
}
