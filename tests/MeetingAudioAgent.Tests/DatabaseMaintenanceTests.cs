using System.Text.Json;
using System.Text.Json.Nodes;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Tests;

public sealed class DatabaseMaintenanceTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("unmute-maintenance-");
    private AppPaths Paths => new(folder.FullName);

    private SqliteConnection Setup()
    {
        using var meetings = SqliteDatabase.Open(Paths.MeetingsDatabasePath);
        Execute(meetings, "CREATE TABLE meetings(id); CREATE TABLE jobs(id); CREATE TABLE versions(id);");
        var agent = SqliteDatabase.Open(Paths.DatabasePath);
        Execute(agent, "CREATE TABLE recordings(id); CREATE TABLE utterances(text); CREATE TABLE chunks(id);");
        return agent;
    }

    private static void Execute(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string ReadText(AppPaths paths)
    {
        using var db = SqliteDatabase.Open(paths.DatabasePath, readOnly: true);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT text FROM utterances";
        return (string)command.ExecuteScalar()!;
    }

    [Fact]
    public void Empty_root_and_missing_mandatory_databases_do_not_create_new_files()
    {
        var report = DatabaseMaintenance.Check(Paths);
        Assert.False(report.Passed);
        Assert.Equal(2, report.Failures.Count);
        Assert.Empty(folder.GetFileSystemInfos());
        Assert.Throws<InvalidDataException>(() => DatabaseMaintenance.CreateBackup(Paths));
        Assert.Empty(Directory.GetFileSystemEntries(DatabaseMaintenance.BackupRoot(Paths)));
    }

    [Fact]
    public void Backup_includes_committed_WAL_data_and_restore_creates_a_separate_verified_directory()
    {
        using var db = Setup();
        Execute(db, "INSERT INTO utterances VALUES('原始记录');");
        File.WriteAllText(Paths.CredentialPath, "fake-key");
        File.WriteAllText(Paths.SettingsPath, "private-paths");
        File.WriteAllBytes(Path.Combine(folder.FullName, "unknown.db"), [1, 2, 3]);
        var report = DatabaseMaintenance.Check(Paths);
        Assert.True(report.Passed);
        Assert.Equal(2, report.Checked);
        var backup = DatabaseMaintenance.CreateBackup(Paths);
        Assert.Equal(new[] { "agent.db", "meetings.db", "unmute-databases.json" },
            Directory.GetFiles(backup).Select(Path.GetFileName).Order().ToArray());
        Assert.DoesNotContain("原始记录", File.ReadAllText(Path.Combine(backup, "unmute-databases.json")));
        Execute(db, "UPDATE utterances SET text='后来修改';");
        var copy = DatabaseMaintenance.RestoreCopy(Paths, backup);
        Assert.NotEqual(backup, copy);
        Assert.Equal("原始记录", ReadText(new(copy)));
        Assert.Equal("后来修改", ReadText(Paths));
        Assert.NotEqual(copy, DatabaseMaintenance.RestoreCopy(Paths, backup));
    }

    [Fact]
    public void An_intervening_commit_abandons_the_whole_set_and_leaves_current_data_available()
    {
        using var agent = Setup();
        Assert.Throws<IOException>(() => DatabaseMaintenance.CreateBackup(Paths, beforeVerify: () =>
            Execute(agent, "INSERT INTO utterances VALUES('并发写入');")));
        Assert.Equal("并发写入", ReadText(Paths));
        Assert.Empty(Directory.GetFileSystemEntries(DatabaseMaintenance.BackupRoot(Paths)));
    }

    [Fact]
    public void Missing_schema_corruption_and_foreign_key_problems_are_localized_without_path_or_row_leaks()
    {
        using var db = Setup();
        Execute(db, """
            PRAGMA foreign_keys=OFF;
            CREATE TABLE parent(id PRIMARY KEY);
            CREATE TABLE child(id REFERENCES parent(id));
            INSERT INTO child VALUES('私密记录');
            """);
        using var voice = SqliteDatabase.Open(Paths.VoicesDatabasePath);
        Execute(voice, "CREATE TABLE persons(id);");
        File.WriteAllText(Path.Combine(folder.FullName, "assistant.db"), "不可读取的内容");
        var report = DatabaseMaintenance.Check(Paths);
        Assert.False(report.Passed);
        Assert.Equal(new[] { "录音和转写", "人物声音", "跟进任务" }, report.Failures);
        Assert.DoesNotContain("私密记录", report.Description);
        Assert.DoesNotContain("不可读取", report.Description);
        Assert.DoesNotContain(folder.FullName, report.Description);
        Assert.ThrowsAny<Exception>(() => DatabaseMaintenance.CreateBackup(Paths));
        Assert.Empty(Directory.GetFileSystemEntries(DatabaseMaintenance.BackupRoot(Paths)));
    }

    [Theory]
    [InlineData("path")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("checksum")]
    [InlineData("pending")]
    [InlineData("modified")]
    public void Bad_backups_never_overwrite_live_data_or_publish_a_partial_restore(string fault)
    {
        using var db = Setup();
        Execute(db, "INSERT INTO utterances VALUES('原始记录');");
        var backup = DatabaseMaintenance.CreateBackup(Paths);
        var manifest = Path.Combine(backup, "unmute-databases.json");
        var value = JsonNode.Parse(File.ReadAllText(manifest))!;
        var files = value["Files"]!.AsArray();
        var file = Path.Combine(backup, "agent.db");
        switch (fault)
        {
            case "path": files[0]!["Name"] = "../agent.db"; break;
            case "missing": files.RemoveAt(1); break;
            case "duplicate": files.Add(files[0]!.DeepClone()); break;
            case "checksum": files[0]!["Sha256"] = "bad"; break;
            case "pending": File.WriteAllBytes(file + "-wal", [1, 2]); break;
            case "modified": File.AppendAllText(file, "bad"); break;
        }
        File.WriteAllText(manifest, value.ToJsonString());
        Assert.Throws<InvalidDataException>(() => DatabaseMaintenance.RestoreCopy(Paths, backup));
        Assert.Equal("原始记录", ReadText(Paths));
        Assert.Equal(backup, Assert.Single(Directory.GetDirectories(DatabaseMaintenance.BackupRoot(Paths))));
    }

    [Fact]
    public void Cancellation_before_and_during_backup_never_publishes_a_partial_copy()
    {
        using var db = Setup();
        using var token = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => DatabaseMaintenance.CreateBackup(Paths, token.Token, token.Cancel));
        Assert.Throws<OperationCanceledException>(() => DatabaseMaintenance.Check(Paths, token.Token));
        Assert.Empty(Directory.GetFileSystemEntries(DatabaseMaintenance.BackupRoot(Paths)));
    }

    public void Dispose() => folder.Delete(recursive: true);
}
