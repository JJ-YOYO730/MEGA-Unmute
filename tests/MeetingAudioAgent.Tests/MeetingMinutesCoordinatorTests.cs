using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Tests;

public sealed partial class MeetingMinutesCoordinatorTests
{
    [Fact]
    public async Task Automatic_transcripts_use_the_confirmed_local_week_time_and_title()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "20261117_103400_Meeting_腾讯会议.mp3");
        await h.Start(backfillTitles: false);
        var confirmed = new DateTimeOffset(2026, 11, 22, 16, 3, 0, TimeSpan.Zero);
        await h.Minutes.SetMeetingMetadataAsync(id, "架构接口评审", confirmed, confirmed.AddMinutes(20));

        await h.Engine.RefreshExportsAsync(id);

        var folder = Path.Combine(h.Settings.OutputDirectory, "2026-11-23至2026-11-29", "2026-11-23 星期一", "00-03 架构接口评审");
        Assert.Equal(Path.Combine(folder, "原始转写稿.md"), TranscriptFile(h));
        Assert.Equal(".md", Path.GetExtension(Assert.Single(Directory.GetFiles(folder))));
        Assert.Single(Directory.GetDirectories(h.Settings.OutputDirectory));
    }

    [Fact]
    public async Task Automatic_transcripts_reserve_distinct_paths_and_rename_only_the_changed_recording()
    {
        await using var h = new Host();
        var first = h.Seed(RecordingState.Completed, name: "20261117_103400_Meeting_腾讯会议.mp3");
        var second = h.Seed(RecordingState.Completed, name: "20261117_103425_Meeting_腾讯会议.mp3");
        var time = new DateTimeOffset(2026, 11, 17, 10, 34, 0, TimeSpan.FromHours(8));
        var week = Path.Combine(h.Settings.OutputDirectory, "2026-11-16至2026-11-22", "2026-11-17 星期二");
        var unrelated = Path.Combine(week, "10-34 接口评审");
        // The metadata changes schedule an export, so the unrelated folder must already own this name.
        Directory.CreateDirectory(unrelated);
        var note = Path.Combine(unrelated, "手工文件.txt");
        await File.WriteAllTextAsync(note, "保留");

        await h.Start(backfillTitles: false);
        await h.Minutes.SetMeetingMetadataAsync(first, "接口评审", time, null);
        await h.Minutes.SetMeetingMetadataAsync(second, "接口评审", time.AddSeconds(25), null);
        await h.Engine.RefreshExportsAsync(first);
        await h.Engine.RefreshExportsAsync(second);
        var originalPaths = Directory.GetFiles(week, "原始转写稿.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(2, originalPaths.Length);
        await h.Minutes.SetMeetingMetadataAsync(first, "改过会议标题", time, null);
        await h.Engine.RefreshExportsAsync(first);

        var updated = Directory.GetFiles(week, "原始转写稿.md", SearchOption.AllDirectories);
        Assert.Equal(2, updated.Length);
        Assert.Single(originalPaths.Intersect(updated));
        Assert.Contains(Path.Combine(week, "10-34 改过会议标题", "原始转写稿.md"), updated);
        Assert.Equal(new[] { note }, Directory.GetFiles(unrelated));
        Assert.Equal("保留", await File.ReadAllTextAsync(note));
        Assert.Equal(3, Directory.GetDirectories(week).Length);
    }

    [Fact]
    public async Task Automatic_transcripts_keep_legacy_marker_and_response_separate_and_record_the_full_id()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "20261117_103400_Meeting_腾讯会议.mp3");
        await h.Start(backfillTitles: false);
        var folder = Path.Combine(h.Settings.OutputDirectory, "原始转写", "2026-11-16至2026-11-22", "2026-11-17 10-34 腾讯会议");
        var raw = Path.Combine(folder, "原始响应");
        Directory.CreateDirectory(raw);
        var attachment = Path.Combine(raw, "chunk-00000-attempt-001.json");
        await File.WriteAllTextAsync(attachment, "原始导出");
        await File.WriteAllTextAsync(Path.Combine(folder, "转写稿.json"), JsonSerializer.Serialize(new { Recording = new { Id = id } }));

        await h.Engine.RefreshExportsAsync(id);

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "转写稿.json")));
        Assert.Equal(id, document.RootElement.GetProperty("Recording").GetProperty("Id").GetGuid());
        Assert.False(File.Exists(Path.Combine(folder, "转写稿.txt")));
        var current = TranscriptFile(h);
        Assert.EndsWith("原始转写稿.md", current);
        Assert.NotEqual(folder, Path.GetDirectoryName(current));
        var index = JsonNode.Parse(File.ReadAllText(Path.Combine(h.Paths.DataRoot, "transcript-export-index.json")))!.AsArray();
        Assert.Equal(id, index.Single()!["RecordingId"]!.GetValue<Guid>());
        Assert.Equal("原始导出", await File.ReadAllTextAsync(attachment));
        Assert.Single(Directory.GetFiles(h.Settings.OutputDirectory, "转写稿.json", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_independent_capture_directory_uses_the_weekly_layout_even_when_the_default_is_unavailable(bool unavailableDefault)
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "录音样本.mp3");
        var recording = h.Store.GetRecording(id);
        var time = new DateTimeOffset(2026, 11, 17, 10, 34, 0, TimeSpan.FromHours(8));
        var capture = new CaptureMetadata(Path.Combine(h.Paths.DataRoot, "capture-fixture"), "飞书会议", time, time.AddSeconds(3), false);
        h.Store.SaveRecording(recording with { Capture = capture });
        await h.Start(backfillTitles: false);
        var defaultRoot = h.Settings.OutputDirectory;
        if (unavailableDefault) h.Settings.OutputDirectory = "\0";

        await h.Engine.RefreshExportsAsync(id);

        var expected = Path.Combine(capture.ResultsDirectory, "2026-11-16至2026-11-22", "2026-11-17 星期二", "10-34 飞书会议", "原始转写稿.md");
        Assert.Equal(expected, Assert.Single(Directory.GetFiles(capture.ResultsDirectory, "原始转写稿.md", SearchOption.AllDirectories)));
        Assert.False(Directory.Exists(defaultRoot) && Directory.EnumerateFiles(defaultRoot, "*.md", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task Content_deduplication_hides_the_old_empty_meeting_but_keeps_real_waiting_recordings()
    {
        await using var h = new Host();
        const string name = "20261125_105927_capture_fixture.mp3";
        var day = new DateOnly(2026, 11, 25);
        var canonicalId = h.Seed(RecordingState.Completed, name: name);
        var canonical = h.Store.GetRecording(canonicalId);
        var start = DateTimeOffset.Parse("2026-11-25T10:59:27.600+08:00", System.Globalization.CultureInfo.InvariantCulture);
        h.Store.SaveRecording(canonical with { Capture = new(h.Paths.DataRoot, "飞书会议", start, start.AddSeconds(3), false) });

        var alias = new Recording(Guid.NewGuid(), name, null, null, canonical.ConfigVersion, RecordingState.WaitingStable, DurationMs: 3000);
        var source = new SourceVersion(Guid.NewGuid(), Path.Combine(h.Paths.DataRoot, name), 1000, start, "import");
        h.Store.SaveRecording(alias, source);
        var waiting = alias with { Id = Guid.NewGuid(), Name = "20261125_105927_pending.wav" };
        h.Store.SaveRecording(waiting);
        await h.Start(backfillTitles: false);
        var saved = await StoreLegacyMinutes(h, canonicalId, "正式会议纪要");
        Assert.Contains((await h.Minutes.GetDayAsync(day)).Meetings, x => x.Id == alias.Id);

        var duplicate = h.Store.SaveRecording(
            alias with { State = RecordingState.Ready, ContentHash = canonical.ContentHash },
            source with { Sha256 = canonical.ContentHash });
        Assert.Equal(canonicalId, duplicate.Id);
        Assert.Null(h.Store.FindRecording(alias.Id));
        Assert.NotNull(new MeetingMinutesRepository(h.Paths).GetMeeting(alias.Id));

        var agenda = await h.Minutes.GetDayAsync(day);
        Assert.Equal(2, agenda.Meetings.Count);
        Assert.Contains(agenda.Meetings, x => x.Id == canonicalId && x.CurrentVersionId == saved.Id);
        Assert.Contains(agenda.Meetings, x => x.Id == waiting.Id && !x.HasMinutes);
        Assert.DoesNotContain(await h.Minutes.GetMeetingSummariesAsync(), x => x.Id == alias.Id);
        Assert.Equal(saved.Id, (await h.Minutes.GetMeetingAsync(canonicalId)).CurrentVersion!.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_meeting_with_saved_content_remains_visible_if_its_recording_is_missing(bool hasTranscript)
    {
        await using var h = new Host();
        var originalId = h.Seed(RecordingState.Completed, name: "20261125_105927_recording.wav");
        await h.Start(backfillTitles: false);
        var repository = new MeetingMinutesRepository(h.Paths, backfillTitles: false);
        var template = repository.GetMeeting(originalId)!;
        var historicalId = Guid.NewGuid();
        repository.SaveMeeting(template with
        {
            Id = historicalId,
            SourceState = RecordingState.WaitingStable,
            Source = template.Source with
            {
                MeetingId = historicalId, IsComplete = false, Lines = hasTranscript ? template.Source.Lines : []
            }
        });
        if (!hasTranscript)
        {
            await StoreLegacyMinutes(h, historicalId, "历史纪要");
            repository.UpdateMeeting(historicalId, meeting => meeting with { CurrentVersionId = null });
        }

        Assert.Null(h.Store.FindRecording(historicalId));
        Assert.Contains((await h.Minutes.GetDayAsync(new DateOnly(2026, 11, 25))).Meetings, x => x.Id == historicalId);
        Assert.Contains(await h.Minutes.GetMeetingSummariesAsync(), x => x.Id == historicalId);
    }

    [Fact]
    public async Task Missing_recording_does_not_offer_speaker_review_cards()
    {
        await using var h = new Host();

        Assert.Empty(h.Engine.GetSpeakerReviewCards(Guid.NewGuid()));
    }

    [Fact]
    public async Task Missing_recording_reports_the_same_problem_for_transcript_and_playback()
    {
        await using var h = new Host();
        var id = Guid.NewGuid();

        var transcript = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Engine.GetTranscriptAsync(id));
        var playback = Assert.Throws<InvalidOperationException>(() => h.Engine.GetTranscriptPlaybackTracks(id));
        Assert.Equal("该会议缺少原始录音记录，无法打开转写或试听。", transcript.Message);
        Assert.Equal(transcript.Message, playback.Message);
    }

    [Theory]
    [InlineData(RecordingState.Ready)]
    [InlineData(RecordingState.Queued)]
    public async Task Detached_empty_capture_is_hidden_but_saved_capture_transcript_remains_visible(RecordingState state)
    {
        await using var h = new Host();
        var canonicalId = h.Seed(RecordingState.Completed, name: "20261125_105927_capture_fixture.mp3");
        await h.Start(backfillTitles: false);
        var repository = new MeetingMinutesRepository(h.Paths, backfillTitles: false);
        var existing = repository.GetMeeting(canonicalId)!;
        var start = new DateTimeOffset(2026, 11, 25, 10, 59, 27, TimeSpan.FromHours(8));
        var capture = new CaptureMetadata(h.Paths.DataRoot, "会议录音", start, start.AddSeconds(3), false);
        var detachedId = Guid.NewGuid();
        var detached = existing with
        {
            Id = detachedId,
            SourceState = state,
            StartTimeSource = MeetingStartTimeSource.Capture,
            StartUtc = capture.StartedAt,
            EndUtc = capture.EndedAt,
            Capture = capture,
            Source = existing.Source with { MeetingId = detachedId, IsComplete = false, Lines = [] }
        };
        repository.SaveMeeting(detached);
        var savedId = Guid.NewGuid();
        repository.SaveMeeting(detached with
        {
            Id = savedId,
            Source = detached.Source with { MeetingId = savedId, Lines = existing.Source.Lines }
        });

        var timeline = (await h.Minutes.GetDayAsync(new DateOnly(2026, 11, 25))).Meetings;
        var summaries = await h.Minutes.GetMeetingSummariesAsync();
        Assert.DoesNotContain(timeline, meeting => meeting.Id == detachedId);
        Assert.DoesNotContain(summaries, meeting => meeting.Id == detachedId);
        Assert.Contains(timeline, meeting => meeting.Id == savedId);
        Assert.Contains(summaries, meeting => meeting.Id == savedId);
    }

    [Fact]
    public async Task Startup_backfills_saved_titles_and_topics_keeps_manual_names_and_leaves_undecided_on_disk()
    {
        await using var h = new Host();
        var dingtalk = h.Seed(RecordingState.Completed, name: "钉钉会议.wav");
        var feishu = h.Seed(RecordingState.Completed, name: "飞书会议.wav");
        var user = h.Seed(RecordingState.Completed, name: "腾讯会议.wav");
        var unknown = h.Seed(RecordingState.Completed, name: "未标注录音.wav");
        await h.Start(backfillTitles: false);
        await h.Minutes.SetMeetingMetadataAsync(user, "我手动改过的标题", null, null);
        var first = await StoreLegacyMinutes(h, dingtalk, "交付安排评审");
        await StoreLegacyMinutes(h, feishu, "飞书会议", "联调准备项复核");
        await StoreLegacyMinutes(h, user, "候选题名");
        await StoreLegacyMinutes(h, unknown, "会议纪要", "讨论情况");
        Assert.Equal(0, await h.Minutes.BackfillMeetingTitlesAsync());

        await h.Restart();
        var titles = (await h.Minutes.GetMeetingSummariesAsync()).ToDictionary(meeting => meeting.Id);
        Assert.Equal("交付安排评审", titles[dingtalk].Title);
        Assert.Equal("钉钉会议", titles[dingtalk].SourceLabel);
        Assert.True(titles[dingtalk].CanUndoTitleBackfill);
        Assert.Equal("联调准备项复核", titles[feishu].Title);
        Assert.Equal("飞书会议", titles[feishu].SourceLabel);
        Assert.Equal("我手动改过的标题", titles[user].Title);
        Assert.Equal("腾讯会议", titles[user].SourceLabel);
        Assert.False(titles[user].CanUndoTitleBackfill);
        Assert.True(titles[user].HasExplicitTitle);
        Assert.Equal("未标注录音", titles[unknown].Title);
        Assert.False(titles[unknown].CanUndoTitleBackfill);
        Assert.Equal(first.InputVersion, (await h.Minutes.GetMeetingAsync(dingtalk)).Source.InputVersion);
        Assert.Equal(first.Id, titles[dingtalk].CurrentVersionId);
        Assert.Equal(0, await h.Minutes.BackfillMeetingTitlesAsync());

        await h.Minutes.UndoTitleBackfillAsync(dingtalk);
        await h.Restart();
        var restored = (await h.Minutes.GetMeetingAsync(dingtalk)).Meeting;
        Assert.Equal("钉钉会议", restored.Title);
        Assert.False(restored.CanUndoTitleBackfill);
        Assert.Equal(first.Id, restored.CurrentVersionId);
        Assert.Equal(0, h.Generator.MeetingRequests);
        Assert.Equal(0, h.Generator.DayRequests);
        Assert.Equal(0, h.Asr.Requests);
    }

    [Theory]
    [InlineData("企业微信-会议", "企业微信-会议")]
    [InlineData("企业微信－会议", "企业微信会议")]
    [InlineData("WeCom Meeting", "WeCom_Meeting")]
    public async Task Startup_backfills_captured_wecom_default_from_saved_topic(string placeholder, string savedTitle)
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "20261120_140100_capture_fixture.mp3");
        var start = DateTimeOffset.Parse("2026-11-20T14:01:00+08:00", System.Globalization.CultureInfo.InvariantCulture);
        var recording = h.Store.GetRecording(id);
        h.Store.SaveRecording(recording with { Capture = new(h.Paths.DataRoot, placeholder, start, start.AddMinutes(17), false) });
        await h.Start(backfillTitles: false);
        var version = await StoreLegacyMinutes(h, id, savedTitle, "接口配置评审");
        await h.Engine.RefreshExportsAsync(id);
        var exportRoot = h.Store.GetRecording(id).Capture!.ResultsDirectory;
        var originalExport = Assert.Single(Directory.GetFiles(exportRoot, "原始转写稿.md", SearchOption.AllDirectories));
        await h.Restart();

        var detail = await h.Minutes.GetMeetingAsync(id);
        Assert.Equal("接口配置评审", detail.Meeting.Title);
        Assert.Equal("企业微信会议", detail.Meeting.SourceLabel);
        Assert.Equal(version.Id, detail.CurrentVersion!.Id);
        Assert.False(detail.Meeting.HasExplicitTitle);
        Assert.Null(MeetingTitles.GenericLabel("企业微信-接口配置评审"));
        var newFolder = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(originalExport)!)!, "14-01 接口配置评审");
        await Until(() => Task.FromResult(File.Exists(Path.Combine(newFolder, "原始转写稿.md")) && !File.Exists(originalExport)));

        await h.Minutes.UndoTitleBackfillAsync(id);
        var restored = (await h.Minutes.GetMeetingAsync(id)).Meeting;
        Assert.Equal(placeholder, restored.Title);
        Assert.True(restored.HasExplicitTitle);
        await Until(() => Task.FromResult(File.Exists(originalExport) && !Directory.Exists(newFolder)));
        Assert.Equal(0, h.Generator.MeetingRequests);
        Assert.Equal(0, h.Asr.Requests);
    }

    [Fact]
    public async Task Empty_previous_result_can_gain_a_title_when_new_minutes_are_adopted()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "普通录音.wav");
        await h.Start(backfillTitles: false);
        var previous = await StoreLegacyMinutes(h, id, "会议纪要");
        await h.Restart();
        Assert.Equal("普通录音", (await h.Minutes.GetMeetingAsync(id)).Meeting.Title);

        h.Generator.CreateArtifact = source => TitledArtifact(source, "看板验收范围确认");
        await h.Minutes.QueueMeetingAsync(id, force: true);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion?.Id != previous.Id);
        var updated = await h.Minutes.GetMeetingAsync(id);
        Assert.Equal("看板验收范围确认", updated.Meeting.Title);
        Assert.Null(updated.Meeting.CandidateVersionId);
        Assert.Equal(1, h.Generator.MeetingRequests);
    }

    [Theory]
    [InlineData("接口配置复核", null, "接口配置复核")]
    [InlineData("企业微信-会议", "接口配置复核", "接口配置复核")]
    [InlineData("企业微信-会议", "讨论情况", "接口配置初审")]
    public async Task Regeneration_refreshes_the_automatic_title_when_the_minutes_have_a_specific_topic(
        string newTitle, string? topic, string expected)
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "企业微信-会议.wav");
        await h.Start(backfillTitles: false);
        var previous = await StoreLegacyMinutes(h, id, "接口配置初审");
        await h.Restart();
        Assert.Equal("接口配置初审", (await h.Minutes.GetMeetingAsync(id)).Meeting.Title);

        h.Generator.CreateArtifact = source => TitledArtifact(source, newTitle, topic);
        await h.Minutes.QueueMeetingAsync(id, force: true);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion?.Id != previous.Id);
        Assert.Equal(expected, (await h.Minutes.GetMeetingAsync(id)).Meeting.Title);

        await h.Restart();
        var summary = (await h.Minutes.GetMeetingAsync(id)).Meeting;
        Assert.Equal(expected, summary.Title);
        Assert.False(summary.HasExplicitTitle);
        Assert.Equal(1, h.Generator.MeetingRequests);
    }

    [Fact]
    public async Task Startup_reconciles_an_old_automatic_title_with_the_saved_current_version()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "企业微信-会议.wav");
        await h.Start(backfillTitles: false);
        await StoreLegacyMinutes(h, id, "接口配置初审");
        await h.Restart();
        Assert.Equal("接口配置初审", (await h.Minutes.GetMeetingAsync(id)).Meeting.Title);

        var latest = await StoreLegacyMinutes(h, id, "企业微信-会议", "接口配置复核");
        await h.Restart();

        var summary = (await h.Minutes.GetMeetingAsync(id)).Meeting;
        Assert.Equal(latest.Id, summary.CurrentVersionId);
        Assert.Equal("接口配置复核", summary.Title);
        Assert.Equal(0, h.Generator.MeetingRequests);
    }

    [Fact]
    public async Task Manual_minutes_title_survives_adopting_new_generated_versions()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "腾讯会议.wav");
        await h.Start(backfillTitles: false);
        var generated = await StoreLegacyMinutes(h, id, "旧版纪要主题");
        var source = (await h.Minutes.GetMeetingAsync(id)).Source;
        var legacy = new MeetingMinutesRepository(h.Paths, backfillTitles: false);
        var edited = legacy.SaveManualVersion(id, TitledArtifact(source, "人工改的纪要标题"), 0, DateTimeOffset.UtcNow, generated.Id);

        await h.Restart();
        h.Generator.CreateArtifact = input => TitledArtifact(input, "新生成的纪要标题");
        await h.Minutes.QueueMeetingAsync(id, force: true);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion?.Id != edited.Id);
        await h.Restart();
        var summary = (await h.Minutes.GetMeetingAsync(id)).Meeting;
        Assert.Equal("人工改的纪要标题", summary.Title);
        Assert.Equal("腾讯会议", summary.SourceLabel);
        Assert.False(summary.CanUndoTitleBackfill);
    }

    [Theory]
    [InlineData("星环系统上线确认")]
    [InlineData("晨光设备联调进度复核和版本发布计划评审会")] // exactly 20 characters
    [InlineData("7142 控制器接口评审 FRAME 校验方案及测试记录")]
    [InlineData("版次更新后控制器接口校验及联调工具 API7250Beta 设计文档")]
    [InlineData("产品👩‍💻设计交互验收复盘与版本发布安排及现场记录")]
    public void Generated_titles_keep_whole_words_and_are_not_expanded_to_a_longer_topic(string title)
    {
        var source = MeetingMinutesRepositoryTests.Source(Guid.NewGuid());
        var artifact = GeneratedTitleArtifact(source, title, title + "的会议细节");
        Assert.Equal(title, JsonNode.Parse(artifact.DataJson)!["title"]!.GetValue<string>());
        Assert.Equal(title, artifact.Auxiliary.Title);
        Assert.Equal(title, MeetingTitles.ExtractTitle(artifact, "飞书会议", "飞书会议.wav", legacy: false));
    }

    [Fact]
    public void Invalid_generated_titles_fall_back_to_a_complete_topic_instead_of_a_fragment()
    {
        const string topic = "7142 控制器接口评审 FRAME 校验方案及测试记录";
        var source = MeetingMinutesRepositoryTests.Source(Guid.NewGuid());
        foreach (var title in new[] { "会议纪要", new string('甲', 241) })
            Assert.Equal(topic, GeneratedTitleArtifact(source, title, topic).Auxiliary.Title);
    }

    [Fact]
    public async Task Switching_between_saved_versions_preserves_the_original_and_the_new_full_title()
    {
        const string oldTitle = "7142 控制器接口评审 FRAME 校";
        const string newTitle = "7142 控制器接口评审 FRAME 校验方案及测试记录";
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "企业微信-会议.wav");
        await h.Start(backfillTitles: false);
        var oldVersion = await StoreLegacyMinutes(h, id, oldTitle);
        await h.Restart();
        Assert.Equal(oldTitle, (await h.Minutes.GetMeetingAsync(id)).Meeting.Title);
        h.Generator.CreateArtifact = source => GeneratedTitleArtifact(source, newTitle, newTitle + "的细节");
        await h.Minutes.QueueMeetingAsync(id, force: true);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion?.Id != oldVersion.Id);
        var generated = await h.Minutes.GetMeetingAsync(id);
        Assert.Equal(newTitle, generated.Meeting.Title);

        await h.Restart();
        await h.Minutes.UseMinutesVersionAsync(id, oldVersion.Id);
        var legacy = await h.Minutes.GetMeetingAsync(id);
        Assert.Equal(oldTitle, legacy.Meeting.Title);
        Assert.Equal(oldTitle, legacy.CurrentVersion!.Artifact.Auxiliary.Title);
        await h.Minutes.UseMinutesVersionAsync(id, generated.CurrentVersion!.Id);
        Assert.Equal(newTitle, (await h.Minutes.GetMeetingAsync(id)).Meeting.Title);
        Assert.Equal(1, h.Generator.MeetingRequests);
        Assert.Equal(0, h.Asr.Requests);
    }

    private static MinutesArtifact GeneratedTitleArtifact(MeetingTranscript source, string title, string topic)
    {
        var facts = new JsonObject
        {
            ["title"] = title,
            ["topics"] = new JsonArray(new JsonObject
            {
                ["id"] = "P1", ["title"] = topic, ["refs"] = new JsonArray(source.Lines[0].Id)
            }),
            ["items"] = new JsonArray(new JsonObject
            {
                ["topic_id"] = "P1", ["kind"] = "report", ["text"] = "确认测试安排", ["evidence"] = new JsonArray()
            }),
            ["tasks"] = new JsonArray()
        };
        var data = MinutesPresentation.BuildLocal(source, new MinutesSpeakerLabels(source.Lines, confirmedOnly: true), facts);
        return ApprovedMinutesTemplate.Rebuild(data.ToJsonString(), source, new MeetingAuxiliary("", "", [], []));
    }

    [Fact]
    public void Backfill_uses_at_most_twenty_complete_text_elements()
    {
        const string title = "产品👩‍💻设计交互验收复盘与版本发布安排及现场记录";
        var artifact = new MinutesArtifact("{}", "", "", new(title, "", [], []));
        var result = Assert.IsType<string>(MeetingTitles.ExtractTitle(artifact, "飞书会议", "飞书会议.wav"));
        Assert.StartsWith("产品👩‍💻设计", result);
        Assert.Equal(20, new System.Globalization.StringInfo(result).LengthInTextElements);
    }

    [Fact]
    public void A_long_title_is_not_cut_inside_a_latin_word_or_after_a_joining_word()
    {
        var artifact = new MinutesArtifact("{}", "", "", new("旧版下线后数据同步向 API 迁移及 DB safety 存续", "", [], []));
        Assert.Equal("旧版下线后数据同步向 API 迁移", MeetingTitles.ExtractTitle(artifact, "腾讯会议", "a.wav"));
    }

    [Fact]
    public void A_title_saved_cut_short_is_rebuilt_from_its_section_heading()
    {
        const string data = """{"title":"旧版下线后数据同步向 API 迁移及 D","topics":[{"id":"P1","title":"旧版下线后数据同步向 API 迁移及 DB safety 存续"}]}""";
        var artifact = new MinutesArtifact(data, "", "", new("旧版下线后数据同步向 API 迁移及 D", "", [], []));
        Assert.Equal("旧版下线后数据同步向 API 迁移", MeetingTitles.ExtractTitle(artifact, "腾讯会议", "a.wav"));
    }

    [Theory]
    [InlineData("WXWork 会议")]
    [InlineData("wwmapp")]
    public void Wecom_process_names_are_platform_labels(string title) =>
        Assert.Equal("企业微信会议", MeetingTitles.GenericLabel(title));

    private static async Task<MinutesVersion> StoreLegacyMinutes(Host h, Guid id, string title, string? topic = null)
    {
        var repository = new MeetingMinutesRepository(h.Paths, backfillTitles: false);
        var source = (await h.Minutes.GetMeetingAsync(id)).Source;
        var jobId = Guid.NewGuid();
        var job = repository.EnsureJob(new(jobId, MinutesJobKind.Meeting, id.ToString(), "fixture-" + jobId,
            MinutesJobState.NotRequested, source.InputVersion, "fixture", h.Generator.TemplateVersion, "{}", "{}", DateTimeOffset.UtcNow));
        var version = new MinutesVersion(Guid.NewGuid(), id, DateTimeOffset.UtcNow, source.InputVersion, "fixture",
            h.Generator.TemplateVersion, TitledArtifact(source, title, topic));
        repository.SaveGeneratedVersion(job, version);
        return version;
    }

    private static MinutesArtifact TitledArtifact(MeetingTranscript source, string title, string? topic = null)
    {
        var baseline = MinutesTestData.Artifact(source);
        var data = JsonNode.Parse(baseline.DataJson)!.AsObject();
        data["title"] = title;
        if (topic is not null)
            data["topics"] = new JsonArray(new JsonObject { ["title"] = topic, ["groups"] = new JsonArray() });
        return ApprovedMinutesTemplate.Rebuild(data.ToJsonString(), source, baseline.Auxiliary);
    }

    [Fact]
    public async Task Exclusion_hides_the_default_artifact_and_restoring_scope_reuses_its_compatible_history()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, threeChunks: true);
        var removed = h.Store.GetChunks(id).OrderBy(chunk => chunk.Index).First();
        var key = $"chunk:{removed.Id:N}:0";
        await h.Start(archiveMinutes: true);
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveTargetPath is not null);
        var archived = await h.Minutes.GetMeetingAsync(id);
        var original = archived.CurrentVersion!;
        var html = archived.Meeting.ArchiveTargetPath!;
        Assert.Empty(Directory.GetFiles(archived.Meeting.ArchiveDirectory!, "*.txt", SearchOption.AllDirectories));
        var text = Path.ChangeExtension(html, ".txt");
        File.WriteAllText(text, "手动保留的内容");
        var brief = Assert.Single(await h.Minutes.GetMeetingSummariesAsync());
        Assert.Equal(original.Id, brief.CurrentVersionId);
        Assert.True(brief.HasMinutes);

        await h.Engine.SetSpeakerExclusionAsync(id, key, true);
        var hidden = await h.Minutes.GetMeetingAsync(id);
        Assert.Null(hidden.CurrentVersion);
        Assert.True(hidden.Meeting.HasHiddenMinutes);
        Assert.False(File.Exists(html));
        Assert.Equal("手动保留的内容", File.ReadAllText(text));
        Assert.Null(hidden.Meeting.ArchiveTargetPath);
        Assert.Contains(hidden.Versions, version => version.Id == original.Id);
        Assert.DoesNotContain(hidden.Source.Lines, line => line.Text == "首段");
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Minutes.UseMinutesVersionAsync(id, original.Id));
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        Assert.DoesNotContain(h.Generator.Sources.Last().Lines, line => line.Text == "首段");
        Assert.Equal(2, h.Generator.MeetingRequests);

        await h.Engine.SetSpeakerExclusionAsync(id, key, false);
        Assert.Null((await h.Minutes.GetMeetingAsync(id)).CurrentVersion);
        await h.Minutes.QueueMeetingAsync(id);
        var restored = await h.Minutes.GetMeetingAsync(id);
        Assert.Equal(original.Id, restored.CurrentVersion!.Id);
        Assert.Equal(2, h.Generator.MeetingRequests);
        Assert.False(restored.Meeting.HasHiddenMinutes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Permanent_deletion_retires_owned_minutes_transcripts_and_previews(bool userEdited)
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start(archiveMinutes: true);
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveTargetPath is not null);
        var detail = await h.Minutes.GetMeetingAsync(id);
        var html = detail.Meeting.ArchiveTargetPath!;
        Assert.EndsWith("会议纪要.html", html);
        var preview = await h.Minutes.WriteBrowserPreviewAsync(detail.CurrentVersion!);
        var unrelated = Path.Combine(Path.GetDirectoryName(preview)!, Guid.NewGuid().ToString("N") + ".html");
        File.WriteAllText(unrelated, "保留其他会议");
        await h.Engine.RefreshExportsAsync(id);
        var markdown = TranscriptFile(h);
        var transcript = Path.GetDirectoryName(markdown)!;
        Assert.Equal(Path.GetDirectoryName(html), transcript);
        var userFile = Path.Combine(transcript, "notes.txt");
        if (userEdited)
        {
            File.WriteAllText(userFile, "自己的笔记");
            File.WriteAllText(html, "手工修改归档");
        }
        await h.Engine.DeleteRecordingsAsync([id], recycleImportedAudio: false);
        Assert.True(File.Exists(html));
        Assert.True(File.Exists(preview));
        await h.Engine.PermanentlyDeleteRecordingAsync(id);
        Assert.Equal(userEdited, File.Exists(html));
        Assert.False(File.Exists(markdown));
        Assert.False(File.Exists(preview));
        Assert.Equal("保留其他会议", File.ReadAllText(unrelated));
        Assert.Equal(userEdited, Directory.Exists(transcript));
        Assert.False(File.Exists(Path.ChangeExtension(html, ".txt")));
        if (userEdited)
        {
            Assert.Equal("手工修改归档", File.ReadAllText(html));
            Assert.Equal("自己的笔记", File.ReadAllText(userFile));
        }
        foreach (var index in new[] { "minutes-archive-index.json", "transcript-export-index.json" })
            Assert.Empty(JsonNode.Parse(File.ReadAllText(Path.Combine(h.Paths.DataRoot, index)))!.AsArray());
    }

    [Fact]
    public async Task Historical_recordings_all_import_without_automatic_billing_and_page_reads_are_local()
    {
        await using var h = new Host(); h.Settings.AutoGenerateMinutes = true;
        var ids = Enum.GetValues<RecordingState>().Select(state => h.Seed(state)).ToArray();
        await h.Start();
        for (var i = 0; i < 5; i++)
        {
            var day = await h.Minutes.GetDayAsync(new(2026, 11, 17));
            Assert.Empty(day.Meetings); Assert.Equal(ids.Length, day.UnknownTimeMeetings.Count);
            await h.Minutes.GetMeetingAsync(ids[0]);
        }
        await Task.Delay(150);
        Assert.Equal(0, h.Generator.MeetingRequests); Assert.Equal(0, h.Generator.DayRequests);
        Assert.Equal(0, h.Asr.Requests); Assert.Equal(0, h.Audio.Requests);
    }

    [Fact]
    public async Task Source_monitor_imports_a_commit_from_another_connection_after_a_warm_scan()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start();

        var warmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, EventArgs e) => warmed.TrySetResult();
        h.Minutes.Changed += OnChanged;
        try
        {
            h.Minutes.NotifySettingsChanged();
            await warmed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { h.Minutes.Changed -= OnChanged; }

        var meetings = new MeetingMinutesRepository(h.Paths);
        var originalVersion = meetings.GetMeeting(id)!.Source.InputVersion;
        var line = Assert.Single(h.Store.GetUtterances(id));
        var external = new SqliteRepository(h.Paths);
        external.UpdateUtteranceText(line.Id, "独立连接写入的修订");
        h.Engine.Pause(); // Sends a wake signal without changing source data or settings itself.

        await Until(() => Task.FromResult(meetings.GetMeeting(id)?.Source.InputVersion != originalVersion));
        Assert.Equal("独立连接写入的修订", Assert.Single(meetings.GetMeeting(id)!.Source.Lines).Text);
        Assert.Equal(0, h.Generator.MeetingRequests);
    }

    [Fact]
    public async Task Verified_quiet_recording_is_available_in_details_without_counting_as_a_day_conversation()
    {
        await using var h = new Host();
        h.Settings.AutoGenerateMinutes = true;
        var id = h.Seed(RecordingState.Completed, name: "20261117_093000_长静音.wav");
        var chunk = Assert.Single(h.Store.GetChunks(id));
        h.Store.SaveChunk(chunk with
        {
            SampleCount = 160_000,
            NonSpeechRanges = [new(0, 10_000, AudioNonSpeechKind.NearSilence)]
        });
        h.Store.SaveRecording(h.Store.GetRecording(id) with { DurationMs = 10_000 });
        await h.Start();

        var date = new DateOnly(2026, 11, 17);
        var detail = await h.Minutes.GetMeetingAsync(id);
        Assert.Empty((await h.Minutes.GetDayAsync(date)).Meetings);
        Assert.Empty(await h.Minutes.GetOverviewMarkedDatesAsync(date));
        Assert.True(detail.Source.NoConversationDetected);
        Assert.Empty(detail.Source.Lines);
        Assert.Single(h.Store.GetUtterances(id));
        Assert.Equal(0, h.Generator.MeetingRequests);
        Assert.Equal(0, h.Asr.Requests);

        await h.Minutes.SetMeetingMetadataAsync(id, "人工指定的会议", detail.Meeting.StartUtc, null);
        Assert.Equal(id, Assert.Single((await h.Minutes.GetDayAsync(date)).Meetings).Id);
        Assert.Equal(date, Assert.Single(await h.Minutes.GetOverviewMarkedDatesAsync(date)));
        Assert.Equal(0, h.Generator.MeetingRequests);
    }

    [Fact]
    public async Task One_recording_with_three_chunks_generates_one_ordered_meeting_and_duplicate_events_do_not_resend()
    {
        await using var h = new Host(); h.Settings.AutoGenerateMinutes = true;
        var id = h.Seed(RecordingState.Transcribing, threeChunks: true); await h.Start();
        h.Complete(id); h.Minutes.NotifySettingsChanged();
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        var source = Assert.Single(h.Generator.Sources);
        Assert.Equal(new[] { "首段", "中段", "尾段" }, source.Lines.Select(l => l.Text)); Assert.True(source.IsComplete);
        Assert.Equal(new[] { "chunk:0:speaker:0", "chunk:1:speaker:0", "chunk:2:speaker:0" }, source.Lines.Select(l => l.SpeakerIdentity));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => h.Minutes.QueueMeetingAsync(id)));
        h.Minutes.NotifySettingsChanged(); await Task.Delay(200);
        Assert.Equal(1, h.Generator.MeetingRequests); Assert.Equal(1, h.Generator.ExtractRequests);
        var day = await h.Minutes.GetDayAsync(new(2026, 11, 17)); Assert.Single(day.UnknownTimeMeetings);
        Assert.Equal(0, h.Asr.Requests); Assert.Equal(0, h.Audio.Requests); Assert.Empty(h.Store.GetAttempts());
    }

    [Fact]
    public async Task A_recording_with_legacy_segment_receipts_waits_for_explicit_whole_meeting_generation()
    {
        await using var h = new Host();
        h.Settings.AutoGenerateMinutes = true;
        h.Generator.TemplateVersion = MinutesGenerator.SpeakerCodeTemplateVersion;
        var id = h.Seed(RecordingState.Transcribing, threeChunks: true);
        var repository = new MeetingMinutesRepository(h.Paths);
        repository.Initialize();
        var segment = repository.EnsureJob(new(Guid.NewGuid(), MinutesJobKind.MeetingSegment, id.ToString(), "legacy-segment",
            MinutesJobState.Queued, "fixture", "fixture", MinutesGenerator.SegmentedFactsTemplateVersion, "{}", "{}", DateTimeOffset.UtcNow));
        var step = repository.BeginStep(segment.Id, "extract-0001", "fixture", out _);
        repository.SaveStep(step with { State = CheckpointState.ResponseSaved, Response = "已保存旧版分段" });
        repository.SetJobState(segment.Id, MinutesJobState.Completed);

        await h.Start();
        h.Complete(id);
        h.Minutes.NotifySettingsChanged();
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Source.IsComplete);
        var waiting = await h.Minutes.GetMeetingAsync(id);
        Assert.True(waiting.Meeting.RequiresGenerationConfirmation);
        Assert.Equal(MinutesJobState.NotRequested, waiting.Status);
        Assert.Equal(0, h.Generator.MeetingRequests);
        Assert.DoesNotContain(repository.GetJobs(), job => job.Kind == MinutesJobKind.Meeting);

        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        Assert.Equal(1, h.Generator.MeetingRequests);
        Assert.Equal("已保存旧版分段", repository.GetStep(segment.Id, step.Key)!.Response);
    }

    [Fact]
    public async Task Meeting_queue_uses_the_new_limit_and_digests_current_same_day_versions_once()
    {
        var clock = new DigestClock(DateTimeOffset.Parse("2026-11-17T01:15:00Z"));
        await using var h = new Host { Clock = clock, DayInterval = TimeSpan.FromHours(1) };
        h.Settings.TextConcurrency = 1;
        var ids = Enumerable.Range(0, 3).Select(_ => h.Seed(RecordingState.Completed)).ToArray();
        await h.Start();
        var day = new DateOnly(2026, 11, 17);
        var start = new DateTimeOffset(2026, 11, 17, 1, 0, 0, TimeSpan.Zero);
        h.Generator.FinalHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            for (var i = 0; i < ids.Length; i++)
            {
                await h.Minutes.SetMeetingMetadataAsync(ids[i], $"会议{i + 1}", start.AddHours(i), null);
                await h.Minutes.QueueMeetingAsync(ids[i]);
            }
            await Until(() => Task.FromResult(Volatile.Read(ref h.Generator.MeetingRequests) == 1));
            Assert.Equal(MinutesJobState.Queued, (await h.Minutes.GetMeetingAsync(ids[1])).Status);

            h.Settings.TextConcurrency = 2;
            await Until(() => Task.FromResult(Volatile.Read(ref h.Generator.MeetingRequests) == 2));
            Assert.Equal(MinutesJobState.Queued, (await h.Minutes.GetMeetingAsync(ids[2])).Status);
            await h.Minutes.QueueMeetingAsync(ids[0], force: true);
            Assert.Equal(3, new MeetingMinutesRepository(h.Paths).GetJobs().Count(job => job.Kind == MinutesJobKind.Meeting));
            Assert.Equal(0, Volatile.Read(ref h.Generator.DayRequests));
        }
        finally { h.Generator.FinalHold.TrySetResult(); }

        await Until(async () => (await h.Minutes.GetDayAsync(day)).Meetings.Count(meeting => meeting.HasMinutes) == 3);
        clock.Advance(TimeSpan.FromMinutes(45));
        h.Minutes.NotifySettingsChanged();
        await Until(async () => (await h.Minutes.GetDayAsync(day)).Highlights.Count == 1);
        Assert.Equal(3, Volatile.Read(ref h.Generator.MeetingRequests));
        Assert.Equal(ids, Assert.Single(h.Generator.DayInputs).Select(meeting => meeting.MeetingId));
        Assert.Equal(1, Volatile.Read(ref h.Generator.DayRequests));
    }

    [Fact]
    public async Task Explicit_regeneration_coalesces_active_clicks_and_automatically_uses_the_new_version()
    {
        await using var h = new Host(); var id = h.Seed(RecordingState.Completed); await h.Start();
        var day = new DateOnly(2026, 11, 17);
        await h.Minutes.SetMeetingMetadataAsync(id, "回归评审", DateTimeOffset.Parse("2026-11-17T01:00:00Z"), null);
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetDayAsync(day)).Highlights.Count == 1);
        var original = (await h.Minutes.GetMeetingAsync(id)).CurrentVersion!.Id;
        h.Generator.FinalHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await h.Minutes.QueueMeetingAsync(id, force: true);
        await Until(() => Task.FromResult(h.Generator.MeetingRequests == 2));
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => h.Minutes.QueueMeetingAsync(id, force: true)));
            var jobs = new MeetingMinutesRepository(h.Paths).GetJobs().Where(job => job.Kind == MinutesJobKind.Meeting).ToArray();
            Assert.Equal(2, jobs.Length); Assert.Equal(2, h.Generator.MeetingRequests);
        }
        finally { h.Generator.FinalHold.TrySetResult(); }
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion?.Id != original);
        var detail = await h.Minutes.GetMeetingAsync(id); Assert.NotEqual(original, detail.CurrentVersion!.Id);
        Assert.Null(detail.Meeting.CandidateVersionId);
        Assert.Contains(detail.Versions, version => version.Id == original);
        Assert.Equal(2, detail.Versions.Count);
        // Wait for the runner to release its operation lock and exercise the normal repeat queue entry point.
        await h.Minutes.QueueMeetingAsync(id);
        Assert.False((await h.Minutes.GetDayAsync(day)).NeedsUpdate);
        Assert.Single(new MeetingMinutesRepository(h.Paths).GetJobs(), job => job.Kind == MinutesJobKind.Day);
        Assert.Equal(2, h.Generator.MeetingRequests);
        Assert.Equal(1, h.Generator.DayRequests);
    }

    [Fact]
    public async Task Editing_source_during_generation_keeps_actual_inflight_status_without_queuing_another_request()
    {
        await using var h = new Host(); var id = h.Seed(RecordingState.Completed); await h.Start();
        h.Generator.FinalHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await h.Minutes.QueueMeetingAsync(id);
        await Until(() => Task.FromResult(h.Generator.MeetingRequests == 1));
        var versionA = Assert.Single(h.Generator.Sources).InputVersion;
        try
        {
            await h.Engine.UpdateTextAsync(h.Store.GetUtterances(id)[0].Id, "在途期间修改为原文B");
            await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Source.InputVersion != versionA);
            await h.Minutes.SetMeetingMetadataAsync(id, "在途期间修改标题", null, null);
            var inflight = await h.Minutes.GetMeetingAsync(id);
            Assert.Equal(MinutesJobState.Generating, inflight.Status);
            Assert.Equal("提取 1/1", inflight.Meeting.ProcessingStage); Assert.True(inflight.NeedsUpdate);
            await h.Minutes.QueueMeetingAsync(id); await h.Minutes.QueueMeetingAsync(id, force: true);
            var jobs = new MeetingMinutesRepository(h.Paths).GetJobs().Where(job => job.Kind == MinutesJobKind.Meeting).ToArray();
            Assert.Single(jobs); Assert.Equal(versionA, jobs[0].InputVersion); Assert.Equal(1, h.Generator.MeetingRequests);
        }
        finally { h.Generator.FinalHold.TrySetResult(); }
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        var savedA = await h.Minutes.GetMeetingAsync(id);
        Assert.Equal(versionA, savedA.CurrentVersion!.InputVersion); Assert.True(savedA.NeedsUpdate);
        await Task.Delay(150); Assert.Equal(1, h.Generator.MeetingRequests);
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion?.InputVersion != versionA);
        Assert.Equal(2, h.Generator.MeetingRequests); Assert.Equal(0, h.Asr.Requests);
    }

    [Fact]
    public async Task First_enabling_automatic_generation_does_not_charge_previously_completed_history()
    {
        await using var h = new Host(); var completed = h.Seed(RecordingState.Completed);
        var unfinished = h.Seed(RecordingState.Transcribing); await h.Start();
        h.Complete(unfinished); h.Minutes.NotifySettingsChanged();
        await Until(async () => (await h.Minutes.GetMeetingAsync(unfinished)).Meeting.IsComplete);
        h.Settings.AutoGenerateMinutes = true; h.Minutes.NotifySettingsChanged(); await Task.Delay(250);
        Assert.Equal(0, h.Generator.MeetingRequests);
        await h.Minutes.QueueMeetingAsync(completed); await Until(() => Task.FromResult(h.Generator.MeetingRequests == 1));
    }

    [Fact]
    public async Task Unknown_file_date_stays_unknown_and_Beijing_midnight_uses_confirmed_start_only()
    {
        await using var h = new Host(); var before = h.Seed(RecordingState.Completed, name: "20261117_录音.wav");
        var after = h.Seed(RecordingState.Completed); var unknown = h.Seed(RecordingState.Completed); await h.Start();
        Assert.NotNull((await h.Minutes.GetMeetingAsync(before)).Meeting.TimeCandidate);
        var initial = await h.Minutes.GetDayAsync(new(2026, 11, 17)); Assert.Empty(initial.Meetings); Assert.Equal(3, initial.UnknownTimeMeetings.Count);
        Assert.Empty(await h.Minutes.GetOverviewMarkedDatesAsync(new(2026, 11, 1)));
        await h.Minutes.SetMeetingMetadataAsync(before, "午夜前", DateTimeOffset.Parse("2026-11-17T15:59:59Z"), null);
        await h.Minutes.SetMeetingMetadataAsync(after, "午夜后", DateTimeOffset.Parse("2026-11-17T16:00:00Z"), null);
        Assert.Equal(before, Assert.Single((await h.Minutes.GetDayAsync(new(2026, 11, 17))).Meetings).Id);
        Assert.Equal(after, Assert.Single((await h.Minutes.GetDayAsync(new(2026, 11, 18))).Meetings).Id);
        Assert.Equal(unknown, Assert.Single((await h.Minutes.GetDayAsync(new(2026, 11, 18))).UnknownTimeMeetings).Id);
        Assert.Equal(new DateOnly[] { new(2026, 11, 17), new(2026, 11, 18) },
            await h.Minutes.GetOverviewMarkedDatesAsync(new(2026, 11, 1)));
        Assert.Empty(await h.Minutes.GetOverviewMarkedDatesAsync(new(2026, 12, 1)));
        Assert.Equal(3000, (await h.Minutes.GetMeetingAsync(before)).Source.DurationMs); Assert.Equal(0, h.Generator.MeetingRequests);
    }

    [Fact]
    public async Task Startup_uses_full_filenames_for_old_and_new_rows_without_regenerating_historical_meetings()
    {
        await using var h = new Host();
        h.Settings.AutoGenerateMinutes = true;
        const string legacyName = "20261117_141426_飞书会议.mp3";
        const string manualName = "20261117_093000_项目讨论.mp3";
        var legacyId = h.Seed(RecordingState.Completed, name: legacyName);
        var manualId = h.Seed(RecordingState.Completed, name: manualName);
        var newId = h.Seed(RecordingState.Completed, name: "2026-11-17_23-59-59_讨论.mp3");
        var manualStart = new DateTimeOffset(2026, 11, 18, 1, 0, 0, TimeSpan.Zero);
        var repository = new MeetingMinutesRepository(h.Paths);
        repository.Initialize();
        repository.SaveMeeting(LegacyMeeting(legacyId, legacyName, null));
        repository.SaveMeeting(LegacyMeeting(manualId, manualName, manualStart));

        await h.Start();
        var legacy = await h.Minutes.GetMeetingAsync(legacyId);
        var detected = new DateTimeOffset(2026, 11, 17, 6, 14, 26, TimeSpan.Zero);
        Assert.Equal(detected, legacy.Meeting.StartUtc);
        Assert.Equal(detected, legacy.Source.StartUtc);
        Assert.Equal(MeetingStartTimeSource.Filename, legacy.Meeting.StartTimeSource);
        Assert.Null(legacy.Meeting.TimeCandidate);
        var manual = (await h.Minutes.GetMeetingAsync(manualId)).Meeting;
        Assert.Equal(manualStart, manual.StartUtc);
        Assert.Equal(MeetingStartTimeSource.Manual, manual.StartTimeSource);
        Assert.Equal(new[] { legacyId, newId }, (await h.Minutes.GetDayAsync(new(2026, 11, 17))).Meetings.Select(m => m.Id));
        Assert.Equal(manualId, Assert.Single((await h.Minutes.GetDayAsync(new(2026, 11, 18))).Meetings).Id);

        await h.Restart();
        Assert.Equal(legacy.Source.InputVersion, (await h.Minutes.GetMeetingAsync(legacyId)).Source.InputVersion);
        Assert.Empty(repository.GetJobs());
        Assert.Equal(0, h.Generator.MeetingRequests);
        Assert.Equal(0, h.Generator.DayRequests);

        static StoredMeeting LegacyMeeting(Guid id, string name, DateTimeOffset? start) => new(id, name, null, start,
            null, MeetingTime.FilenameCandidate(name),
            new(id, name, start, null, 3000, "Asia/Shanghai", true, "全部转写完成", "legacy", []),
            RecordingState.Completed, AutoEligible: false);
    }

    [Fact]
    public async Task A_full_edited_name_can_supply_start_and_manual_override_or_clear_sticks()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start();
        Assert.Null((await h.Minutes.GetMeetingAsync(id)).Meeting.StartUtc);

        await h.Minutes.SetMeetingMetadataAsync(id, "项目 2026年11月17日 14时14分", null, null);
        var named = (await h.Minutes.GetMeetingAsync(id)).Meeting;
        Assert.Equal(new DateTimeOffset(2026, 11, 17, 6, 14, 0, TimeSpan.Zero), named.StartUtc);
        Assert.Equal(MeetingStartTimeSource.Filename, named.StartTimeSource);

        await h.Minutes.SetMeetingMetadataAsync(id, "项目 20261117_151500", named.StartUtc, null);
        var renamed = (await h.Minutes.GetMeetingAsync(id)).Meeting;
        Assert.Equal(new DateTimeOffset(2026, 11, 17, 7, 15, 0, TimeSpan.Zero), renamed.StartUtc);
        Assert.Equal(MeetingStartTimeSource.Filename, renamed.StartTimeSource);

        var manualStart = new DateTimeOffset(2026, 11, 17, 8, 16, 0, TimeSpan.Zero);
        await h.Minutes.SetMeetingMetadataAsync(id, "项目 20261117_151500", manualStart, null);
        await h.Restart();
        var manual = (await h.Minutes.GetMeetingAsync(id)).Meeting;
        Assert.Equal(manualStart, manual.StartUtc);
        Assert.Equal(MeetingStartTimeSource.Manual, manual.StartTimeSource);

        await h.Minutes.SetMeetingMetadataAsync(id, "项目 20261117_151500", null, null);
        await h.Restart();
        var cleared = (await h.Minutes.GetMeetingAsync(id)).Meeting;
        Assert.Null(cleared.StartUtc);
        Assert.Equal(MeetingStartTimeSource.Manual, cleared.StartTimeSource);
        Assert.Equal(id, Assert.Single((await h.Minutes.GetDayAsync(new(2026, 11, 17))).UnknownTimeMeetings).Id);
        Assert.Equal(0, h.Generator.MeetingRequests);
        Assert.Equal(0, h.Generator.DayRequests);
    }

    [Fact]
    public async Task Partial_transcript_requires_explicit_permission_and_remains_labelled_partial()
    {
        await using var h = new Host(); var id = h.Seed(RecordingState.Partial, threeChunks: true); await h.Start();
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Minutes.QueueMeetingAsync(id));
        await h.Minutes.QueueMeetingAsync(id, allowPartial: true);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        var detail = await h.Minutes.GetMeetingAsync(id); Assert.False(detail.Source.IsComplete);
        Assert.True(detail.CurrentVersion!.IsPartial); Assert.Contains("部分", detail.Meeting.CoverageMessage);
    }

    [Fact]
    public async Task Local_transcript_edit_marks_current_stale_and_regeneration_uses_updated_content()
    {
        await using var h = new Host(); var id = h.Seed(RecordingState.Completed); await h.Start();
        await h.Minutes.QueueMeetingAsync(id); await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        var original = await h.Minutes.GetMeetingAsync(id); var originalId = original.CurrentVersion!.Id;
        var line = h.Store.GetUtterances(id)[0]; h.Store.UpdateUtteranceText(line.Id, "本地修订后的全部内容");
        h.Minutes.NotifySettingsChanged(); await Until(async () => (await h.Minutes.GetMeetingAsync(id)).NeedsUpdate);
        await h.Minutes.QueueMeetingAsync(id); await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion?.Id != originalId);
        var adopted = await h.Minutes.GetMeetingAsync(id); Assert.False(adopted.NeedsUpdate); Assert.Equal(2, adopted.Versions.Count);
        Assert.Contains("本地修订", adopted.CurrentVersion!.Artifact.PlainText); Assert.Empty(h.Store.GetAttempts());
        await h.Minutes.UseMinutesVersionAsync(id, originalId);
        var restored = await h.Minutes.GetMeetingAsync(id);
        Assert.Equal(originalId, restored.CurrentVersion!.Id); Assert.True(restored.NeedsUpdate);
    }

    [Fact]
    public async Task Manual_edits_and_confirmation_survive_regeneration_and_reopen()
    {
        await using var h = new Host(); var id = h.Seed(RecordingState.Completed); await h.Start();
        await h.Minutes.QueueMeetingAsync(id); await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        var detail = await h.Minutes.GetMeetingAsync(id); var question = Assert.Single(detail.Questions);
        await h.Minutes.SetQuestionConfirmedAsync(question.Id, true);
        var data = System.Text.Json.Nodes.JsonNode.Parse(detail.CurrentVersion!.Artifact.DataJson)!;
        data["lead"] = "人工保留的说明";
        await h.Minutes.SaveMinutesEditAsync(id, data.ToJsonString(), 0, detail.CurrentVersion.Id);
        var editedId = (await h.Minutes.GetMeetingAsync(id)).CurrentVersion!.Id;
        var line = h.Store.GetUtterances(id)[0]; h.Store.UpdateUtteranceText(line.Id, "新的原文版本"); h.Minutes.NotifySettingsChanged();
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).NeedsUpdate);
        await h.Minutes.QueueMeetingAsync(id); await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion?.Id != editedId);
        await h.Restart(); var reopened = await h.Minutes.GetMeetingAsync(id);
        Assert.False(reopened.CurrentVersion!.IsManualEdit); Assert.Null(reopened.Meeting.CandidateVersionId);
        await h.Minutes.UseMinutesVersionAsync(id, editedId);
        var restored = await h.Minutes.GetMeetingAsync(id);
        Assert.Equal(editedId, restored.CurrentVersion!.Id); Assert.True(restored.CurrentVersion.IsManualEdit);
        Assert.Contains("人工保留", restored.CurrentVersion.Artifact.PlainText); Assert.True(Assert.Single(restored.Questions).Confirmed);
        Assert.Equal(3, reopened.Versions.Count); Assert.Equal(2, h.Generator.MeetingRequests);
    }

    [Fact]
    public async Task Daily_digest_is_cached_on_reads_and_regenerates_only_when_displayed_version_changes()
    {
        await using var h = new Host(); var id = h.Seed(RecordingState.Completed); await h.Start(); var day = new DateOnly(2026, 11, 17);
        await h.Minutes.SetMeetingMetadataAsync(id, "讨论", DateTimeOffset.Parse("2026-11-17T01:00:00Z"), null);
        await h.Minutes.QueueMeetingAsync(id); await Until(async () => (await h.Minutes.GetDayAsync(day)).Highlights.Count == 1);
        for (var i = 0; i < 5; i++) await h.Minutes.GetDayAsync(day);
        Assert.Equal(1, h.Generator.DayRequests);
        var detail = await h.Minutes.GetMeetingAsync(id); var data = System.Text.Json.Nodes.JsonNode.Parse(detail.CurrentVersion!.Artifact.DataJson)!;
        data["lead"] = "人工改后的日总结来源";
        await h.Minutes.SaveMinutesEditAsync(id, data.ToJsonString(), detail.CurrentVersion.EditRevision, detail.CurrentVersion.Id);
        await Until(() => Task.FromResult(h.Generator.DayRequests == 2));
        await Until(async () => !(await h.Minutes.GetDayAsync(day)).NeedsUpdate);
        var manualInput = h.Generator.DayInputs.Last().Single();
        Assert.Contains("人工改后的", manualInput.Summary); Assert.True(manualInput.IsManualEdit);
        Assert.Contains("人工改后的", manualInput.CurrentBody); Assert.Empty(manualInput.Auxiliary.Highlights);
        Assert.Empty(manualInput.Auxiliary.Questions);
        Assert.Single((await h.Minutes.GetMeetingAsync(id)).Questions); // Local confirmation history remains independent.
        Assert.Equal(id, Assert.Single((await h.Minutes.GetDayAsync(day)).Highlights).MeetingIds.Single());
    }

    [Fact]
    public async Task Hourly_day_digest_survives_restart_and_combines_changes_without_a_page()
    {
        var clock = new DigestClock(DateTimeOffset.Parse("2026-11-17T02:12:00Z"));
        await using var h = new Host { Clock = clock, DayInterval = TimeSpan.FromHours(1) };
        var first = h.Seed(RecordingState.Completed, name: "20261117_100000_first.wav");
        var second = h.Seed(RecordingState.Completed, name: "20261117_103000_second.wav");
        var day = new DateOnly(2026, 11, 17);
        await h.Start();
        Assert.Equal(day, Assert.Single(await h.Minutes.GetOverviewMarkedDatesAsync(day)));
        await h.Minutes.QueueMeetingAsync(first);
        await Until(async () => (await h.Minutes.GetMeetingAsync(first)).CurrentVersion is not null);
        await Until(async () => (await h.Minutes.GetDayAsync(day)).IsUpdatePending);

        clock.Advance(TimeSpan.FromMinutes(24));
        await h.Minutes.QueueMeetingAsync(second);
        await Until(async () => (await h.Minutes.GetMeetingAsync(second)).CurrentVersion is not null);
        await h.Restart();
        Assert.Equal(0, Volatile.Read(ref h.Generator.DayRequests));
        clock.Advance(TimeSpan.FromMinutes(24));
        h.Minutes.NotifySettingsChanged();
        await Until(() => Task.FromResult(Volatile.Read(ref h.Generator.DayRequests) == 1));
        var combined = Assert.Single(h.Generator.DayInputs);
        Assert.Equal(new[] { first, second }, combined.Select(meeting => meeting.MeetingId));
        var repository = new MeetingMinutesRepository(h.Paths);
        await Until(() => Task.FromResult(repository.GetJobs().Any(job => job.Kind == MinutesJobKind.Day && job.State == MinutesJobState.Completed)));
        Assert.Equal(clock.GetUtcNow(), (await h.Minutes.GetDayAsync(day)).HighlightsUpdatedAt);

        var detail = await h.Minutes.GetMeetingAsync(second);
        var edit = JsonNode.Parse(detail.CurrentVersion!.Artifact.DataJson)!;
        edit["lead"] = "本小时新增的已采纳会议内容";
        await h.Minutes.SaveMinutesEditAsync(second, edit.ToJsonString(), detail.CurrentVersion.EditRevision, detail.CurrentVersion.Id);
        var waiting = await h.Minutes.GetDayAsync(day);
        Assert.True(waiting.IsUpdatePending);
        Assert.Equal(2, Assert.Single(waiting.Highlights).MeetingIds.Count);
        Assert.Equal(1, Volatile.Read(ref h.Generator.DayRequests));
        clock.Advance(TimeSpan.FromHours(1));
        h.Minutes.NotifySettingsChanged();
        await Until(async () => !(await h.Minutes.GetDayAsync(day)).NeedsUpdate);
        Assert.Equal(2, Volatile.Read(ref h.Generator.DayRequests));

        clock.Advance(TimeSpan.FromHours(1));
        await h.Restart();
        Assert.False((await h.Minutes.GetDayAsync(day)).IsUpdatePending);
        Assert.Equal(2, Volatile.Read(ref h.Generator.DayRequests));
        await h.Engine.DeleteRecordingsAsync([first], recycleImportedAudio: false);
        var afterRemoval = await h.Minutes.GetDayAsync(day);
        Assert.Single(afterRemoval.Meetings);
        Assert.Empty(afterRemoval.Highlights);
        Assert.Equal(2, Volatile.Read(ref h.Generator.DayRequests));
    }

    [Fact]
    public async Task Existing_day_digest_is_rekeyed_from_frozen_content_without_new_generation()
    {
        var clock = new DigestClock(DateTimeOffset.Parse("2026-11-17T02:12:00Z"));
        await using var h = new Host { Clock = clock };
        var id = h.Seed(RecordingState.Completed, name: "20261117_100000_fixture.wav");
        var day = new DateOnly(2026, 11, 17);
        await h.Start();
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetDayAsync(day)).Highlights.Count == 1);
        var digest = Assert.Single((await h.Minutes.GetDayAsync(day)).Highlights);
        await h.Minutes.DisposeAsync();
        using (var connection = SqliteDatabase.Open(h.Paths.MeetingsDatabasePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                UPDATE jobs SET payload=json_remove(json_set(payload,'$.InputVersion','legacy'), '$.DayFingerprintVersion') WHERE kind=1;
                UPDATE day_versions SET payload=json_remove(json_set(payload,'$.InputVersion','legacy'), '$.SourceExclusionVersions');
                UPDATE days SET payload=json_remove(json_set(payload,'$.InputVersion','legacy'), '$.SourceExclusionVersions');
                """;
            command.ExecuteNonQuery();
        }
        await h.Start();
        var repository = new MeetingMinutesRepository(h.Paths);
        var migrated = Assert.Single(repository.GetJobs(), job => job.Kind == MinutesJobKind.Day);
        Assert.NotEqual("legacy", migrated.InputVersion);
        Assert.Equal(migrated.InputVersion, repository.GetDay("Asia/Shanghai|2026-11-17")!.InputVersion);
        var reopened = await h.Minutes.GetDayAsync(day);
        Assert.Equal(digest.Text, Assert.Single(reopened.Highlights).Text);
        Assert.False(reopened.NeedsUpdate);
        Assert.False(reopened.IsUpdatePending);
        Assert.Equal(1, Volatile.Read(ref h.Generator.DayRequests));
    }

    [Fact]
    public async Task Explicit_day_reorganization_requests_a_fresh_digest_and_keeps_the_previous_one_until_success()
    {
        await using var h = new Host(); var id = h.Seed(RecordingState.Completed); await h.Start();
        var day = new DateOnly(2026, 11, 17);
        await h.Minutes.SetMeetingMetadataAsync(id, "讨论", DateTimeOffset.Parse("2026-11-17T01:00:00Z"), null);
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetDayAsync(day)).Highlights.Count == 1);
        var previous = Assert.Single((await h.Minutes.GetDayAsync(day)).Highlights);
        var repository = new MeetingMinutesRepository(h.Paths);
        var first = Assert.Single(repository.GetJobs(), job => job.Kind == MinutesJobKind.Day);

        h.Generator.DayHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await h.Minutes.RetryDayAsync(day);
            await Until(() => Task.FromResult(h.Generator.DayRequests == 2));
            await Task.WhenAll(h.Minutes.RetryDayAsync(day), h.Minutes.RetryDayAsync(day));
            var pending = await h.Minutes.GetDayAsync(day);
            Assert.Equal(MinutesJobState.Generating, pending.Status);
            Assert.Equal(previous.Text, Assert.Single(pending.Highlights).Text);
            var jobs = repository.GetJobs().Where(job => job.Kind == MinutesJobKind.Day).ToArray();
            Assert.Equal(2, jobs.Length);
            Assert.Equal(first.InputVersion, jobs[1].InputVersion);
            Assert.NotEqual(first.Id, jobs[1].Id);
        }
        finally { h.Generator.DayHold.TrySetResult(); }
        await Until(async () => (await h.Minutes.GetDayAsync(day)).Status == MinutesJobState.Completed);
        Assert.Equal(2, h.Generator.DayRequests);
        Assert.Equal(0, h.Asr.Requests);
    }

    [Fact]
    public async Task Failed_day_reorganization_preserves_the_previous_digest_and_retries_the_failed_job()
    {
        await using var h = new Host(); var id = h.Seed(RecordingState.Completed); await h.Start();
        var day = new DateOnly(2026, 11, 17);
        await h.Minutes.SetMeetingMetadataAsync(id, "讨论", DateTimeOffset.Parse("2026-11-17T01:00:00Z"), null);
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetDayAsync(day)).Highlights.Count == 1);
        var previous = Assert.Single((await h.Minutes.GetDayAsync(day)).Highlights);
        h.Generator.FailNextDay = true;
        await h.Minutes.RetryDayAsync(day);
        await Until(async () => (await h.Minutes.GetDayAsync(day)).Status == MinutesJobState.Failed);
        Assert.Equal(previous.Text, Assert.Single((await h.Minutes.GetDayAsync(day)).Highlights).Text);

        await h.Minutes.RetryDayAsync(day);
        await Until(async () => (await h.Minutes.GetDayAsync(day)).Status == MinutesJobState.Completed);
        Assert.Equal(3, h.Generator.DayRequests);
        Assert.Equal(2, new MeetingMinutesRepository(h.Paths).GetJobs().Count(job => job.Kind == MinutesJobKind.Day));
    }

    [Fact]
    public async Task Upgrade_preserves_the_v5_day_and_archive_and_projects_the_historical_draft_flag()
    {
        await using var h = new Host();
        h.Generator.TemplateVersion = MinutesGenerator.SegmentedFactsTemplateVersion;
        h.Generator.CreateArtifact = source =>
        {
            var data = MinutesTemplateTests.EmptyData();
            data["topics"] = new JsonArray(new JsonObject { ["title"] = MinutesPresentation.UnmergedTopic, ["groups"] = new JsonArray() });
            return ApprovedMinutesTemplate.Rebuild(data.ToJsonString(), source, new("仪表评审", "局部分段记录", [], []));
        };
        var id = h.Seed(RecordingState.Completed, name: "20261117_090000_评审.wav");
        var day = new DateOnly(2026, 11, 17);
        await h.Start();
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetDayAsync(day)).Highlights.Count == 1);
        var before = await h.Minutes.GetMeetingAsync(id);
        Assert.True(before.Meeting.IsProvisionalMinutes);
        var versionId = before.CurrentVersion!.Id;
        var archive = Path.Combine(MinutesArchive.GetDirectory(h.Settings.OutputDirectory, before.Meeting.RecordingName, id), "会议纪要.txt");
        await h.Minutes.DisposeAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        await File.WriteAllTextAsync(archive, "0.8 归档原件");

        h.Generator.TemplateVersion = MinutesGenerator.SpeakerCodeTemplateVersion;
        await h.Start(archiveMinutes: true);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveDirectory is not null);
        var after = await h.Minutes.GetMeetingAsync(id);
        var brief = Assert.Single(await h.Minutes.GetMeetingSummariesAsync());
        var digest = await h.Minutes.GetDayAsync(day);

        Assert.Equal(versionId, after.CurrentVersion!.Id);
        Assert.Equal(Path.GetDirectoryName(archive), after.Meeting.ArchiveDirectory);
        Assert.True(after.CurrentVersion.Artifact.IsProvisional);
        Assert.True(brief.IsProvisionalMinutes);
        Assert.False(brief.NeedsUpdate);
        Assert.False(digest.NeedsUpdate);
        Assert.Equal("【分段纪要待核对】局部分段记录", Assert.Single(digest.Highlights).Text);
        Assert.Equal("0.8 归档原件", await File.ReadAllTextAsync(archive));
        Assert.False(new MeetingMinutesRepository(h.Paths).GetVersion(versionId)!.Artifact.IsProvisional);
        Assert.Equal(1, h.Generator.MeetingRequests);
        Assert.Equal(1, h.Generator.DayRequests);
        Assert.Equal(0, h.Asr.Requests);
    }

    [Fact]
    public async Task Captured_minutes_use_the_configured_weekly_archive_and_follow_metadata_changes()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        var start = DateTimeOffset.Parse("2026-11-22T16:15:00Z");
        var captureRoot = Path.Combine(h.Paths.DataRoot, "capture-folder");
        var capture = new CaptureMetadata(captureRoot, "座舱方案评审", start, start.AddSeconds(3), false);
        h.Store.SaveRecording(h.Store.GetRecording(id) with { Capture = capture });
        await h.Start(archiveMinutes: true);
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveDirectory is not null);

        var root = capture.ResultsDirectory;
        var original = Path.Combine(root, "2026-11-23至2026-11-29", "2026-11-23 星期一", "00-15 座舱方案评审", "会议纪要.html");
        var detail = await h.Minutes.GetMeetingAsync(id);
        Assert.Equal(root, detail.Meeting.ArchiveDirectory);
        Assert.True(File.Exists(original));
        Assert.Equal("2026-11-23_座舱方案评审_会议纪要", h.Minutes.GetMinutesExportFileStem(detail, detail.CurrentVersion!));
        Assert.False(Directory.Exists(h.Settings.OutputDirectory) &&
            Directory.EnumerateFiles(h.Settings.OutputDirectory, "*.html", SearchOption.AllDirectories).Any());

        await h.Minutes.DisposeAsync();
        await h.Start(archiveMinutes: true);
        var movedStart = start.AddDays(-7).AddHours(1);
        await h.Minutes.SetMeetingMetadataAsync(id, "座舱接口评审", movedStart, movedStart.AddMinutes(60));

        var moved = Path.Combine(root, "2026-11-16至2026-11-22", "2026-11-16 星期一", "01-15 座舱接口评审", "会议纪要.html");
        Assert.False(File.Exists(original));
        Assert.True(File.Exists(moved));
        Assert.Single(Directory.GetFiles(root, "会议纪要.html", SearchOption.AllDirectories));
        Assert.Equal(1, h.Generator.MeetingRequests);
    }

    [Theory]
    [InlineData("20261126_评审.wav", "2026-11-26", "2026-11-23至2026-11-29")]
    [InlineData("20261126_000000_评审.wav", "2026-11-26 00-00", "2026-11-23至2026-11-29")]
    [InlineData("评审.wav", "日期未知", "日期未知")]
    [InlineData("20261126至20261127_评审.wav", "日期未知", "日期未知")]
    public async Task Minutes_archive_and_manual_export_share_the_start_time_precision(string filename, string stamp, string week)
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: filename);
        await h.Start(archiveMinutes: true);
        var initial = await h.Minutes.GetMeetingAsync(id);
        await h.Minutes.SetMeetingMetadataAsync(id, "接口评审", initial.Meeting.StartUtc, null);
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveTargetPath is not null);
        var detail = await h.Minutes.GetMeetingAsync(id);

        var stem = (stamp == "日期未知" ? "" : "2026-11-26_") + "接口评审_会议纪要";
        var folder = stamp == "日期未知" ? Path.Combine(h.Settings.OutputDirectory, week, "日期未知 接口评审")
            : Path.Combine(h.Settings.OutputDirectory, week, "2026-11-26 星期四",
                (stamp.Length == 10 ? "时间未知" : "00-00") + " 接口评审");
        Assert.Equal(stem, h.Minutes.GetMinutesExportFileStem(detail, detail.CurrentVersion!));
        Assert.Equal(Path.Combine(folder, "会议纪要.html"), detail.Meeting.ArchiveTargetPath);
        await h.Engine.RefreshExportsAsync(id);
        Assert.Equal(folder, Path.GetDirectoryName(TranscriptFile(h)));
    }

    [Fact]
    public async Task Archive_restart_rechecks_every_batch_without_rewriting_manual_edits_or_reissuing_generation()
    {
        await using var h = new Host();
        var ids = Enumerable.Range(0, 10)
            .Select(i => h.Seed(RecordingState.Completed, name: $"20261126_10{i:00}00_会议{i}.wav")).ToArray();
        await h.Start(archiveMinutes: true, backfillTitles: false);
        foreach (var id in ids)
        {
            await h.Minutes.QueueMeetingAsync(id);
            await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveTargetPath is not null);
        }
        var paths = (await h.Minutes.GetMeetingSummariesAsync()).ToDictionary(m => m.Id, m => m.ArchiveTargetPath!);
        Assert.Equal(ids.Length, paths.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        await h.Minutes.DisposeAsync();
        var edited = paths[ids.Max()];
        File.AppendAllText(edited, "人工备注");
        var bytes = paths.ToDictionary(pair => pair.Key, pair => File.ReadAllBytes(pair.Value));

        h.Generator.TemplateVersion = MinutesGenerator.SpeakerCodeTemplateVersion;
        await h.Start(archiveMinutes: true, backfillTitles: false);
        await Until(async () => (await h.Minutes.GetMeetingSummariesAsync()).Count(m => m.ArchiveTargetPath is not null) == ids.Length);
        foreach (var row in await h.Minutes.GetMeetingSummariesAsync())
        {
            Assert.Equal(paths[row.Id], row.ArchiveTargetPath);
            Assert.Equal(bytes[row.Id], File.ReadAllBytes(paths[row.Id]));
        }
        Assert.Equal(ids.Length, h.Generator.MeetingRequests);
    }

    [Fact]
    public async Task Minutes_archive_retains_one_path_when_the_end_time_supplies_a_new_duration()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "20261126_112100_评审.wav");
        h.Store.SaveRecording(h.Store.GetRecording(id) with { DurationMs = 0 });
        await h.Start(archiveMinutes: true);
        var start = (await h.Minutes.GetMeetingAsync(id)).Meeting.StartUtc!.Value;
        await h.Minutes.SetMeetingMetadataAsync(id, "接口评审", start, null);
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveTargetPath is not null);
        var before = (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveTargetPath!;
        Assert.Equal("会议纪要.html", Path.GetFileName(before));

        await h.Minutes.SetMeetingMetadataAsync(id, "接口评审", start, start.AddMinutes(26).AddSeconds(44));
        var detail = await h.Minutes.GetMeetingAsync(id);
        Assert.Equal(before, detail.Meeting.ArchiveTargetPath);
        Assert.Equal(start.AddMinutes(26).AddSeconds(44), detail.Meeting.EndUtc);
        Assert.True(File.Exists(before));
        Assert.Equal("2026-11-26_接口评审_会议纪要", h.Minutes.GetMinutesExportFileStem(detail, detail.CurrentVersion!));

        h.Store.SaveRecording(h.Store.GetRecording(id) with { DurationMs = 45_000 });
        h.Minutes.NotifySettingsChanged();
        // Duration becomes visible on the source scan before the archive finishes reconciliation.
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Meeting is { DurationMs: 45_000, ArchiveTargetPath: not null });
        Assert.Equal(before, (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveTargetPath);
        Assert.Single(Directory.GetFiles(h.Settings.OutputDirectory, "会议纪要.html", SearchOption.AllDirectories));
        Assert.Equal(1, h.Generator.MeetingRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_copies_matching_weekly_minutes_from_the_previous_filename_format(bool olderTemplate)
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "20261126_112100_评审.wav");
        await h.Start();
        var start = (await h.Minutes.GetMeetingAsync(id)).Meeting.StartUtc;
        await h.Minutes.SetMeetingMetadataAsync(id, "芯片选型", start, null);
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        var version = (await h.Minutes.GetMeetingAsync(id)).CurrentVersion!;
        await h.Minutes.DisposeAsync();

        var root = Path.Combine(h.Settings.OutputDirectory, "会议纪要");
        const string week = "2026-11-23至2026-11-29";
        var html = Path.Combine(root, "HTML", week, "2026-11-26_芯片选型.html");
        var text = Path.Combine(root, "TXT", week, "2026-11-26_芯片选型.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(html)!);
        Directory.CreateDirectory(Path.GetDirectoryName(text)!);
        await File.WriteAllTextAsync(html, version.Artifact.Html);
        await File.WriteAllTextAsync(text, ApprovedMinutesTemplate.CurrentPlainText(version.Artifact));
        var htmlBytes = await File.ReadAllBytesAsync(html);
        var textBytes = await File.ReadAllBytesAsync(text);
        if (olderTemplate) h.Generator.TemplateVersion = "fixture-template-v2";

        await h.Start(archiveMinutes: true);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveTargetPath is not null);
        var migrated = await h.Minutes.GetMeetingAsync(id);
        var newHtml = Path.Combine(h.Settings.OutputDirectory, week, "2026-11-26 星期四", "11-21 芯片选型", "会议纪要.html");
        Assert.Equal(newHtml, migrated.Meeting.ArchiveTargetPath);
        Assert.Equal(version.Id, migrated.CurrentVersion!.Id);
        Assert.Equal(htmlBytes, await File.ReadAllBytesAsync(newHtml));
        Assert.False(File.Exists(Path.ChangeExtension(newHtml, ".txt")));
        Assert.Equal(htmlBytes, await File.ReadAllBytesAsync(html));
        Assert.Equal(textBytes, await File.ReadAllBytesAsync(text));
        Assert.Equal(1, h.Generator.MeetingRequests);
    }

    [Fact]
    public async Task Startup_keeps_a_legacy_archive_for_an_older_template_without_creating_a_duplicate()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "20261117_090000_评审.wav");
        await h.Start();
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        var meeting = await h.Minutes.GetMeetingAsync(id);
        await h.Minutes.DisposeAsync();

        var legacy = MinutesArchive.GetDirectory(h.Settings.OutputDirectory, meeting.Meeting.RecordingName, id);
        Directory.CreateDirectory(legacy);
        await File.WriteAllTextAsync(Path.Combine(legacy, "会议纪要.txt"), "历史归档");
        h.Generator.TemplateVersion = "fixture-template-v2";
        await h.Start(archiveMinutes: true);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveDirectory is not null);

        Assert.Equal(legacy, (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveDirectory);
        Assert.False(Directory.Exists(Path.Combine(h.Settings.OutputDirectory, "会议纪要", "TXT")));
        Assert.Equal(1, h.Generator.MeetingRequests);
    }

    [Fact]
    public async Task Uncertain_generation_does_not_auto_retry_and_manual_retry_reuses_saved_extraction()
    {
        await using var h = new Host(); h.Generator.FailFinalOnce = true; var id = h.Seed(RecordingState.Completed); await h.Start();
        await h.Minutes.QueueMeetingAsync(id); await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Status == MinutesJobState.Uncertain);
        var firstAttempt = (await h.Minutes.GetMeetingAsync(id)).Meeting.ProcessingAttempt;
        Assert.NotNull(firstAttempt);
        await h.Restart(); await Task.Delay(200);
        Assert.Equal(1, h.Generator.MeetingRequests); Assert.Equal(1, h.Generator.ExtractRequests);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Minutes.QueueMeetingAsync(id, force: true));
        await h.Minutes.RetryMeetingAsync(id); await Until(async () => (await h.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        Assert.NotEqual(firstAttempt, (await h.Minutes.GetMeetingAsync(id)).Meeting.ProcessingAttempt);
        Assert.Equal(2, h.Generator.MeetingRequests); Assert.Equal(1, h.Generator.ExtractRequests);
        Assert.Equal(0, h.Asr.Requests);
    }

    [Fact]
    public async Task Re_adopting_historical_version_restores_matching_day_digest_without_another_request()
    {
        await using var h = new Host(); var id = h.Seed(RecordingState.Completed); await h.Start(); var day = new DateOnly(2026, 11, 17);
        await h.Minutes.SetMeetingMetadataAsync(id, "讨论", DateTimeOffset.Parse("2026-11-17T01:00:00Z"), null);
        await h.Minutes.QueueMeetingAsync(id); await Until(async () => (await h.Minutes.GetDayAsync(day)).Highlights.Count == 1);
        var first = (await h.Minutes.GetMeetingAsync(id)).CurrentVersion!;
        var firstDigest = Assert.Single((await h.Minutes.GetDayAsync(day)).Highlights).Text;
        var edited = System.Text.Json.Nodes.JsonNode.Parse(first.Artifact.DataJson)!; edited["lead"] = "人工版本B的日摘要";
        await h.Minutes.SaveMinutesEditAsync(id, edited.ToJsonString(), first.EditRevision, first.Id);
        await Until(() => Task.FromResult(h.Generator.DayRequests == 2));
        await Until(async () => !(await h.Minutes.GetDayAsync(day)).NeedsUpdate);
        Assert.Contains("人工版本B", Assert.Single((await h.Minutes.GetDayAsync(day)).Highlights).Text);
        await h.Minutes.UseMinutesVersionAsync(id, first.Id);
        var restored = await h.Minutes.GetDayAsync(day);
        Assert.False(restored.NeedsUpdate); Assert.Equal(firstDigest, Assert.Single(restored.Highlights).Text);
        await h.Restart();
        Assert.Equal(firstDigest, Assert.Single((await h.Minutes.GetDayAsync(day)).Highlights).Text);
        Assert.Equal(2, h.Generator.DayRequests);
    }

    [Fact]
    public async Task Late_day_response_is_cached_but_cannot_replace_the_restored_current_day_version()
    {
        await using var h = new Host(); var id = h.Seed(RecordingState.Completed); await h.Start(); var day = new DateOnly(2026, 11, 17);
        await h.Minutes.SetMeetingMetadataAsync(id, "讨论", DateTimeOffset.Parse("2026-11-17T01:00:00Z"), null);
        await h.Minutes.QueueMeetingAsync(id); await Until(async () => (await h.Minutes.GetDayAsync(day)).Highlights.Count == 1);
        var first = (await h.Minutes.GetMeetingAsync(id)).CurrentVersion!;
        var firstDigest = Assert.Single((await h.Minutes.GetDayAsync(day)).Highlights).Text;
        h.Generator.DayHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var edited = System.Text.Json.Nodes.JsonNode.Parse(first.Artifact.DataJson)!; edited["lead"] = "正在生成的版本B";
        await h.Minutes.SaveMinutesEditAsync(id, edited.ToJsonString(), first.EditRevision, first.Id);
        await Until(() => Task.FromResult(h.Generator.DayRequests == 2));
        try { await h.Minutes.UseMinutesVersionAsync(id, first.Id); }
        finally { h.Generator.DayHold.TrySetResult(); }
        await Until(() => Task.FromResult(new MeetingMinutesRepository(h.Paths).GetJobs().Count(j => j.Kind == MinutesJobKind.Day && j.State == MinutesJobState.Completed) == 2));
        Assert.Equal(firstDigest, Assert.Single((await h.Minutes.GetDayAsync(day)).Highlights).Text);
        Assert.Equal(firstDigest, Assert.Single(new MeetingMinutesRepository(h.Paths).GetDay("Asia/Shanghai|2026-11-17")!.Digest.Highlights).Text);
        Assert.Equal(2, h.Generator.DayRequests);
    }

    [Fact]
    public async Task Idle_unchanged_sources_do_not_emit_repeated_refresh_notifications()
    {
        await using var h = new Host(); h.Seed(RecordingState.Completed); await h.Start();
        await Task.Delay(150); var refreshes = 0;
        h.Minutes.Changed += (_, _) => Interlocked.Increment(ref refreshes);
        await Task.Delay(2300); Assert.Equal(0, refreshes);
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline) { if (await condition()) return; await Task.Delay(30); }
        Assert.Fail("会议协调器未在10秒内达到预期状态");
    }

    [Fact]
    public async Task Saved_speaker_codes_follow_a_confirmed_assignment_in_the_view_day_and_archive_without_requests()
    {
        await using var h = new Host();
        h.Generator.TemplateVersion = MinutesGenerator.SpeakerCodeTemplateVersion;
        h.Generator.CreateArtifact = source =>
        {
            var artifact = MinutesTestData.Artifact(source);
            var data = ApprovedMinutesTemplate.ParseData(artifact.DataJson);
            data["lead"] = "S01确认交付";
            data["quotes"] = new JsonArray(new JsonObject { ["text"] = "首段", ["speaker"] = "S01", ["why"] = "S01说明" });
            var question = new EvidencePoint("question", "S01补充材料", [source.Lines[0].Id]);
            return ApprovedMinutesTemplate.Rebuild(data.ToJsonString(), source, artifact.Auxiliary with { Questions = [question] });
        };
        var meetingId = h.Seed(RecordingState.Completed, name: "20261118_085641_评审.wav");
        var day = new DateOnly(2026, 11, 18);
        await h.Start(archiveMinutes: true);
        await h.Minutes.QueueMeetingAsync(meetingId);
        await Until(async () => (await h.Minutes.GetDayAsync(day)).Highlights.Count > 0);
        var before = await h.Minutes.GetMeetingAsync(meetingId);
        var savedVersion = before.CurrentVersion!.Id;
        var questionId = Assert.Single(before.Questions).Id;
        await h.Minutes.SetQuestionConfirmedAsync(questionId, true);
        var person = new PersonProfile(Guid.NewGuid(), "林工", 0, null);
        h.Voice.People = [person];
        h.Store.AssignUtterancePerson(h.Store.GetUtterances(meetingId).Select(line => line.Id), person.Id, true);
        h.Minutes.NotifySettingsChanged();
        await Until(async () => (await h.Minutes.GetMeetingAsync(meetingId)).CurrentVersion!.Artifact.PlainText.Contains("林工确认交付"));

        var after = await h.Minutes.GetMeetingAsync(meetingId);
        var displayed = after.CurrentVersion!;
        // Observe the automatic export as a reader. Allow the coordinator's atomic rename
        // and retry transient Windows sharing/lock violations within the existing deadline.
        bool ArchiveMatchesDisplay()
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(h.Settings.OutputDirectory, "会议纪要.html", SearchOption.AllDirectories))
                {
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    if (reader.ReadToEnd() == displayed.Artifact.Html) return true;
                }
                return false;
            }
            catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException ||
                                            (error.HResult & 0xffff) is 32 or 33)
            {
                return false;
            }
        }
        await Until(() => Task.FromResult(ArchiveMatchesDisplay()));
        Assert.Contains("林工确认交付", ApprovedMinutesTemplate.CurrentPlainText(displayed.Artifact));
        Assert.DoesNotContain("S01确认交付", ApprovedMinutesTemplate.CurrentPlainText(displayed.Artifact));
        Assert.Equal(savedVersion, displayed.Id);
        Assert.Contains("S01确认交付", new MeetingMinutesRepository(h.Paths).GetVersion(savedVersion)!.Artifact.PlainText);
        Assert.Contains("林工确认交付", Assert.Single((await h.Minutes.GetDayAsync(day)).Highlights).Text);
        var point = Assert.Single(after.Questions);
        Assert.Equal("林工补充材料", point.Text);
        Assert.Equal(questionId, point.Id);
        Assert.True(point.Confirmed);
        var body = ApprovedMinutesTemplate.ParseData(displayed.Artifact.DataJson);
        Assert.Equal("首段", body["quotes"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("林工", body["quotes"]![0]!["speaker"]!.GetValue<string>());
        Assert.Equal(1, h.Generator.MeetingRequests);
        Assert.Equal(1, h.Generator.DayRequests);
        Assert.Equal(0, h.Asr.Requests);

        body["lead"] = "手工编辑保留接口标识 S01";
        await h.Minutes.SaveMinutesEditAsync(meetingId, body.ToJsonString(), displayed.EditRevision, savedVersion);
        var editedDetail = await h.Minutes.GetMeetingAsync(meetingId);
        var edited = editedDetail.CurrentVersion!;
        Assert.True(edited.IsManualEdit);
        Assert.Contains("手工编辑保留接口标识 S01", edited.Artifact.PlainText);
        var keptQuestion = Assert.Single(editedDetail.Questions);
        Assert.Equal(questionId, keptQuestion.Id);
        Assert.Equal("林工补充材料", keptQuestion.Text);
        Assert.True(keptQuestion.Confirmed);
        Assert.Empty((await h.Minutes.GetDayAsync(day)).Questions);

        // Older previews have no digest sidecar and may contain the displayed speaker names.
        var directory = Path.Combine(h.Paths.DataRoot, "minutes-preview");
        Directory.CreateDirectory(directory);
        var priorPreview = Path.Combine(directory, savedVersion.ToString("N") + ".html");
        var modifiedPreview = Path.Combine(directory, edited.Id.ToString("N") + ".html");
        Assert.NotEqual(new MeetingMinutesRepository(h.Paths).GetVersion(savedVersion)!.Artifact.Html, displayed.Artifact.Html);
        File.WriteAllText(priorPreview, displayed.Artifact.Html);
        File.WriteAllText(modifiedPreview, "用户另外修改过的预览");
        // Saving the manual edit schedules a second day digest, which protects its meeting while it runs.
        var repository = new MeetingMinutesRepository(h.Paths);
        await Until(() => Task.FromResult(repository.GetJobs().Count(job =>
            job.Kind == MinutesJobKind.Day && job.State == MinutesJobState.Completed) == 2));
        await h.Engine.DeleteRecordingsAsync([meetingId], recycleImportedAudio: false);
        await h.Engine.PermanentlyDeleteRecordingAsync(meetingId);
        Assert.False(File.Exists(priorPreview));
        Assert.Equal("用户另外修改过的预览", File.ReadAllText(modifiedPreview));
    }

    private sealed class DigestClock(DateTimeOffset now) : TimeProvider
    {
        private long ticks = now.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref ticks, elapsed.Ticks);
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "minutes-coordinator-" + Guid.NewGuid());
        public readonly AppSettings Settings = new() { TextApiBaseUrl = "https://text.invalid/v1", TextApiModel = "fixture", ScanIntervalSeconds = 3600 };
        public readonly FakeAsr Asr = new(); public readonly FakeAudio Audio = new(); public readonly FakeGenerator Generator = new();
        public readonly NoVoice Voice = new();
        public AppPaths Paths; public SqliteRepository Store; public AgentEngine Engine; public MeetingMinutesCoordinator Minutes = null!;
        public TimeProvider? Clock { get; init; }
        public TimeSpan DayInterval { get; init; }
        public Host()
        {
            Paths = new(Path.Combine(root, "data")); Store = new(Paths); Store.Initialize();
            Settings.OutputDirectory = Path.Combine(root, "output");
            // A deliberately unusable marker satisfies the local presence check; fake generation never reads any credential.
            File.WriteAllBytes(Paths.TextCredentialPath, [0]);
            Engine = new(Paths, Settings, Store, Audio, Asr, Voice);
        }
        public async Task Start(bool archiveMinutes = false, bool backfillTitles = true)
        {
            Minutes = new(Paths, Settings, Engine, new(Paths), Generator, timeProvider: Clock,
                archiveMinutes: archiveMinutes, backfillTitles: backfillTitles, dayDigestInterval: DayInterval);
            await Minutes.InitializeAsync();
        }
        public async Task Restart() { await Minutes.DisposeAsync(); await Start(); }
        public Guid Seed(RecordingState state, bool threeChunks = false, string name = "fixture.wav")
        {
            var id = Guid.NewGuid(); Store.SaveRecording(new(id, name, id.ToString(), "unused.wav", "asr", state, DurationMs: 3000));
            foreach (var index in threeChunks ? new[] { 2, 0, 1 } : new[] { 0 })
            {
                var completed = state == RecordingState.Completed || index == 0;
                var chunk = new Chunk(Guid.NewGuid(), id, index, "asr", "unused.wav", index * 16000, 16000, 16000, "hash", completed ? ChunkState.Completed : ChunkState.Pending);
                Store.SaveChunk(chunk);
                Store.SaveUtterances([new(Guid.NewGuid(), id, chunk.Id, 0, new[] { "首段", "中段", "尾段" }[index], null, "0", index * 1000, (index + 1) * 1000, 0, 1000)]);
            }
            return id;
        }
        public void Complete(Guid id)
        {
            foreach (var chunk in Store.GetChunks(id)) Store.SaveChunk(chunk with { State = ChunkState.Completed });
            Store.RefreshRecordingState(id);
        }
        public async ValueTask DisposeAsync()
        {
            if (Minutes is not null) await Minutes.DisposeAsync(); await Engine.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
    private sealed class FakeGenerator : IMinutesGenerator
    {
        public string TemplateVersion { get; set; } = "fixture-template-v1";
        public Func<MeetingTranscript, MinutesArtifact>? CreateArtifact;
        public int MeetingRequests, ExtractRequests, DayRequests; public bool FailFinalOnce;
        public TaskCompletionSource? FinalHold;
        public TaskCompletionSource? DayHold;
        public bool FailNextDay;
        public Func<MeetingTranscript, GenerationFailureException?>? FinalFailure;
        public readonly ConcurrentQueue<MeetingTranscript> Sources = new();
        public readonly ConcurrentQueue<IReadOnlyList<DayMeetingInput>> DayInputs = new();
        public async Task<MinutesArtifact> GenerateAsync(MeetingTranscript source, TextApiConfiguration configuration,
            IGenerationCheckpoint checkpoint, IProgress<string>? progress = null, CancellationToken ct = default)
        {
            Sources.Enqueue(source); progress?.Report("提取 1/1");
            await checkpoint.GetOrRequestAsync("extract", source.InputVersion, _ => { Interlocked.Increment(ref ExtractRequests); return Task.FromResult("saved evidence"); }, ct);
            await checkpoint.GetOrRequestAsync("minutes", source.InputVersion, async _ =>
            {
                var count = Interlocked.Increment(ref MeetingRequests);
                if (FailFinalOnce && count == 1) throw new GenerationFailureException("fixture lost response", true);
                if (FinalFailure?.Invoke(source) is { } failure) throw failure;
                if (FinalHold is { } hold) await hold.Task;
                return "saved artifact";
            }, ct);
            return CreateArtifact?.Invoke(source) ?? MinutesTestData.Artifact(source);
        }
        public async Task<DayDigest> GenerateDayAsync(DateOnly day, string timeZoneId, IReadOnlyList<DayMeetingInput> meetings,
            TextApiConfiguration configuration, IGenerationCheckpoint checkpoint, IProgress<string>? progress = null, CancellationToken ct = default)
        {
            DayInputs.Enqueue(meetings);
            await checkpoint.GetOrRequestAsync("day", JsonSerializer.Serialize(meetings), async _ =>
            {
                Interlocked.Increment(ref DayRequests);
                if (FailNextDay)
                {
                    FailNextDay = false;
                    throw new GenerationFailureException("fixture invalid response", invalidResponse: true);
                }
                if (DayHold is { } hold) await hold.Task;
                return "saved digest";
            }, ct);
            return new([new("day-1", string.Join("；", meetings.Select(m => m.Summary)), meetings.Select(m => m.MeetingId).ToArray())]);
        }
    }
    private sealed class FakeAsr : IAsrClient
    {
        public int Requests;
        public Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default)
        { Interlocked.Increment(ref Requests); throw new InvalidOperationException("纪要不得重新调用ASR"); }
    }
    private sealed class FakeAudio : IAudioService
    {
        public int Requests;
        public Task<IReadOnlyList<Chunk>> PrepareAsync(Recording recording, CancellationToken ct = default)
        { Interlocked.Increment(ref Requests); throw new InvalidOperationException("纪要不得重新处理音频"); }
    }
    private sealed class NoVoice : IVoiceService
    {
        public Task<VoiceStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(new VoiceStatus(false, "none", null));
        public Task<VoiceMatchResult> MatchAsync(VoiceMatchRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public IReadOnlyList<PersonProfile> People = [];
        public Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct = default) => Task.FromResult(People);
        public Task<PersonProfile> CreatePersonAsync(string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenamePersonAsync(Guid id, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<VoiceSampleInfo>> GetSamplesAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<VoiceSampleInfo> RegisterSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveSampleAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task MergePersonsAsync(Guid source, Guid target, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeletePersonAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task BackupAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Batch_minutes_retry_requires_the_reviewed_failure_and_reuses_saved_extraction()
    {
        await using var h = new Host();
        var target = h.Seed(RecordingState.Completed);
        var other = h.Seed(RecordingState.Completed);
        await h.Start();
        h.Generator.FinalFailure = _ => new("文字服务额度已用尽（HTTP 429）");
        await h.Minutes.QueueMeetingAsync(target);
        await h.Minutes.QueueMeetingAsync(other);
        await Until(async () => (await h.Minutes.GetMeetingSummariesAsync()).Count(m => m.QuotaFailure) == 2);
        var row = (await h.Minutes.GetMeetingAsync(target)).Meeting;
        Assert.True(row.CanRetryFailedMinutes);
        var accepted = new Dictionary<Guid, string> { [target] = row.ProcessingAttempt!, [other] = "stale" };
        Assert.Equal(1, await h.Minutes.RetryFailedMinutesAsync(accepted));
        await Until(async () => (await h.Minutes.GetMeetingAsync(target)).Meeting is { QuotaFailure: true } next
            && next.ProcessingAttempt != row.ProcessingAttempt);
        Assert.Equal(0, await h.Minutes.RetryFailedMinutesAsync(accepted));
        h.Generator.FinalFailure = null;
        accepted[target] = (await h.Minutes.GetMeetingAsync(target)).Meeting.ProcessingAttempt!;
        Assert.Equal(1, await h.Minutes.RetryFailedMinutesAsync(accepted));
        await Until(async () => (await h.Minutes.GetMeetingAsync(target)).Status == MinutesJobState.Completed);
        Assert.Equal(0, await h.Minutes.RetryFailedMinutesAsync(accepted));
        Assert.True((await h.Minutes.GetMeetingAsync(other)).Meeting.QuotaFailure);
        Assert.Equal(4, h.Generator.MeetingRequests);
        Assert.Equal(2, h.Generator.ExtractRequests);
        Assert.Equal(0, h.Asr.Requests);
    }

    [Theory]
    [InlineData("uncertain")]
    [InlineData("partial")]
    [InlineData("edit")]
    [InlineData("model")]
    public async Task Batch_minutes_retry_excludes_unsafe_or_outdated_inputs(string scenario)
    {
        await using var h = new Host();
        var partial = scenario == "partial";
        var id = h.Seed(partial ? RecordingState.Partial : RecordingState.Completed, threeChunks: partial);
        await h.Start();
        h.Generator.FinalFailure = _ => new("测试失败", uncertain: scenario == "uncertain");
        await h.Minutes.QueueMeetingAsync(id, allowPartial: partial);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Status is MinutesJobState.Uncertain or MinutesJobState.Failed);
        var original = (await h.Minutes.GetMeetingAsync(id)).Meeting;
        Assert.Equal(scenario is "edit" or "model", original.CanRetryFailedMinutes);
        Assert.False(original.QuotaFailure);
        if (scenario == "edit") h.Store.UpdateUtteranceText(h.Store.GetUtterances(id)[0].Id, "用户后来更正的文字");
        if (scenario == "model") h.Settings.TextApiModel = "different";
        var accepted = new Dictionary<Guid, string> { [id] = original.ProcessingAttempt! };
        Assert.Equal(0, await h.Minutes.RetryFailedMinutesAsync(accepted));
        Assert.Equal(1, h.Generator.MeetingRequests);
        Assert.Equal(0, h.Asr.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Hiding_minutes_reports_busy_or_edited_HTML_and_refresh_never_submits(bool edited)
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, threeChunks: true);
        var removed = h.Store.GetChunks(id).OrderBy(chunk => chunk.Index).First();
        await h.Start(archiveMinutes: true);
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveTargetPath is not null);
        var html = (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveTargetPath!;
        if (edited) File.AppendAllText(html, "手工保留的附注");
        using (var hold = edited ? null : File.Open(html, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await h.Engine.SetSpeakerExclusionAsync(id, $"chunk:{removed.Id:N}:0", true);
            var hidden = await h.Minutes.GetMeetingAsync(id);
            Assert.True(hidden.Meeting.HasHiddenMinutes);
            Assert.Null(hidden.Meeting.ArchiveTargetPath);
            Assert.Contains(edited ? "手工修改" : "解除文件占用", hidden.Meeting.ArchiveError);
            Assert.True(File.Exists(html));
        }
        var files = await h.Minutes.RefreshArchiveFilesAsync(id);
        Assert.Null(files.MinutesFile);
        Assert.Equal(edited, File.Exists(html));
        if (edited)
        {
            Assert.Contains(html, files.Warning);
            Assert.EndsWith("手工保留的附注", File.ReadAllText(html));
            await h.Minutes.DisposeAsync();
            await h.Start(archiveMinutes: true);
            await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveError?.Contains(html) == true);
            File.Delete(html);
            Assert.Null((await h.Minutes.RefreshArchiveFilesAsync(id)).Warning);
        }
        else Assert.Null(files.Warning);
        Assert.Equal(1, h.Generator.MeetingRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_prior_service_error_is_reviewable_but_never_retryable_under_new_settings(bool uncertain)
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start();
        h.Generator.FinalFailure = _ => new(
            "HTTP 429 You have exceeded the weekly usage quota. Reset at 2026-12-14 00:00:00 +0800 CST. provider-detail",
            uncertain: uncertain);
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Status is MinutesJobState.Failed or MinutesJobState.Uncertain);
        var original = (await h.Minutes.GetMeetingAsync(id)).Meeting;
        Assert.Null(original.PreviousService);
        var old = new Dictionary<Guid, string> { [id] = original.ProcessingAttempt! };
        h.Settings.TextApiModel = "replacement";
        h.Settings.TextApiBaseUrl = "https://current.invalid/v1";
        var brief = Assert.Single(await h.Minutes.GetMeetingSummariesAsync());
        var changed = (await h.Minutes.GetMeetingAsync(id)).Meeting;
        var review = Assert.IsType<PreviousTextAttempt>(brief.PreviousService);
        Assert.Equal(review, changed.PreviousService);
        Assert.Contains("current.invalid", review.Destination);
        Assert.Contains("replacement", review.Destination);
        Assert.Equal(uncertain, review.Uncertain);
        Assert.Equal(!uncertain, review.Quota);
        Assert.Equal(uncertain ? null : (DateTimeOffset?)new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.FromHours(8)), review.ResetAt);
        Assert.Contains("已变更", changed.Error);
        Assert.DoesNotContain("provider-detail", changed.Error);
        Assert.False(changed.CanRetryFailedMinutes);
        Assert.True(changed.RequiresGenerationConfirmation);
        Assert.Equal(MinutesJobState.NotRequested, changed.Status);
        Assert.Equal(0, await h.Minutes.RetryFailedMinutesAsync(old));
        Assert.Equal(1, h.Generator.MeetingRequests);
        h.Settings.TextApiModel = "changed-during-confirmation";
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Minutes.QueueReviewedMeetingAsync(id, review.ReviewKey));
        Assert.Equal(1, h.Generator.MeetingRequests);
        h.Generator.FinalFailure = null;
        var accepted = (await h.Minutes.GetMeetingAsync(id)).Meeting.PreviousService!;
        await h.Minutes.QueueReviewedMeetingAsync(id, accepted.ReviewKey);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Status == MinutesJobState.Completed);
        var complete = Assert.Single(await h.Minutes.GetMeetingSummariesAsync());
        Assert.Null(complete.PreviousService);
        Assert.False(complete.RequiresGenerationConfirmation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Minutes.QueueReviewedMeetingAsync(id, accepted.ReviewKey));
        Assert.Equal(2, h.Generator.MeetingRequests);
        Assert.Equal(2, h.Generator.ExtractRequests);
        Assert.Equal(0, h.Asr.Requests);
    }

    [Fact]
    public async Task Changed_service_review_expires_when_the_transcript_changes_or_original_service_is_restored()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start();
        h.Generator.FinalFailure = _ => new("文字服务额度已用尽（HTTP 429）");
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Meeting.QuotaFailure);
        var model = h.Settings.TextApiModel;
        h.Settings.TextApiModel = "new";
        var review = (await h.Minutes.GetMeetingAsync(id)).Meeting.PreviousService!;
        h.Settings.TextApiModel = model;
        var restored = (await h.Minutes.GetMeetingAsync(id)).Meeting;
        Assert.Null(restored.PreviousService);
        Assert.True(restored.CanRetryFailedMinutes);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Minutes.QueueReviewedMeetingAsync(id, review.ReviewKey));
        h.Settings.TextApiModel = "new";
        h.Store.UpdateUtteranceText(h.Store.GetUtterances(id)[0].Id, "更正了原文");
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Minutes.QueueReviewedMeetingAsync(id, review.ReviewKey));
        Assert.Null((await h.Minutes.GetMeetingAsync(id)).Meeting.PreviousService);
        Assert.Equal(1, h.Generator.MeetingRequests);
        Assert.Equal(0, h.Asr.Requests);
    }
}
