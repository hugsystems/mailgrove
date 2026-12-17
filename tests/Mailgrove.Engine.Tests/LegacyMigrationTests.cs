using System.Text;
using System.Text.Json;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Links;
using Xunit;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// Take-over of the data folder and the scheduled task of the old product name (Mailtresor). Only temporary folders and a fake
/// process runner: neither the real %LOCALAPPDATA% nor the real Task Scheduler is touched.
/// </summary>
[Collection("process-environment")]   // one test sets MAILGROVE_DATA_DIR, which DataDirEnvironmentTests reads at the same time otherwise
public class LegacyMigrationTests : IDisposable
{
    private readonly TempDir _t = new();
    private string OldDir => _t.Combine("Local", "Mailtresor");
    private string NewDir => _t.Combine("Local", "Mailgrove");

    public void Dispose() => _t.Dispose();

    private void MakeOld(string? localDataDir = null)
    {
        Directory.CreateDirectory(Path.Combine(OldDir, "logs"));
        Directory.CreateDirectory(Path.Combine(OldDir, "staging", "sub"));
        var settings = new AppSettings { Storages = [StorageTarget.CreateDefaultLocal()], LocalDataDir = localDataDir ?? OldDir };
        File.WriteAllText(Path.Combine(OldDir, "settings.json"), JsonSerializer.Serialize(settings, SettingsService.JsonOptions));
        File.WriteAllText(Path.Combine(OldDir, "index.db"), "index-bytes");
        File.WriteAllText(Path.Combine(OldDir, "logs", "agent-20261201.log"), "alt");
        File.WriteAllText(Path.Combine(OldDir, "staging", "sub", "a.eml"), "mail");
    }

    [Fact]
    public void Moves_the_old_folder_and_leaves_a_marker_behind()
    {
        MakeOld();

        var result = LegacyDataMigration.Run(OldDir, NewDir);

        Assert.Equal(LegacyDataOutcome.Moved, result.Outcome);
        Assert.Equal("index-bytes", File.ReadAllText(Path.Combine(NewDir, "index.db")));
        Assert.Equal("mail", File.ReadAllText(Path.Combine(NewDir, "staging", "sub", "a.eml")));
        Assert.Equal("alt", File.ReadAllText(Path.Combine(NewDir, "logs", "agent-20261201.log")));
        Assert.False(File.Exists(Path.Combine(OldDir, "index.db")));
        Assert.False(File.Exists(Path.Combine(OldDir, "settings.json")));
        var marker = Path.Combine(OldDir, LegacyIdentity.MovedMarkerFileName);
        Assert.Equal("MOVED-TO-MAILGROVE.txt", Path.GetFileName(marker));
        Assert.True(File.Exists(marker));
        Assert.Contains(NewDir, File.ReadAllText(marker));
    }

    [Fact]
    public void Points_localDataDir_in_the_settings_to_the_new_folder()
    {
        MakeOld();

        LegacyDataMigration.Run(OldDir, NewDir);

        var settings = new SettingsService(Path.Combine(NewDir, "settings.json")).Load();
        Assert.Equal(NewDir, settings.LocalDataDir);
        Assert.Single(settings.Storages);   // the rest of the file is unchanged
    }

    [Fact]
    public void A_data_folder_chosen_by_the_user_stays_in_the_settings()
    {
        var custom = _t.Combine("D-Laufwerk", "MeineDaten");
        MakeOld(custom);

        LegacyDataMigration.Run(OldDir, NewDir);

        Assert.Equal(custom, new SettingsService(Path.Combine(NewDir, "settings.json")).Load().LocalDataDir);
    }

