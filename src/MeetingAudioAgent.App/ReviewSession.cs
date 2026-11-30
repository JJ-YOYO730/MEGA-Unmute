using System.Security.Cryptography;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.App;

/// <summary>Review a stable offline copy without opening the source databases with SQLite.</summary>
internal static class ReviewSession
{
    private static readonly string[] CalendarFiles = ["settings.dpapi", "snapshot.dpapi"];

    internal static AppPaths Capture(AppPaths source, string? previewRoot = null)
    {
        if (!File.Exists(source.DatabasePath) && !File.Exists(source.MeetingsDatabasePath))
            throw new InvalidOperationException("没有找到可预览的数据，请用 --data-dir 指定已有录音资料目录。");
        using var guard = new Mutex(false, "Local\\MeetingAudioAgent-" + App.GetInstanceIdentity(source.DataRoot));
        bool held;
        try { held = guard.WaitOne(0); }
        catch (AbandonedMutexException) { held = true; }
        if (!held) throw new InvalidOperationException($"{App.ProductName} 正在使用这份资料。请先退出使用该资料的窗口，再建立离线预览；预览不会停止已有任务。");
        var paths = new AppPaths(Path.Combine(previewRoot ?? Path.Combine(Path.GetTempPath(), "MeetingAudioAgent-Preview"),
            DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]));
        try
        {
            paths.EnsureDirectories();
            var calendarDirectory = Path.Combine(source.DataRoot, "calendar");
            ValidateCalendarPaths(calendarDirectory);
            var files = new[] { "agent.db", "meetings.db", "voices.db", "assistant.db" }
                .SelectMany(name => new[] { name, name + "-wal" })
                .Concat(CalendarFiles.Select(name => Path.Combine("calendar", name))).ToArray();
            var hashes = files.ToDictionary(name => name, name => CopyFileAndHash(
                Path.Combine(source.DataRoot, name), Path.Combine(paths.DataRoot, name)));
            ValidateCalendarPaths(calendarDirectory);
            foreach (var name in files)
                if (hashes[name] != Hash(Path.Combine(source.DataRoot, name)) || hashes[name] != Hash(Path.Combine(paths.DataRoot, name)))
                    throw new IOException("复制期间资料发生变化，未启动预览。请等待资料停止更新后重试。");
            RejectActiveTextJobs(paths);
            var settings = new SettingsService(source).Load();
            settings.InputDirectories = [];
            settings.AutoProcessNewRecordings = settings.AutoGenerateMinutes = false;
            settings.OutputDirectory = Path.Combine(paths.DataRoot, "exports");
            new SettingsService(paths).Save(settings);
            return paths;
        }
        catch
        {
            try { if (Directory.Exists(paths.DataRoot)) Directory.Delete(paths.DataRoot, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { System.Diagnostics.Debug.WriteLine("无法清理未完成的离线预览：" + error.Message); }
            throw;
        }
        finally { guard.ReleaseMutex(); }
    }

    private static void ValidateCalendarPaths(string directory)
    {
        CheckPlainPath(directory, FileAttributes.Directory);
        foreach (var name in CalendarFiles) CheckPlainPath(Path.Combine(directory, name), 0);

        static void CheckPlainPath(string path, FileAttributes expected)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != expected)
                throw new IOException($"离线预览无法复制日历：{Path.GetFileName(path)} 必须是普通文件或目录，不能使用链接。");
        }
    }

    private static string? CopyFileAndHash(string sourcePath, string targetPath)
    {
        using var input = OpenSource(sourcePath);
        if (input is null) return null;
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        using var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var hash = CopyAndHash(input, output);
        output.Flush(flushToDisk: true);
        return hash;
    }

    internal static string CopyAndHash(Stream input, Stream output)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        int count;
        while ((count = input.Read(buffer)) > 0)
        {
            hash.AppendData(buffer.AsSpan(0, count));
            output.Write(buffer.AsSpan(0, count));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string? Hash(string path)
    {
        using var input = OpenSource(path);
        return input is null ? null : Convert.ToHexString(SHA256.HashData(input));
    }

    private static FileStream? OpenSource(string path)
    {
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void RejectActiveTextJobs(AppPaths paths)
    {
        if (!File.Exists(paths.MeetingsDatabasePath)) return;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.MeetingsDatabasePath, Pooling = false }.ToString());
        connection.Open();
        using var table = connection.CreateCommand(); table.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='jobs'";
        if (Convert.ToInt32(table.ExecuteScalar()) == 0) return;
        using var command = connection.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM jobs WHERE state IN ($queued,$generating)";
        command.Parameters.AddWithValue("$queued", (int)MinutesJobState.Queued); command.Parameters.AddWithValue("$generating", (int)MinutesJobState.Generating);
        if (Convert.ToInt32(command.ExecuteScalar()) > 0)
            throw new InvalidOperationException("这份资料仍有排队或整理中的文字任务，当前离线预览仅支持稳定结果。请待原任务结束后重试；原任务状态未修改。");
    }
}

internal sealed class OfflineAsrClient : IAsrClient
{
    public Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default) =>
        Task.FromException<AsrResponse>(new AsrConfigurationException("离线预览已禁止音频服务请求。"));
}

internal sealed class OfflineTextClient : ITextCompletionClient
{
    public Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt, CancellationToken ct = default) =>
        Task.FromException<string>(new GenerationFailureException("离线预览已禁止文字服务请求。"));
    public Task<TextConnectionResult> TestConnectionAsync(TextApiConfiguration configuration, string? unsavedApiKey = null, CancellationToken ct = default) =>
        Task.FromResult(new TextConnectionResult(false, "离线预览不发送服务请求，请在正常版本中测试连接。"));
}
