using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Export;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Tests;

public sealed class UnifiedArchiveLayoutTests : IDisposable
{
    [Fact]
    public void Daily_paths_are_calendar_checked_across_years_and_reject_untrusted_index_segments()
    {
        const string week = "2026-12-28至2027-01-03";
        var friday = Path.Combine(week, "2027-01-01 星期五");
        Assert.Equal(friday, UnifiedArchiveLayout.DayBucket(new DateOnly(2027, 1, 1)));
        Assert.True(UnifiedArchiveLayout.IsDayBucket(friday));
        Assert.True(UnifiedArchiveLayout.IsDayBucket(Path.Combine(week, "2027-01-03 星期日")));
        Assert.False(UnifiedArchiveLayout.IsDayBucket(Path.Combine(week, "2027-01-04 星期一")));
        Assert.False(UnifiedArchiveLayout.IsDayBucket(Path.Combine(week, "2027-01-03 星期四")));
        Assert.False(UnifiedArchiveLayout.IsDayBucket(Path.Combine(week, "..", "2027-01-01 星期五")));
        Assert.False(UnifiedArchiveLayout.IsDayBucket(Path.Combine(week, "2027-02-30 星期日")));
        Assert.False(UnifiedArchiveLayout.IsDayBucket(friday + " "));
        Assert.False(UnifiedArchiveLayout.IsDayBucket(null));
    }

    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("unified-archive-");
    private string DataRoot => Path.Combine(root.FullName, "app-data");
    private string ArchiveRoot => Path.Combine(root.FullName, "Unmute");

    [Fact]
    public void Naming_helpers_produce_weekly_per_meeting_layout_and_ignore_legacy_cleanup_dir()
    {
        var day = new DateOnly(2026, 12, 10);
        var time = new TimeOnly(10, 29);
        Assert.EndsWith(Path.DirectorySeparatorChar + "Unmute", UnifiedArchiveLayout.DefaultRootPath);
        Assert.Equal("2026-12-07至2026-12-13", UnifiedArchiveLayout.WeekBucket(day));
        Assert.Equal("10-29 示例项目／季度评审", UnifiedArchiveLayout.FolderStem(day, time, "示例项目/季度评审"));
        Assert.Equal("原始录音.mp3", UnifiedArchiveLayout.RawAudioFileName(day, "示例项目/季度评审", ".mp3"));
        Assert.Equal("原始录音-02.mp3", UnifiedArchiveLayout.RawAudioFileName(day, "示例项目/季度评审", ".mp3", 2));
        Assert.Equal("原始转写稿.md", UnifiedArchiveLayout.TranscriptName);
        Assert.Equal("会议纪要.html", UnifiedArchiveLayout.MinutesName);
        Assert.True(UnifiedArchiveLayout.IsIgnoredDirectoryName("_旧归档待清理"));
        Assert.True(UnifiedArchiveLayout.IsIgnoredDirectoryName("_backup"));
        Assert.False(UnifiedArchiveLayout.IsIgnoredDirectoryName("2026-12-07至2026-12-13"));
    }

    [Fact]
    public void Transcript_and_minutes_coexist_in_single_meeting_folder_with_only_md_and_html()
    {
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(ArchiveRoot);

        var id = Guid.NewGuid();
        var localStart = new DateTimeOffset(2026, 12, 10, 10, 29, 0, TimeSpan.FromHours(8));
        var title = "季度架构评审会议";
        var recording = new RecordingSummary(id, "test.mp3", RecordingState.Completed, null, null, 1000, 1, 1, null);
        var utterance = new Utterance(Guid.NewGuid(), id, Guid.NewGuid(), 0, "你好世界", null, null, 0, 1000, 0, 1000, null, null, IdentitySource.Unknown, false, null, false, null, null);
        var doc = new TranscriptDocument(recording, [], [utterance], new Dictionary<Guid, string>())
        {
            MeetingStartUtc = localStart.ToUniversalTime(),
            MeetingTimeZoneId = "Asia/Shanghai"
        };

        var rawResponse = Path.Combine(root.FullName, "chunk-00000.json");
        File.WriteAllText(rawResponse, "{\"raw\":true}");

        var tArchive = new TranscriptExportArchive(DataRoot);
        var folder = tArchive.Write(ArchiveRoot, id, localStart, title, doc,
            new Dictionary<string, string> { ["chunk-00000-attempt-001.json"] = rawResponse }, omitResponses: false);

        var expectedFolder = Path.Combine(ArchiveRoot, "2026-12-07至2026-12-13", "2026-12-10 星期四", "10-29 " + title);
        Assert.Equal(expectedFolder, folder);

        var mArchive = new MinutesArchive(DataRoot);
        var version = new MinutesVersion(Guid.NewGuid(), id, DateTimeOffset.UtcNow, "in1", "cfg1", "t1",
            new("{}", "<html><body>纪要正文</body></html>", "纪要正文\n", new(title, "", [], [])));
        mArchive.Save(ArchiveRoot, new DateOnly(2026, 12, 10), title, version, new TimeOnly(10, 29), 360_000);

        var files = Directory.GetFiles(expectedFolder).Select(p => Path.GetFileName(p)!).Order().ToArray();
        Assert.Equal(new[]
        {
            "会议纪要.html",
            "原始转写稿.md"
        }, files);
        Assert.Empty(Directory.GetDirectories(expectedFolder));
        Assert.False(Directory.Exists(Path.Combine(ArchiveRoot, "原始转写")));
        Assert.False(Directory.Exists(Path.Combine(ArchiveRoot, "会议纪要")));

        // Rename title -> moves both .md and .html cleanly without leaving old folder
        var newTitle = "季度架构评审最终版";
        var newFolder = tArchive.Write(ArchiveRoot, id, localStart, newTitle, doc,
            new Dictionary<string, string>(), omitResponses: false);
        mArchive.Save(ArchiveRoot, new DateOnly(2026, 12, 10), newTitle, version, new TimeOnly(10, 29), 360_000);

        var expectedNewFolder = Path.Combine(ArchiveRoot, "2026-12-07至2026-12-13", "2026-12-10 星期四", "10-29 " + newTitle);
        Assert.Equal(expectedNewFolder, newFolder);
        Assert.False(Directory.Exists(expectedFolder));
        Assert.Equal(new[]
        {
            "会议纪要.html",
            "原始转写稿.md"
        }, Directory.GetFiles(expectedNewFolder).Select(p => Path.GetFileName(p)!).Order().ToArray());
    }

    [Fact]
    public void Scanner_ignores_legacy_cleanup_directory()
    {
        var input = Path.Combine(root.FullName, "input");
        var legacy = Path.Combine(input, UnifiedArchiveLayout.LegacyCleanupDirectoryName);
        var normal = Path.Combine(input, "2026-12-07至2026-12-13");
        Directory.CreateDirectory(legacy);
        Directory.CreateDirectory(normal);
        var ignoredAudio = Path.Combine(legacy, "old.mp3");
        var activeAudio = Path.Combine(normal, "new.mp3");
        File.WriteAllText(ignoredAudio, "x");
        File.WriteAllText(activeAudio, "y");

        var settings = new AppSettings { InputDirectories = [input], OutputDirectory = ArchiveRoot, Recursive = true };
        var intake = new RecordingIntake(new AppPaths(DataRoot), settings);
        var discovered = intake.Discover();

        Assert.Contains(activeAudio, discovered);
        Assert.DoesNotContain(ignoredAudio, discovered);
    }

    public void Dispose()
    {
        try { root.Delete(true); } catch (IOException) { }
    }
}
