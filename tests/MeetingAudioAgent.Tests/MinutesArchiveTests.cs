using MeetingAudioAgent.Core.Meetings;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MeetingAudioAgent.Tests;

public sealed class MinutesArchiveTests : IDisposable
{
    private const string Week = "2026-11-16至2026-11-22";
    private static readonly DateOnly MeetingDay = new(2026, 11, 17);
    private readonly DirectoryInfo output = Directory.CreateTempSubdirectory("minutes-archive-");
    private string DataRoot => Path.Combine(output.FullName, "app-data");
    private string ArchiveRoot => Path.Combine(output.FullName, "会议纪要");
    private MinutesArchive OpenArchive() => new(DataRoot);

    [Theory]
    [InlineData(4_800_000, "1h20m")]
    [InlineData(3_600_000, "1h")]
    [InlineData(1_604_000, "27m")]
    [InlineData(45_000, "45s")]
    [InlineData(7_500_000, "2h5m")]
    [InlineData(59_500 * 60L, "1h")]
    [InlineData(60_000, "1m")]
    public void File_stems_use_meeting_time_duration_and_safe_title(long duration, string label)
    {
        Assert.Equal($"20261126-1121_{label}_功放国产化与 A50／A51 芯片选型",
            MinutesArchive.FileStem(new(2026, 11, 26), new(11, 21, 59), duration, "功放国产化与 A50/A51 芯片选型"));
    }

