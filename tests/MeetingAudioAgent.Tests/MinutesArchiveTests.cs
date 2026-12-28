using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Export;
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
    private string ArchiveRoot => output.FullName;
    private string LegacyRoot => Path.Combine(ArchiveRoot, "会议纪要");
    private MinutesArchive OpenArchive() => new(DataRoot);

    [Theory]
    [InlineData(4_800_000, "1h20m")]
    [InlineData(3_600_000, "1h")]
    [InlineData(1_604_000, "27m")]
    [InlineData(45_000, "45s")]
    [InlineData(7_500_000, "2h5m")]
    [InlineData(59_500 * 60L, "1h")]
    [InlineData(60_000, "1m")]
    public void File_stems_are_stable_when_duration_changes_and_legacy_labels_never_leak(long duration, string label)
    {
        var stem = MinutesArchive.FileStem(new(2026, 11, 26), new(11, 21, 59), duration, "功放国产化与 A50/A51 芯片选型");
        Assert.Equal("2026-11-26_功放国产化与 A50／A51 芯片选型_会议纪要", stem);
        Assert.DoesNotContain("_" + label + "_", stem);
    }

    [Fact]
    public void File_stems_preserve_date_precision_and_omit_unknown_duration()
    {
        Assert.Equal("2026-11-26_测试_会议纪要", MinutesArchive.FileStem(new(2026, 11, 26), null, null, "测试"));
        Assert.Equal("2026-11-26_测试_会议纪要", MinutesArchive.FileStem(new(2026, 11, 26), TimeOnly.MinValue, -1, "测试"));
        Assert.Equal("测试_会议纪要", MinutesArchive.FileStem(null, new(11, 21), 0, "测试"));
        Assert.Equal("未命名会议_会议纪要", MinutesArchive.FileStem(null, null, 45_000, " . "));
        Assert.Equal(new string('a', 63) + "_会议纪要", MinutesArchive.FileStem(null, null, null, new string('a', 63) + "🧑"));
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
        var newStem = hasTime ? "2026-11-17 11-21 会议" : "2026-11-17 会议";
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
        File.WriteAllText(index, JsonSerializer.Serialize(new[] { new { Root = LegacyRoot, MeetingId = version.MeetingId, Requested = oldLocation,
            Current = new { Location = oldLocation, Digests = digests, Before = new { Html = (string?)null, Text = (string?)null } }, Retired = Array.Empty<object>() } }));

        Assert.Equal(ArchiveRoot, archive.Find(output.FullName, MeetingDay, "会议", version,
            startTime: hasTime ? new TimeOnly(11, 21) : null, durationMs: 3_600_000));
        Assert.Equal(html, File.ReadAllBytes(Published(Week, newStem, "会议")));
        Assert.Equal(html, File.ReadAllBytes(oldHtml));
        Assert.Equal(txt, File.ReadAllBytes(oldTxt));
        Assert.Empty(Directory.GetFiles(Path.Combine(ArchiveRoot, Week), "*.txt", SearchOption.AllDirectories));
        using var saved = JsonDocument.Parse(File.ReadAllText(index));
        var entry = saved.RootElement[0];
        Assert.Equal(oldWeek, entry.GetProperty("Requested").GetProperty("Week").GetString());
        Assert.Equal(oldStem, entry.GetProperty("Requested").GetProperty("Stem").GetString());
        var current = saved.RootElement[1];
        Assert.Equal(hasTime ? "11-21 会议" : "时间未知 会议", current.GetProperty("Current").GetProperty("Location").GetProperty("Stem").GetString());
        Assert.Equal(Published(Week, newStem, "会议"), archive.ResolveTargetPath(ArchiveRoot, version.MeetingId));
    }

    [Fact]
    public void Date_only_lookup_migrates_verified_unknown_week_files_and_avoids_an_occupied_destination()
    {
        var version = Version(Guid.NewGuid(), "旧稿");
        var archive = OpenArchive();
        CreateLegacy("日期未知", "日期未知_会议", version);
        var collision = Published(Week, "2026-11-17 会议", "会议");
        Directory.CreateDirectory(Path.GetDirectoryName(collision)!);
        File.WriteAllText(collision, "用户文件");
        Assert.Equal(ArchiveRoot, archive.Find(output.FullName, MeetingDay, "会议", version, durationMs: 45_000));
        AssertPublished(Week, "2026-11-17 会议-02", "会议", version);
        Assert.Equal("用户文件", File.ReadAllText(collision));
        AssertContent("日期未知", "日期未知_会议", version);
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
        AssertPublished(Week, "2026-11-17 11-21 发布确认", "发布确认", stored);
        AssertContent(Week, oldStem, stored);
    }

    [Fact]
    public void Existing_only_migration_preserves_a_modified_pair_and_its_tracked_location()
    {
        var version = Version(Guid.NewGuid(), "旧模板");
        var archive = OpenArchive();
        archive.Save(output.FullName, null, "原题", version);
        var html = Published("日期未知", "日期未知 原题", "原题");
        var text = Path.ChangeExtension(html, ".txt");
        File.WriteAllText(text, "手工修订");
        File.WriteAllText(html, "手工 HTML");
        Assert.Equal(ArchiveRoot, archive.Find(output.FullName, MeetingDay, "新题", version, startTime: new(9, 30), durationMs: 60_000));
        Assert.Equal(html, archive.ResolveTargetPath(ArchiveRoot, version.MeetingId));
        Assert.Equal("手工修订", File.ReadAllText(text));
        Assert.Equal("手工 HTML", File.ReadAllText(html));
        Assert.False(File.Exists(Published(Week, "2026-11-17 09-30 新题", "新题")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Relocating_a_tracked_pair_leaves_an_identical_unindexed_destination_with_its_owner(bool existingOnly)
    {
        var version = Version(Guid.NewGuid(), "纪要");
        var archive = OpenArchive();
        archive.Save(output.FullName, null, "旧标题", version);
        const string stem = "2026-11-17 11-21 新标题";
        var unowned = Published(Week, stem, "新标题");
        Directory.CreateDirectory(Path.GetDirectoryName(unowned)!);
        File.Copy(Published("日期未知", "日期未知 旧标题", "旧标题"), unowned);
        var time = new TimeOnly(11, 21);
        if (existingOnly) archive.Find(output.FullName, MeetingDay, "新标题", version, startTime: time, durationMs: 3_600_000);
        else archive.Save(output.FullName, MeetingDay, "新标题", version, time, 3_600_000);

        var managed = stem + "-02";
        Assert.Equal(Published(Week, managed, "新标题"), archive.ResolveTargetPath(ArchiveRoot, version.MeetingId));
        AssertPublished(Week, managed, "新标题", version);
        archive.Retire(version.MeetingId);
        AssertPublished(Week, stem, "新标题", version);
        Assert.False(File.Exists(Published(Week, managed, "新标题")));
        Assert.False(File.Exists(Published("日期未知", "日期未知 旧标题", "旧标题")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Date_only_find_requires_one_verified_match_across_legacy_week_buckets(bool ambiguous)
    {
        var version = Version(Guid.NewGuid(), "旧稿");
        void CreatePair(string week, string stem) => CreateLegacy(week, stem, version);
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
            AssertPublished(Week, "2026-11-17 新题", "新题", version);
            AssertContent("日期未知", oldName, version);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reparse_target_is_never_written_or_deleted(bool leaf)
    {
        var version = Version(Guid.NewGuid(), "纪要");
        const string stem = "2026-11-17 11-21 会议";
        var html = Published(Week, stem, "会议");
        var link = leaf ? html : Path.Combine(ArchiveRoot, Week);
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
                AssertPublished(Week, stem + "-02", "会议", version);
                archive.Retire(version.MeetingId);
            }
            else Assert.Throws<IOException>(() => archive.Save(output.FullName, MeetingDay, "会议", version, new(11, 21), 3_600_000));
            Assert.Equal("用户原件", File.ReadAllText(sentinel));
            Assert.Equal(sentinel, Assert.Single(Directory.GetFileSystemEntries(external)));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void Complete_versions_update_one_html_in_the_meeting_folder()
    {
        var meetingId = Guid.NewGuid();
        var original = Version(meetingId, "待确认");
        var archive = OpenArchive();

        Assert.Equal(ArchiveRoot, archive.Save(output.FullName, MeetingDay, "飞书会议", original));
        AssertPublished(Week, "2026-11-17 飞书会议", "飞书会议", original);

        var adopted = Version(meetingId, "修订内容") with { IsManualEdit = true };
        Assert.Equal(ArchiveRoot, OpenArchive().Save(output.FullName, MeetingDay, "飞书会议", adopted));

        AssertPublished(Week, "2026-11-17 飞书会议", "飞书会议", adopted);
        Assert.Single(Outputs());
        Assert.Equal(ArchiveRoot, OpenArchive().Find(output.FullName, MeetingDay, "飞书会议", adopted));
    }

    [Fact]
    public void Updating_metadata_moves_owned_archive_after_restart_and_respects_cross_year_week()
    {
        var version = Version(Guid.NewGuid(), "纪要");
        OpenArchive().Save(output.FullName, MeetingDay, "原题", version);
        var editedDay = new DateOnly(2027, 1, 1);

        OpenArchive().Save(output.FullName, editedDay, "新题", version);

        AssertPublished("2026-12-28至2027-01-03", "2027-01-01 新题", "新题", version);
        Assert.False(File.Exists(Published(Week, "2026-11-17 原题", "原题")));
        Assert.Single(Outputs());
    }

    [Fact]
    public void Saving_again_skips_unchanged_files_but_restores_a_missing_file()
    {
        const string stem = "2026-11-17 会议";
        var version = Version(Guid.NewGuid(), "纪要");
        var archive = OpenArchive();
        archive.Save(output.FullName, MeetingDay, "会议", version);

        var html = Published(Week, stem, "会议");
        var timestamp = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(html, timestamp);
        archive.Save(output.FullName, MeetingDay, "会议", version);
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(html));
        File.Delete(html);
        Assert.Null(OpenArchive().Find(output.FullName, MeetingDay, "会议", version));
        OpenArchive().Save(output.FullName, MeetingDay, "会议", version);
        AssertPublished(Week, stem, "会议", version);
        Assert.Single(Outputs());
    }

    [Fact]
    public void Partial_versions_do_not_create_or_replace_an_archive()
    {
        var archive = OpenArchive();
        var meetingId = Guid.NewGuid();
        var partial = Version(meetingId, "仅部分转写") with { IsPartial = true };

        Assert.Null(archive.Save(output.FullName, MeetingDay, "会议", partial));
        Assert.Empty(Outputs());

        var complete = Version(meetingId, "完整会议");
        archive.Save(output.FullName, MeetingDay, "会议", complete);
        Assert.Null(archive.Save(output.FullName, MeetingDay, "新题", partial));

        AssertPublished(Week, "2026-11-17 会议", "会议", complete);
        Assert.Single(Outputs());
    }

    [Fact]
    public void Reports_a_blocked_format_folder_and_fills_it_on_retry()
    {
        var version = Version(Guid.NewGuid(), "纪要");
        var archive = OpenArchive();
        var blocked = Path.Combine(ArchiveRoot, Week);
        Directory.CreateDirectory(ArchiveRoot);
        File.WriteAllText(blocked, "其他文件");

        var error = Record.Exception(() => archive.Save(output.FullName, MeetingDay, "会议", version));

        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        File.Delete(blocked);
        OpenArchive().Save(output.FullName, MeetingDay, "会议", version);

        AssertPublished(Week, "2026-11-17 会议", "会议", version);
        Assert.Single(Outputs());
    }

    [Fact]
    public void Names_with_punctuation_and_unknown_dates_have_safe_honest_paths()
    {
        var version = Version(Guid.NewGuid(), "纪要");
        OpenArchive().Save(output.FullName, null, @"..\项目:评审?会议/总结.", version);

        AssertPublished("日期未知", "日期未知 ＼项目：评审？会议／总结", "＼项目：评审？会议／总结", version);
    }

    [Fact]
    public void Same_day_titles_never_overwrite_another_meeting_even_with_identical_content()
    {
        var first = Version(Guid.NewGuid(), "纪要");
        var second = Version(Guid.NewGuid(), "纪要");
        OpenArchive().Save(output.FullName, MeetingDay, "Review", first);
        OpenArchive().Save(output.FullName, MeetingDay, "review", second);

        AssertPublished(Week, "2026-11-17 Review", "Review", first);
        AssertPublished(Week, "2026-11-17 review-02", "review", second);
        Assert.Equal(2, Outputs().Length);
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

        AssertPublished(Week, $"2026-11-17 {metadataTitle}", metadataTitle, revised);
        Assert.Equal(3, Outputs().Length);
        OpenArchive().Save(output.FullName, MeetingDay, "新标题", revised);
        AssertPublished(Week, "2026-11-17 新标题", "新标题", revised);
        Assert.False(File.Exists(Published(Week, $"2026-11-17 {metadataTitle}", metadataTitle)));
        Assert.Equal(version.Artifact.Html, File.ReadAllText(html));
        Assert.Equal(version.Artifact.PlainText, File.ReadAllText(text));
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
        AssertPublished(Week, $"2026-11-17 {metadataTitle}", metadataTitle, historic);

        OpenArchive().Save(output.FullName, MeetingDay, metadataTitle, current);
        AssertPublished(Week, $"2026-11-17 {metadataTitle}", metadataTitle, current);
        AssertContent(Week, stem, historic);
        Assert.Equal(5, Outputs().Length);
        Assert.Equal(historic.Artifact.Html, File.ReadAllText(Path.Combine(legacy, "会议纪要.html")));
        Assert.Equal(historic.Artifact.PlainText, File.ReadAllText(Path.Combine(legacy, "会议纪要.txt")));
    }

    [Fact]
    public void Preserves_unrelated_files_and_manually_modified_archive_bytes()
    {
        var version = Version(Guid.NewGuid(), "纪要");
        var html = Published(Week, "2026-11-17 会议", "会议");
        Directory.CreateDirectory(Path.GetDirectoryName(html)!);
        File.WriteAllText(html, "其他文件");
        const string managedStem = "2026-11-17 会议-02";

        OpenArchive().Save(output.FullName, MeetingDay, "会议", version);
        AssertPublished(Week, managedStem, "会议", version);
        Assert.Equal("其他文件", File.ReadAllText(html));
        File.WriteAllText(Published(Week, managedStem, "会议"), "手工修改");
        OpenArchive().Save(output.FullName, MeetingDay, "新标题", version);

        AssertPublished(Week, "2026-11-17 新标题", "新标题", version);
        Assert.Equal("手工修改", File.ReadAllText(Published(Week, managedStem, "会议")));
        Assert.Equal("其他文件", File.ReadAllText(html));
    }

    [Fact]
    public void Keeps_legacy_archive_paths_available_for_lookup()
    {
        var meetingId = Guid.NewGuid();
        const string recordingName = "20261117_141426_Meeting_飞书会议.mp3";
        Assert.Equal(Path.Combine(LegacyRoot, $"20261117_141426_Meeting_飞书会议_{meetingId:N}"),
            MinutesArchive.GetDirectory(output.FullName, recordingName, meetingId));
    }

    [Fact]
    public void Open_target_resolves_tracked_file_then_meeting_directory_week_and_root()
    {
        var archive = OpenArchive();
        var first = Version(Guid.NewGuid(), "First");
        var second = Version(Guid.NewGuid(), "Second");
        archive.Save(output.FullName, MeetingDay, "Review", first);
        archive.Save(output.FullName, MeetingDay, "Review", second);
        var html = Published(Week, "2026-11-17 Review-02", "Review");
        string? Target() => archive.ResolveTargetPath(ArchiveRoot, second.MeetingId);
        Assert.Equal(html, Target());
        File.Delete(html);
        Assert.Null(archive.Find(output.FullName, MeetingDay, "Review", second));
        Assert.Equal(Path.GetDirectoryName(html), Target());
        archive.Retire(first.MeetingId);
        Directory.Delete(Path.GetDirectoryName(html)!);
        var day = Path.Combine(ArchiveRoot, Week, "2026-11-17 星期二");
        Assert.Equal(day, Target());
        Directory.Delete(day);
        Assert.Equal(Path.Combine(ArchiveRoot, Week), Target());
        Directory.Delete(Path.Combine(ArchiveRoot, Week));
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

    private string HtmlPath(string week, string stem) => Path.Combine(LegacyRoot, "HTML", week, stem + ".html");
    private string TextPath(string week, string stem) => Path.Combine(LegacyRoot, "TXT", week, stem + ".txt");

    private string[] Outputs() => Directory.GetFiles(ArchiveRoot, "*", SearchOption.AllDirectories)
        .Where(path => !path.StartsWith(DataRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).ToArray();

    private string Published(string week, string folder, string title)
    {
        if (week == "日期未知") return Path.Combine(ArchiveRoot, week, folder, "会议纪要.html");
        var stamp = folder[..10];
        var day = stamp switch { "2026-11-17" => "星期二", "2027-01-01" => "星期五", _ => throw new ArgumentException(stamp) };
        var name = folder[11..];
        if (name.Length < 6 || name[2] != '-' || name[5] != ' ') name = "时间未知 " + name;
        return Path.Combine(ArchiveRoot, week, stamp + " " + day, name, "会议纪要.html");
    }

    private void AssertPublished(string week, string folder, string title, MinutesVersion version)
    {
        var file = Published(week, folder, title);
        Assert.Equal(version.Artifact.Html, File.ReadAllText(file));
        Assert.False(File.Exists(Path.ChangeExtension(file, ".txt")));
    }

    private void CreateLegacy(string week, string stem, MinutesVersion version)
    {
        var html = HtmlPath(week, stem);
        var txt = TextPath(week, stem);
        Directory.CreateDirectory(Path.GetDirectoryName(html)!);
        Directory.CreateDirectory(Path.GetDirectoryName(txt)!);
        File.WriteAllText(html, version.Artifact.Html);
        File.WriteAllText(txt, version.Artifact.PlainText);
    }

    private void AssertContent(string week, string stem, MinutesVersion version)
    {
        Assert.Equal(version.Artifact.Html, File.ReadAllText(HtmlPath(week, stem)));
        Assert.Equal(version.Artifact.PlainText, File.ReadAllText(TextPath(week, stem)));
    }

    public void Dispose() => output.Delete(recursive: true);

    private string WriteTranscript(Guid id, string title, string mark) =>
        new TranscriptExportArchive(DataRoot).Write(ArchiveRoot, id, new DateTimeOffset(2026, 11, 17, 10, 0, 0, TimeSpan.Zero), title,
            new(new(id, mark, RecordingState.Completed, null, null, 70000, 1, 1, null), [], [], new Dictionary<Guid, string>()),
            new Dictionary<string, string>(), true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Minutes_and_transcripts_cannot_swap_when_same_title_meetings_finish_in_reverse_order(bool htmlFirst)
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        void SaveMinutes(Guid id, string marker) => OpenArchive().Save(ArchiveRoot, MeetingDay, "例会", Version(id, marker), new(10, 0));
        if (htmlFirst) { SaveMinutes(b, "Minutes B"); SaveMinutes(a, "Minutes A"); }
        var folderA = WriteTranscript(a, "例会", "Transcript A");
        var folderB = WriteTranscript(b, "例会", "Transcript B");
        if (!htmlFirst) { SaveMinutes(b, "Minutes B"); SaveMinutes(a, "Minutes A"); }
        Assert.NotEqual(folderA, folderB);
        foreach (var (id, folder, mark) in new[] { (a, folderA, "A"), (b, folderB, "B") })
        {
            var html = OpenArchive().Inspect(id, ArchiveRoot);
            var text = new TranscriptExportArchive(DataRoot).Inspect(id, ArchiveRoot);
            Assert.Equal(folder, html.DirectoryPath);
            Assert.Equal(folder, text.DirectoryPath);
            Assert.Contains("Minutes " + mark, File.ReadAllText(html.FilePath!));
            Assert.Contains("Transcript " + mark, File.ReadAllText(text.FilePath!));
        }
    }

    [Fact]
    public void External_edits_are_preserved_warned_about_and_never_reported_as_current_after_refresh()
    {
        var id = Guid.NewGuid();
        var text = new TranscriptExportArchive(DataRoot);
        var archive = OpenArchive();
        var dir = WriteTranscript(id, "例会", "old");
        archive.Save(ArchiveRoot, MeetingDay, "例会", Version(id, "old"), new(10, 0));
        var originalHtml = archive.Inspect(id, ArchiveRoot).FilePath!;
        var originalText = text.Inspect(id, ArchiveRoot).FilePath!;
        File.AppendAllText(originalText, "manual");
        File.AppendAllText(originalHtml, "manual");
        Assert.Null(text.Inspect(id, ArchiveRoot).FilePath);
        Assert.Null(archive.Inspect(id, ArchiveRoot).FilePath);
        Assert.Equal(dir, WriteTranscript(id, "例会", "redacted"));
        archive.Save(ArchiveRoot, MeetingDay, "例会", Version(id, "redacted"), new(10, 0));
        foreach (var (old, result) in new[] { (originalHtml, OpenArchive().Inspect(id, ArchiveRoot)),
            (originalText, new TranscriptExportArchive(DataRoot).Inspect(id, ArchiveRoot)) })
        {
            Assert.Equal(dir, result.DirectoryPath);
            Assert.Contains("manual", File.ReadAllText(old));
            Assert.Contains(old, result.Warning);
            Assert.Contains("redacted", File.ReadAllText(result.FilePath!));
            Assert.DoesNotContain("old", File.ReadAllText(result.FilePath!));
        }
        archive.Retire(id);
        text.Purge(id, new Dictionary<string, string>(), null);
        Assert.Equal(new[] { originalHtml, originalText }.Order(), Directory.GetFiles(dir).Order());
    }

    [Fact]
    public void Locked_previous_transcript_survives_retry_and_purge_without_becoming_an_orphan()
    {
        var id = Guid.NewGuid();
        var old = Assert.Single(Directory.GetFiles(WriteTranscript(id, "初稿", "private"), "*.md"));
        using (File.Open(old, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.ThrowsAny<IOException>(() => WriteTranscript(id, "修订稿", "shared"));
            var current = new TranscriptExportArchive(DataRoot).Inspect(id, ArchiveRoot);
            Assert.Contains("待清理", current.Warning);
            Assert.Contains("shared", File.ReadAllText(current.FilePath!));
        }
        var updated = WriteTranscript(id, "修订稿", "shared");
        Assert.False(File.Exists(old));
        Assert.Single(Directory.GetFiles(updated, "*.md"));
        new TranscriptExportArchive(DataRoot).Purge(id, new Dictionary<string, string>(), null);
        Assert.Empty(Directory.GetFiles(ArchiveRoot, "*.md", SearchOption.AllDirectories));
    }

    [Fact]
    public void Scan_detects_replaced_corrupt_deleted_and_restored_indexes_even_with_identical_metadata()
    {
        var version = Version(Guid.NewGuid(), "已保存");
        var archive = OpenArchive();
        archive.Save(ArchiveRoot, MeetingDay, "原先标题", version);
        var scan = archive.OpenScan();
        Assert.Equal(ArchiveRoot, scan.ExistingLocation(ArchiveRoot, version));
        var index = Path.Combine(DataRoot, "minutes-archive-index.json");
        var original = File.ReadAllText(index);
        var stamp = File.GetLastWriteTimeUtc(index);
        var replacement = version with { MeetingId = Guid.NewGuid() };
        var rewritten = original.Replace(version.MeetingId.ToString(), replacement.MeetingId.ToString());
        Assert.NotEqual(original, rewritten);
        var length = new FileInfo(index).Length;
        void ReplaceIndex(string text)
        {
            File.WriteAllText(index + ".tmp", text);
            File.SetLastWriteTimeUtc(index + ".tmp", stamp);
            File.Move(index + ".tmp", index, overwrite: true);
            Assert.Equal(length, new FileInfo(index).Length);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(index));
        }

        ReplaceIndex(rewritten);
        Assert.Null(scan.ExistingLocation(ArchiveRoot, version));
        Assert.Equal(ArchiveRoot, scan.ExistingLocation(ArchiveRoot, replacement));
        ReplaceIndex("!" + rewritten[1..]);
        Assert.Throws<IOException>(() => scan.ExistingLocation(ArchiveRoot, replacement));
        File.Delete(index);
        Assert.Null(scan.ExistingLocation(ArchiveRoot, replacement));
        ReplaceIndex(original);
        Assert.Equal(ArchiveRoot, scan.ExistingLocation(ArchiveRoot, version));
        Assert.Null(scan.ExistingLocation(ArchiveRoot, replacement));
    }

    [Fact]
    public void Scan_does_not_retain_authority_over_edited_HTML_and_observes_exclusions()
    {
        var version = Version(Guid.NewGuid(), "原文");
        var archive = OpenArchive();
        archive.Save(ArchiveRoot, MeetingDay, "标题", version);
        var scan = archive.OpenScan();
        Assert.Equal(ArchiveRoot, scan.ExistingLocation(ArchiveRoot, version));
        var file = scan.ResolveTargetPath(ArchiveRoot, version.MeetingId)!;
        var stamp = File.GetLastWriteTimeUtc(file);
        var edited = version.Artifact.Html.Replace("原文", "手改");
        File.WriteAllText(file, edited);
        File.SetLastWriteTimeUtc(file, stamp);
        Assert.Null(scan.ExistingLocation(ArchiveRoot, version));
        Assert.Equal(file, archive.Retire(version.MeetingId, rememberEdits: true));
        Assert.Null(scan.Find(ArchiveRoot, MeetingDay, "标题", version,
            presentIfNeeded: () => throw new InvalidOperationException("Hidden archive must stay hidden")));
        Assert.Null(scan.Inspect(version.MeetingId, ArchiveRoot).FilePath);
        Assert.Equal(edited, File.ReadAllText(file));
    }

    [Fact]
    public void Old_templates_only_present_when_needed_and_recheck_ownership_after_presentation()
    {
        var version = Version(Guid.NewGuid(), "原先内容");
        var archive = OpenArchive();
        archive.Save(ArchiveRoot, MeetingDay, "原先标题", version);
        var scan = archive.OpenScan();
        Assert.Equal(ArchiveRoot, scan.Find(ArchiveRoot, MeetingDay, "原先标题", version,
            presentIfNeeded: () => throw new InvalidOperationException("Unnecessary presentation")));
        var other = Version(Guid.NewGuid(), "另一个会议");
        var calls = 0;
        var found = scan.Find(ArchiveRoot, MeetingDay, "变更标题", version, presentIfNeeded: () =>
        {
            calls++;
            Assert.False(Monitor.IsEntered(MeetingArchiveFolders.Gate));
            archive.Save(ArchiveRoot, MeetingDay, "变更标题", other);
            return version;
        });
        Assert.Equal(1, calls);
        Assert.Equal(ArchiveRoot, found);
        var first = scan.Inspect(version.MeetingId, ArchiveRoot);
        var second = scan.Inspect(other.MeetingId, ArchiveRoot);
        Assert.NotEqual(first.DirectoryPath, second.DirectoryPath);
        Assert.Equal(version.Artifact.Html, File.ReadAllText(first.FilePath!));
        Assert.Equal(other.Artifact.Html, File.ReadAllText(second.FilePath!));
    }

    [Fact]
    public void Startup_can_reuse_only_an_indexed_and_unchanged_archive_for_the_same_version()
    {
        var id = Guid.NewGuid();
        var version = Version(id, "原先内容");
        var archive = OpenArchive();
        archive.Save(ArchiveRoot, MeetingDay, "原先标题", version);
        Assert.Equal(ArchiveRoot, OpenArchive().ExistingLocation(ArchiveRoot, version));
        Assert.Null(archive.ExistingLocation(ArchiveRoot, Version(id, "新内容")));
        Assert.Null(archive.ExistingLocation(ArchiveRoot, Version(Guid.NewGuid(), "原先内容")));
        var html = archive.Inspect(id, ArchiveRoot).FilePath!;
        File.AppendAllText(html, "外部批注");
        Assert.Null(archive.ExistingLocation(ArchiveRoot, version));
        Assert.Contains("外部批注", File.ReadAllText(html));
    }
}