    [Fact]
    public void Does_nothing_when_the_new_folder_exists_already()
    {
        MakeOld();
        Directory.CreateDirectory(NewDir);
        File.WriteAllText(Path.Combine(NewDir, "settings.json"), "{}");

        var result = LegacyDataMigration.Run(OldDir, NewDir);

        Assert.Equal(LegacyDataOutcome.NotNeeded, result.Outcome);
        Assert.Equal("{}", File.ReadAllText(Path.Combine(NewDir, "settings.json")));   // not overwritten
        Assert.True(File.Exists(Path.Combine(OldDir, "settings.json")));                // old data untouched
        Assert.False(File.Exists(Path.Combine(OldDir, LegacyIdentity.MovedMarkerFileName)));
    }

    [Fact]
    public void Does_nothing_without_an_old_settings_file()
    {
        Directory.CreateDirectory(OldDir);
        File.WriteAllText(Path.Combine(OldDir, "index.db"), "x");

        Assert.Equal(LegacyDataOutcome.NotNeeded, LegacyDataMigration.Run(OldDir, NewDir).Outcome);
        Assert.False(Directory.Exists(NewDir));
        Assert.False(Directory.Exists(Path.Combine(_t.Path, "Local", "nothing")));
        Assert.Equal(LegacyDataOutcome.NotNeeded, LegacyDataMigration.Run(_t.Combine("gibt", "es", "nicht"), NewDir).Outcome);
    }

    [Fact]
    public void Runs_only_once()
    {
        MakeOld();
        Assert.Equal(LegacyDataOutcome.Moved, LegacyDataMigration.Run(OldDir, NewDir).Outcome);
        Assert.Equal(LegacyDataOutcome.NotNeeded, LegacyDataMigration.Run(OldDir, NewDir).Outcome);
    }

    [Fact]
    public void A_new_folder_with_only_the_addin_log_is_merged()
    {
        MakeOld();
        Directory.CreateDirectory(Path.Combine(NewDir, "logs"));
        File.WriteAllText(Path.Combine(NewDir, "logs", "outlook-addin.log"), "addin");

        var result = LegacyDataMigration.Run(OldDir, NewDir);

        Assert.Equal(LegacyDataOutcome.Moved, result.Outcome);
        Assert.Equal("addin", File.ReadAllText(Path.Combine(NewDir, "logs", "outlook-addin.log")));
        Assert.Equal("alt", File.ReadAllText(Path.Combine(NewDir, "logs", "agent-20261201.log")));
        Assert.Equal("index-bytes", File.ReadAllText(Path.Combine(NewDir, "index.db")));
        Assert.Equal(NewDir, new SettingsService(Path.Combine(NewDir, "settings.json")).Load().LocalDataDir);
        Assert.True(File.Exists(Path.Combine(OldDir, LegacyIdentity.MovedMarkerFileName)));
    }

    [Fact]
    public void Falls_back_to_copying_when_the_folder_cannot_be_moved()
    {
        MakeOld();
        // A folder with a file open without sharing cannot be renamed on Windows: Directory.Move fails, copying still works for the others.
        using var held = new FileStream(Path.Combine(OldDir, "staging", "sub", "a.eml"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var result = LegacyDataMigration.Run(OldDir, NewDir);

        Assert.Equal(LegacyDataOutcome.Copied, result.Outcome);
        Assert.Equal("index-bytes", File.ReadAllText(Path.Combine(NewDir, "index.db")));
        Assert.Equal("mail", File.ReadAllText(Path.Combine(NewDir, "staging", "sub", "a.eml")));
        Assert.True(File.Exists(Path.Combine(OldDir, "index.db")));   // copy: the old data stays
        Assert.True(File.Exists(Path.Combine(OldDir, LegacyIdentity.MovedMarkerFileName)));
        Assert.Equal(NewDir, new SettingsService(Path.Combine(NewDir, "settings.json")).Load().LocalDataDir);
    }

    [Fact]
    public void Environment_override_means_no_migration_for_the_real_folders()
    {
        var before = Environment.GetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable, _t.Combine("override"));
            Assert.Equal(LegacyDataOutcome.NotNeeded, LegacyDataMigration.RunForCurrentUser().Outcome);
        }
        finally { Environment.SetEnvironmentVariable(AppSettings.DataDirEnvironmentVariable, before); }
    }