    [Fact]
    public void File_stems_preserve_date_precision_and_omit_unknown_duration()
    {
        Assert.Equal("20261126_测试", MinutesArchive.FileStem(new(2026, 11, 26), null, null, "测试"));
        Assert.Equal("20261126-0000_测试", MinutesArchive.FileStem(new(2026, 11, 26), TimeOnly.MinValue, -1, "测试"));
        Assert.Equal("日期未知_测试", MinutesArchive.FileStem(null, new(11, 21), 0, "测试"));
        Assert.Equal("日期未知_45s_未命名会议", MinutesArchive.FileStem(null, null, 45_000, " . "));
        Assert.False(char.IsHighSurrogate(MinutesArchive.FileStem(null, null, null, new string('a', 63) + "🧑")[^1]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Older_template_migration_preserves_original_bytes_and_legacy_index_lookup(bool hasTime)
    {
        var version = Version(Guid.NewGuid(), "今天的模板");
        var archive = OpenArchive();
        var oldWeek = hasTime ? Week : "日期未知";
        var oldStem = (hasTime ? "2026-11-17" : "日期未知") + "_会议";
        var newStem = (hasTime ? "20261117-1121" : "20261117") + "_1h_会议";
        var oldHtml = HtmlPath(oldWeek, oldStem);
        var oldTxt = TextPath(oldWeek, oldStem);
        Directory.CreateDirectory(Path.GetDirectoryName(oldHtml)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldTxt)!);
        var html = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("<html>旧模板</html>")).ToArray();
        var txt = Encoding.Unicode.GetBytes("旧归档\r\n");
        File.WriteAllBytes(oldHtml, html);
        File.WriteAllBytes(oldTxt, txt);
        var oldLocation = new { Week = oldWeek, Stem = oldStem };
        var digests = new { Html = Convert.ToHexString(SHA256.HashData(html)), Text = Convert.ToHexString(SHA256.HashData(txt)) };
        Directory.CreateDirectory(DataRoot);
        var index = Path.Combine(DataRoot, "minutes-archive-index.json");
        File.WriteAllText(index, JsonSerializer.Serialize(new[] { new { Root = ArchiveRoot, MeetingId = version.MeetingId, Requested = oldLocation,
            Current = new { Location = oldLocation, Digests = digests, Before = new { Html = (string?)null, Text = (string?)null } }, Retired = Array.Empty<object>() } }));

        Assert.Equal(ArchiveRoot, archive.Find(output.FullName, MeetingDay, "会议", version,
            startTime: hasTime ? new TimeOnly(11, 21) : null, durationMs: 3_600_000));
        Assert.Equal(html, File.ReadAllBytes(HtmlPath(Week, newStem)));
        Assert.Equal(txt, File.ReadAllBytes(TextPath(Week, newStem)));
        Assert.False(File.Exists(oldHtml));
        Assert.False(File.Exists(oldTxt));
        using var saved = JsonDocument.Parse(File.ReadAllText(index));
        var entry = saved.RootElement[0];
        Assert.Equal(oldWeek, entry.GetProperty("Requested").GetProperty("Week").GetString());
        Assert.Equal(oldStem, entry.GetProperty("Requested").GetProperty("Stem").GetString());
        Assert.Equal(newStem, entry.GetProperty("Current").GetProperty("Location").GetProperty("Stem").GetString());
        Assert.Equal(HtmlPath(Week, newStem), archive.ResolveTargetPath(ArchiveRoot, version.MeetingId));
    }

    [Fact]
    public void Date_only_lookup_migrates_verified_unknown_week_files_and_avoids_an_occupied_destination()
    {
        var version = Version(Guid.NewGuid(), "旧稿");
        var archive = OpenArchive();
        archive.Save(output.FullName, null, "会议", version);
        File.Delete(Path.Combine(DataRoot, "minutes-archive-index.json")); // Simulate an unindexed older weekly export.
        var collision = HtmlPath(Week, "20261117_45s_会议");
        Directory.CreateDirectory(Path.GetDirectoryName(collision)!);
        File.WriteAllText(collision, "用户文件");
        Assert.Equal(ArchiveRoot, archive.Find(output.FullName, MeetingDay, "会议", version, durationMs: 45_000));
        var stem = "20261117_45s_会议_" + version.MeetingId.ToString("N")[..8];
        AssertContent(Week, stem, version);
        Assert.Equal("用户文件", File.ReadAllText(collision));
        Assert.False(File.Exists(HtmlPath("日期未知", "日期未知_会议")));
    }

    [Fact]
    public void Existing_only_migration_recognizes_stored_bytes_before_speaker_name_presentation()
    {
        var id = Guid.NewGuid();
        var stored = Version(id, "S01 同意发布");
        var displayed = Version(id, "张工同意发布");
        var oldStem = "2026-11-17_发布确认";
        Directory.CreateDirectory(Path.GetDirectoryName(HtmlPath(Week, oldStem))!);
        Directory.CreateDirectory(Path.GetDirectoryName(TextPath(Week, oldStem))!);
        File.WriteAllText(HtmlPath(Week, oldStem), stored.Artifact.Html);
        File.WriteAllText(TextPath(Week, oldStem), stored.Artifact.PlainText);
        var archive = OpenArchive();
        Assert.Equal(ArchiveRoot, archive.Find(output.FullName, MeetingDay, "发布确认", displayed,
            startTime: new(11, 21), durationMs: 45_000, savedArtifact: stored.Artifact));
        AssertContent(Week, "20261117-1121_45s_发布确认", stored);
        Assert.False(File.Exists(HtmlPath(Week, oldStem)));
        Assert.False(File.Exists(TextPath(Week, oldStem)));
    }

    [Fact]
    public void Existing_only_migration_preserves_a_modified_pair_and_its_tracked_location()
    {
        var version = Version(Guid.NewGuid(), "旧模板");
        var archive = OpenArchive();
        archive.Save(output.FullName, null, "原题", version);
        var html = HtmlPath("日期未知", "日期未知_原题");
        var text = TextPath("日期未知", "日期未知_原题");
        File.WriteAllText(text, "手工修订");
        Assert.Equal(ArchiveRoot, archive.Find(output.FullName, MeetingDay, "新题", version, startTime: new(9, 30), durationMs: 60_000));
        Assert.Equal(html, archive.ResolveTargetPath(ArchiveRoot, version.MeetingId));
        Assert.Equal("手工修订", File.ReadAllText(text));
        Assert.False(File.Exists(HtmlPath(Week, "20261117-0930_1m_新题")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Relocating_a_tracked_pair_leaves_an_identical_unindexed_destination_with_its_owner(bool existingOnly)
    {
        var version = Version(Guid.NewGuid(), "纪要");
        var archive = OpenArchive();
        archive.Save(output.FullName, null, "旧标题", version);
        const string stem = "20261117-1121_1h_新标题";
        Directory.CreateDirectory(Path.GetDirectoryName(HtmlPath(Week, stem))!);
        Directory.CreateDirectory(Path.GetDirectoryName(TextPath(Week, stem))!);
        File.Copy(HtmlPath("日期未知", "日期未知_旧标题"), HtmlPath(Week, stem));
        File.Copy(TextPath("日期未知", "日期未知_旧标题"), TextPath(Week, stem));
        var time = new TimeOnly(11, 21);
        if (existingOnly) archive.Find(output.FullName, MeetingDay, "新标题", version, startTime: time, durationMs: 3_600_000);
        else archive.Save(output.FullName, MeetingDay, "新标题", version, time, 3_600_000);

        var managed = stem + "_" + version.MeetingId.ToString("N")[..8];
        Assert.Equal(HtmlPath(Week, managed), archive.ResolveTargetPath(ArchiveRoot, version.MeetingId));
        AssertContent(Week, managed, version);
        archive.Retire(version.MeetingId);
        AssertContent(Week, stem, version);
        Assert.False(File.Exists(HtmlPath(Week, managed)));
        Assert.False(File.Exists(HtmlPath("日期未知", "日期未知_旧标题")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Date_only_find_requires_one_verified_match_across_legacy_week_buckets(bool ambiguous)
    {
        var version = Version(Guid.NewGuid(), "旧稿");
        void CreatePair(string week, string stem)
        {
            var html = HtmlPath(week, stem);
            var text = TextPath(week, stem);
            Directory.CreateDirectory(Path.GetDirectoryName(html)!);
            Directory.CreateDirectory(Path.GetDirectoryName(text)!);
            File.WriteAllText(html, version.Artifact.Html);
            File.WriteAllText(text, version.Artifact.PlainText);
        }
        const string oldName = "日期未知_原手工标题_abcd1234";
        CreatePair("日期未知", oldName);
        if (ambiguous) CreatePair(Week, "2026-11-17_第二份");
        var archive = OpenArchive();
        var found = archive.Find(output.FullName, MeetingDay, "新题", version, durationMs: 45_000);
        if (ambiguous)
        {
            Assert.Null(found);
            AssertContent("日期未知", oldName, version);
            AssertContent(Week, "2026-11-17_第二份", version);
        }
        else
        {
            Assert.Equal(ArchiveRoot, found);
            AssertContent(Week, "20261117_45s_新题", version);
            Assert.False(File.Exists(HtmlPath("日期未知", oldName)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reparse_target_is_never_written_or_deleted(bool leaf)
    {
        var version = Version(Guid.NewGuid(), "纪要");
        const string stem = "20261117-1121_1h_会议";
        var html = HtmlPath(Week, stem);
        var link = leaf ? html : Path.GetDirectoryName(html)!;
        var external = Directory.CreateDirectory(Path.Combine(output.FullName, "unrelated")).FullName;
        var sentinel = Path.Combine(external, "user.txt");
        File.WriteAllText(sentinel, "用户原件");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var setup = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { "/d", "/c", "mklink", "/j", link, external }) setup.ArgumentList.Add(arg);
        using var process = Process.Start(setup)!;
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, process.ExitCode);
        try
        {
            var archive = OpenArchive();
            if (leaf)
            {
                archive.Save(output.FullName, MeetingDay, "会议", version, new(11, 21), 3_600_000);
                AssertContent(Week, stem + "_" + version.MeetingId.ToString("N")[..8], version);
                archive.Retire(version.MeetingId);
            }
            else Assert.Throws<IOException>(() => archive.Save(output.FullName, MeetingDay, "会议", version, new(11, 21), 3_600_000));
            Assert.Equal("用户原件", File.ReadAllText(sentinel));
            Assert.Equal(sentinel, Assert.Single(Directory.GetFileSystemEntries(external)));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void Complete_versions_update_one_pair_in_format_and_week_folders()
    {
        var meetingId = Guid.NewGuid();
        var original = Version(meetingId, "待确认");
        var archive = OpenArchive();

        Assert.Equal(ArchiveRoot, archive.Save(output.FullName, MeetingDay, "飞书会议", original));
        AssertContent(Week, "20261117_飞书会议", original);

        var adopted = Version(meetingId, "修订内容") with { IsManualEdit = true };
        Assert.Equal(ArchiveRoot, OpenArchive().Save(output.FullName, MeetingDay, "飞书会议", adopted));

        AssertContent(Week, "20261117_飞书会议", adopted);
        Assert.Equal(2, Directory.GetFiles(ArchiveRoot, "*", SearchOption.AllDirectories).Length);
        Assert.Equal(ArchiveRoot, OpenArchive().Find(output.FullName, MeetingDay, "飞书会议", adopted));
    }

    [Fact]
    public void Updating_metadata_moves_owned_archive_after_restart_and_respects_cross_year_week()
    {
        var version = Version(Guid.NewGuid(), "纪要");
        OpenArchive().Save(output.FullName, MeetingDay, "原题", version);
        var editedDay = new DateOnly(2027, 1, 1);

        OpenArchive().Save(output.FullName, editedDay, "新题", version);

        AssertContent("2026-12-28至2027-01-03", "20270101_新题", version);
        Assert.False(File.Exists(HtmlPath(Week, "20261117_原题")));
        Assert.False(File.Exists(TextPath(Week, "20261117_原题")));
        Assert.Equal(2, Directory.GetFiles(ArchiveRoot, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public void Saving_again_skips_unchanged_files_but_restores_a_missing_file()
    {
        const string stem = "20261117_会议";
        var version = Version(Guid.NewGuid(), "纪要");
        var archive = OpenArchive();
        archive.Save(output.FullName, MeetingDay, "会议", version);

        var html = HtmlPath(Week, stem);
        var text = TextPath(Week, stem);
        var timestamp = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(html, timestamp);
        File.SetLastWriteTimeUtc(text, timestamp);

        archive.Save(output.FullName, MeetingDay, "会议", version);

        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(html));
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(text));
        File.Delete(text);

        OpenArchive().Save(output.FullName, MeetingDay, "会议", version);

        AssertContent(Week, stem, version);
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(html));
    }

    [Fact]
    public void Partial_versions_do_not_create_or_replace_an_archive()
    {
        var archive = OpenArchive();
        var meetingId = Guid.NewGuid();
        var partial = Version(meetingId, "仅部分转写") with { IsPartial = true };

        Assert.Null(archive.Save(output.FullName, MeetingDay, "会议", partial));
        Assert.False(Directory.Exists(ArchiveRoot));

        var complete = Version(meetingId, "完整会议");
        archive.Save(output.FullName, MeetingDay, "会议", complete);
        Assert.Null(archive.Save(output.FullName, MeetingDay, "新题", partial));

        AssertContent(Week, "20261117_会议", complete);
    }

    [Fact]
    public void Reports_a_blocked_format_folder_and_fills_it_on_retry()
    {
        var version = Version(Guid.NewGuid(), "纪要");
        var archive = OpenArchive();
        var blocked = Path.Combine(ArchiveRoot, "TXT");
        Directory.CreateDirectory(ArchiveRoot);
        File.WriteAllText(blocked, "其他文件");

        var error = Record.Exception(() => archive.Save(output.FullName, MeetingDay, "会议", version));

        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        File.Delete(blocked);
        OpenArchive().Save(output.FullName, MeetingDay, "会议", version);

        AssertContent(Week, "20261117_会议", version);
        Assert.Equal(2, Directory.GetFiles(ArchiveRoot, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public void Names_with_punctuation_and_unknown_dates_have_safe_honest_paths()
    {
        var version = Version(Guid.NewGuid(), "纪要");
        OpenArchive().Save(output.FullName, null, @"..\项目:评审?会议/总结.", version);

        AssertContent("日期未知", "日期未知_＼项目：评审？会议／总结", version);
    }

    [Fact]
    public void Same_day_titles_never_overwrite_another_meeting_even_with_identical_content()
    {
        var first = Version(Guid.NewGuid(), "纪要");
        var second = Version(Guid.NewGuid(), "纪要");
        OpenArchive().Save(output.FullName, MeetingDay, "Review", first);
        OpenArchive().Save(output.FullName, MeetingDay, "review", second);

        AssertContent(Week, "20261117_Review", first);
        var suffix = second.MeetingId.ToString("N")[..8];
        AssertContent(Week, $"20261117_review_{suffix}", second);
        Assert.Equal(4, Directory.GetFiles(ArchiveRoot, "*", SearchOption.AllDirectories).Length);
    }

    [Theory]
    [InlineData(false, "完整版标题", "截断标题")]
    [InlineData(true, "完整版标题", "截断标题")]
    [InlineData(true, "完整版标题", "完整版标题")]
    public void Adopts_a_unique_existing_pair_and_updates_it_even_when_the_next_save_changes_its_bytes(
        bool claimByFinding, string importedTitle, string metadataTitle)
    {
        var version = Version(Guid.NewGuid(), "纪要");
        var importedStem = $"2026-11-17_{importedTitle}";
        var html = HtmlPath(Week, importedStem);
        var text = TextPath(Week, importedStem);
        Directory.CreateDirectory(Path.GetDirectoryName(html)!);
        Directory.CreateDirectory(Path.GetDirectoryName(text)!);
        File.WriteAllText(html, version.Artifact.Html);
        File.WriteAllText(text, version.Artifact.PlainText);

        var archive = OpenArchive();
        if (claimByFinding)
            Assert.Equal(ArchiveRoot, archive.Find(output.FullName, MeetingDay, metadataTitle, version));
        else
            archive.Save(output.FullName, MeetingDay, metadataTitle, version);
        var revised = Version(version.MeetingId, "同会新稿");
        OpenArchive().Save(output.FullName, MeetingDay, metadataTitle, revised);

        AssertContent(Week, $"20261117_{metadataTitle}", revised);
        Assert.Equal(2, Directory.GetFiles(ArchiveRoot, "*", SearchOption.AllDirectories).Length);
        OpenArchive().Save(output.FullName, MeetingDay, "新标题", revised);
        AssertContent(Week, "20261117_新标题", revised);
        Assert.False(File.Exists(html));
        Assert.False(File.Exists(text));
    }

    [Theory]
    [InlineData("软件纪要标题")]
    [InlineData("周归档手工标题")]
    public void Adopts_a_weekly_pair_matched_to_the_legacy_export_when_the_current_version_differs(string weeklyTitle)
    {
        const string metadataTitle = "软件纪要标题";
        var meetingId = Guid.NewGuid();
        var historic = Version(meetingId, "旧版导出的内容");
        var current = Version(meetingId, "当前重新呈现的内容");
        var legacy = MinutesArchive.GetDirectory(Path.Combine(output.FullName, "capture"), "旧会议.mp3", meetingId);
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "会议纪要.html"), historic.Artifact.Html);
        File.WriteAllText(Path.Combine(legacy, "会议纪要.txt"), historic.Artifact.PlainText);

        var stem = $"2026-11-17_{weeklyTitle}";
        var html = HtmlPath(Week, stem);
        var text = TextPath(Week, stem);
        Directory.CreateDirectory(Path.GetDirectoryName(html)!);
        Directory.CreateDirectory(Path.GetDirectoryName(text)!);
        File.WriteAllText(html, historic.Artifact.Html);
        File.WriteAllText(text, historic.Artifact.PlainText);

        var archive = OpenArchive();
        Assert.Null(archive.Find(output.FullName, MeetingDay, metadataTitle, current));
        Assert.Equal(ArchiveRoot, archive.Find(output.FullName, MeetingDay, metadataTitle, current, legacy));
        AssertContent(Week, $"20261117_{metadataTitle}", historic);

        OpenArchive().Save(output.FullName, MeetingDay, metadataTitle, current);
        AssertContent(Week, $"20261117_{metadataTitle}", current);
        Assert.Equal(2, Directory.GetFiles(ArchiveRoot, "*", SearchOption.AllDirectories).Length);
        Assert.Equal(historic.Artifact.Html, File.ReadAllText(Path.Combine(legacy, "会议纪要.html")));
        Assert.Equal(historic.Artifact.PlainText, File.ReadAllText(Path.Combine(legacy, "会议纪要.txt")));
    }

    [Fact]
    public void Preserves_unrelated_files_and_manually_modified_archive_bytes()
    {
        var version = Version(Guid.NewGuid(), "纪要");
        var html = HtmlPath(Week, "20261117_会议");
        Directory.CreateDirectory(Path.GetDirectoryName(html)!);
        File.WriteAllText(html, "其他文件");
        var id = version.MeetingId.ToString("N")[..8];
        var managedStem = $"20261117_会议_{id}";

        OpenArchive().Save(output.FullName, MeetingDay, "会议", version);
        AssertContent(Week, managedStem, version);
        Assert.Equal("其他文件", File.ReadAllText(html));
        File.WriteAllText(HtmlPath(Week, managedStem), "手工修改");
        OpenArchive().Save(output.FullName, MeetingDay, "新标题", version);

        AssertContent(Week, "20261117_新标题", version);
        Assert.Equal("手工修改", File.ReadAllText(HtmlPath(Week, managedStem)));
        Assert.Equal("其他文件", File.ReadAllText(html));
    }

    [Fact]
    public void Keeps_legacy_archive_paths_available_for_lookup()
    {
        var meetingId = Guid.NewGuid();
        const string recordingName = "20261117_141426_Meeting_飞书会议.mp3";
        Assert.Equal(Path.Combine(ArchiveRoot, $"20261117_141426_Meeting_飞书会议_{meetingId:N}"),
            MinutesArchive.GetDirectory(output.FullName, recordingName, meetingId));
    }

    [Fact]
    public void Open_target_resolves_the_tracked_collision_then_txt_week_and_root()
    {
        var archive = OpenArchive();
        var first = Version(Guid.NewGuid(), "First");
        var second = Version(Guid.NewGuid(), "Second");
        archive.Save(output.FullName, MeetingDay, "Review", first);
        archive.Save(output.FullName, MeetingDay, "Review", second);
        var stem = "20261117_Review_" + second.MeetingId.ToString("N")[..8];
        var html = HtmlPath(Week, stem);
        var text = TextPath(Week, stem);
        string? Target() => archive.ResolveTargetPath(ArchiveRoot, second.MeetingId);
        Assert.Equal(html, Target());
        File.Delete(html);
        Assert.Equal(text, Target());
        File.Delete(text);
        Assert.Equal(Path.GetDirectoryName(html), Target());
        archive.Retire(first.MeetingId);
        Directory.Delete(Path.GetDirectoryName(html)!);
        Assert.Equal(Path.GetDirectoryName(text), Target());
        Directory.Delete(Path.GetDirectoryName(text)!);
        Assert.Equal(ArchiveRoot, Target());
    }

    [Fact]
    public void Retiring_previews_verifies_the_rendered_bytes_and_preserves_user_edits()
    {
        var archive = OpenArchive();
        var saved = Version(Guid.NewGuid(), "Original");
        var presented = saved with { Artifact = saved.Artifact with { Html = "<p>Updated speaker names</p>" } };
        var path = archive.SavePreview(presented);
        archive.RetirePreview(saved);
        Assert.False(File.Exists(path));
        archive.SavePreview(presented);
        File.WriteAllText(path, "user edit");
        archive.RetirePreview(saved);
        Assert.Equal("user edit", File.ReadAllText(path));
    }

    private static MinutesVersion Version(Guid meetingId, string title) =>
        new(Guid.NewGuid(), meetingId, DateTimeOffset.UtcNow, "input", "configuration", "template",
            new("{}", $"<html><body>{title}</body></html>", $"{title}\n", new(title, "", [], [])));

    private string HtmlPath(string week, string stem) => Path.Combine(ArchiveRoot, "HTML", week, stem + ".html");
    private string TextPath(string week, string stem) => Path.Combine(ArchiveRoot, "TXT", week, stem + ".txt");

    private void AssertContent(string week, string stem, MinutesVersion version)
    {
        Assert.Equal(version.Artifact.Html, File.ReadAllText(HtmlPath(week, stem)));
        Assert.Equal(version.Artifact.PlainText, File.ReadAllText(TextPath(week, stem)));
    }

    public void Dispose() => output.Delete(recursive: true);
}