    // ------------------------------------------------------------------ scheduled task

    private sealed class FakeRunner : IProcessRunner
    {
        public List<string[]> Calls { get; } = [];
        public string? LegacyXml { get; set; }
        public int DeleteExit { get; set; }

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            Calls.Add(arguments.ToArray());
            switch (arguments[0])
            {
                case "/Query": return Task.FromResult(LegacyXml is null ? new ProcessResult(1, "FEHLER") : new ProcessResult(0, LegacyXml));
                case "/Delete": return Task.FromResult(new ProcessResult(DeleteExit, ""));
                default: return Task.FromResult(new ProcessResult(0, ""));
            }
        }
    }

    private static string TaskXml(string command) =>
        "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n<Task version=\"1.4\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Actions Context=\"Author\"><Exec><Command>" +
        command + "</Command><Arguments>run --scheduled</Arguments></Exec></Actions></Task>";

    private const string NewAgent = @"C:\Program Files\Mailgrove\Mailgrove.Agent.exe";

    [Fact]
    public async Task Task_of_mailtresor_is_removed_and_recreated_for_the_new_agent()
    {
        var runner = new FakeRunner { LegacyXml = TaskXml(@"C:\Users\x\AppData\Local\MailtresorPreview\app\Mailtresor.Agent.exe") };

        var outcome = await LegacyTaskMigration.MigrateAsync(runner, new ScheduleSettings { Enabled = true }, NewAgent, default);

        Assert.Equal(LegacyTaskOutcome.RemovedAndRecreated, outcome);
        Assert.Contains(runner.Calls, c => c[0] == "/Delete" && c[2] == LegacyIdentity.TaskName);
        Assert.Contains(runner.Calls, c => c[0] == "/Create" && c[2] == SchedulerService.TaskName);
        Assert.Equal("\\Mailgrove\\ArchiveRun", SchedulerService.TaskName);
    }

    [Fact]
    public async Task Disabled_schedule_only_removes_the_old_task()
    {
        var runner = new FakeRunner { LegacyXml = TaskXml(@"C:\x\Mailtresor.Agent.exe") };

        var outcome = await LegacyTaskMigration.MigrateAsync(runner, new ScheduleSettings { Enabled = false }, NewAgent, default);

        Assert.Equal(LegacyTaskOutcome.Removed, outcome);
        Assert.DoesNotContain(runner.Calls, c => c[0] == "/Create");
    }

    [Fact]
    public async Task Task_that_starts_something_else_is_left_alone()
    {
        var runner = new FakeRunner { LegacyXml = TaskXml(@"C:\Tools\backup.exe") };

        var outcome = await LegacyTaskMigration.MigrateAsync(runner, new ScheduleSettings { Enabled = true }, NewAgent, default);

        Assert.Equal(LegacyTaskOutcome.ForeignTask, outcome);
        Assert.DoesNotContain(runner.Calls, c => c[0] is "/Delete" or "/Create");
    }

    [Fact]
    public async Task Missing_old_task_is_not_an_error()
    {
        var runner = new FakeRunner();

        Assert.Equal(LegacyTaskOutcome.NotPresent, await LegacyTaskMigration.MigrateAsync(runner, new ScheduleSettings(), NewAgent, default));
        Assert.Single(runner.Calls);
    }

    [Fact]
    public async Task Failing_delete_is_reported_and_nothing_is_created()
    {
        var runner = new FakeRunner { LegacyXml = TaskXml(@"C:\x\Mailtresor.Agent.exe"), DeleteExit = 1 };

        Assert.Equal(LegacyTaskOutcome.Failed, await LegacyTaskMigration.MigrateAsync(runner, new ScheduleSettings { Enabled = true }, NewAgent, default));
        Assert.DoesNotContain(runner.Calls, c => c[0] == "/Create");
    }
}
