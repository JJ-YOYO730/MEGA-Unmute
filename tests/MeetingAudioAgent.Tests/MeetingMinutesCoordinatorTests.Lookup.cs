using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Tests;

public sealed partial class MeetingMinutesCoordinatorTests
{
    [Fact]
    public async Task External_exclusion_invalidates_cached_quotes_and_context_before_a_text_request()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, threeChunks: true);
        await h.Start();
        var service = new FollowUpService(h.Paths, h.Minutes, h.Voice, reviewOnly: true);
        var first = h.Store.GetChunks(id).OrderBy(c => c.Index).First();
        var key = $"chunk:{first.Id:N}:0";
        var external = new SqliteRepository(h.Paths);
        Assert.Single((await service.AskAsync("首段")).Findings);
        Assert.Equal("首段", (await service.AskAsync("中段")).Findings.Single().Evidence.Single().ContextBefore);
        Assert.True(external.SetSpeakerExclusion(id, key, true, new Dictionary<Guid, string>()));
        var answer = await service.AskWithTextAsync("首段", new NoCallsClient(), new("https://fake.invalid", "fixture"));
        Assert.Empty(answer.Findings);
        Assert.Null((await service.AskAsync("中段")).Findings.Single().Evidence.Single().ContextBefore);
        Assert.True(external.SetSpeakerExclusion(id, key, false, new Dictionary<Guid, string>()));
        Assert.Single((await service.AskAsync("首段")).Findings);
        Assert.Equal(0, h.Generator.MeetingRequests);
    }

    [Fact]
    public async Task Old_import_cannot_overwrite_or_mark_a_new_manual_revision_as_synced()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start();
        // This test controls two writers. The normal scanner also reacts to a title
        // edit and can legitimately advance the row version between our two writes.
        await h.Minutes.DisposeAsync();
        var reader = new MeetingMinutesRepository(h.Paths);
        var writer = new MeetingMinutesRepository(h.Paths);
        var (before, token) = reader.ReadForImport(id);
        Assert.NotNull(before);
        Assert.NotNull(token);
        writer.UpdateMeeting(id, m => m with { UserTitle = "用户新标题" });
        Assert.False(reader.TrySaveImport(before with { UserTitle = "不应覆盖" }, ref token));
        Assert.False(reader.MarkImportedSources(new() { [id] = ("old", token!) }, "fixture"));
        Assert.DoesNotContain(id, reader.ReadImportedSources("fixture").Keys);
        var (current, latest) = reader.ReadForImport(id);
        Assert.Equal("用户新标题", current!.UserTitle);
        Assert.NotEqual(token, latest);
        Assert.True(reader.TrySaveImport(current, ref latest));
        Assert.True(reader.MarkImportedSources(new() { [id] = ("new", latest!) }, "fixture"));
        Assert.Equal("new", reader.ReadImportedSources("fixture")[id]);
        await h.Start();
        Assert.Equal("用户新标题", (await h.Minutes.GetMeetingAsync(id)).Meeting.Title);
    }

    [Fact]
    public async Task Search_bounds_follow_committed_edits_and_do_not_skip_unimported_sources()
    {
        await using var h = new Host();
        var ids = Enumerable.Range(0, 8).Select(i => h.Seed(RecordingState.Completed, name: $"test-{i}.wav")).ToArray();
        await h.Start();
        var store = h.Store;
        var stamps = store.ReadSourceRevisions();
        var target = ids[0];
        var u = Assert.Single(store.GetUtterances(target));
        var matcher = new FollowUpService.LookupMatcher("efuse");
        var before = store.ReadLookupBounds(ids, stamps, matcher.Score, matcher.Maximum, default);
        Assert.All(ids, id => Assert.Equal(0, before[id]));
        store.SaveUtterances([u with { EditedText = "eFuse新测试" }]);
        Assert.DoesNotContain(target, store.ReadLookupBounds(ids, stamps, matcher.Score, matcher.Maximum, default).Keys);
        var updated = store.ReadLookupBounds(ids, store.ReadSourceRevisions(), matcher.Score, matcher.Maximum, default);
        Assert.Equal(matcher.Maximum, updated[target]);
        Assert.Equal(u.OriginalText, store.ReadOriginalTexts(target)[u.Id]);
        await h.Restart();
        var service = new FollowUpService(h.Paths, h.Minutes, h.Voice, reviewOnly: true);
        var hit = Assert.Single((await service.AskWithTextAsync("eFuse", new NoCallsClient(), new("https://fake.invalid", "fixture"))).Findings);
        Assert.True(hit.MatchedCorrection);
        Assert.Equal(u.OriginalText, Assert.Single(hit.Evidence).OriginalText);
        Assert.Empty((await service.AskAsync("不会匹配的议题")).Findings);
    }

    [Fact]
    public async Task Search_sees_external_corrections_and_identity_changes_without_waiting_for_poll_or_restart()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        var profile = new PersonProfile(Guid.NewGuid(), "林工", 0, null);
        h.Voice.People = [profile];
        await h.Start();
        var service = new FollowUpService(h.Paths, h.Minutes, h.Voice, reviewOnly: true);
        var external = new SqliteRepository(h.Paths);
        var line = Assert.Single(external.GetUtterances(id));
        Assert.Single((await service.AskAsync("首段")).Findings);
        Assert.Empty((await service.AskAsync("eFuse")).Findings);

        external.SaveUtterances([line with { EditedText = "eFuse方案评估" }]);
        var corrected = Assert.Single((await service.AskWithTextAsync("eFuse", new NoCallsClient(),
            new("https://fake.invalid", "fixture"))).Findings);
        Assert.True(corrected.MatchedCorrection);
        Assert.Equal(line.OriginalText, Assert.Single(corrected.Evidence).OriginalText);
        external.AssignUtterancePerson([line.Id], profile.Id, true);
        var attributed = Assert.Single((await service.AskAsync("首段")).Findings);
        Assert.Equal("林工", Assert.Single(attributed.Evidence).Speaker);
        external.SaveUtterances([line with { EditedText = "FTTI方案评估" }]);
        Assert.Empty((await service.AskAsync("eFuse")).Findings);
        var revised = Assert.Single((await service.AskAsync("FTTI")).Findings);
        Assert.NotEqual("林工", Assert.Single(revised.Evidence).Speaker);
        Assert.Equal(0, h.Generator.MeetingRequests);
        Assert.Equal(0, h.Generator.DayRequests);
    }

    [Fact]
    public async Task Interactive_evidence_cache_has_bounded_retention_and_clears_on_invalidation()
    {
        await using var h = new Host();
        for (var index = 0; index <= FollowUpService.CacheMeetingLimit; ++index)
            h.Seed(RecordingState.Completed, name: $"cache-{index}.wav");
        await h.Start();
        var service = new FollowUpService(h.Paths, h.Minutes, h.Voice, reviewOnly: true);
        var summaries = await h.Minutes.GetMeetingSummariesAsync();
        var stamps = h.Store.ReadSourceRevisions();
        await service.LoadMeetingsAsync(summaries, default, stamps);
        Assert.Equal(0, service.EvidenceCacheUsage.Count);
        foreach (var summary in summaries)
            Assert.Single(await service.LoadMeetingsAsync([summary], default, stamps));
        var usage = service.EvidenceCacheUsage;
        Assert.Equal(FollowUpService.CacheMeetingLimit, usage.Count);
        Assert.InRange(usage.Weight, 1L, FollowUpService.CacheWeightLimit);
        service.ClearSourceCache();
        Assert.Equal((0, 0L), service.EvidenceCacheUsage);
    }

    [Fact]
    public async Task Palette_literals_honor_current_edits_exclusions_limits_and_cancellation()
    {
        await using var h = new Host();
        var ids = Enumerable.Range(0, 8).Select(i => h.Seed(RecordingState.Completed, name: $"quote-{i}.wav")).ToArray();
        await h.Start();
        var service = new FollowUpService(h.Paths, h.Minutes, h.Voice, reviewOnly: true);
        var external = new SqliteRepository(h.Paths);
        Assert.Equal(3, (await service.FindVisibleQuotesAsync("首段", 3, default)).Count);
        var line = Assert.Single(external.GetUtterances(ids[0]));
        external.SaveUtterances([line with { EditedText = "请核对 E2E + PAB 的最新版本" }]);
        var hit = Assert.Single(await service.FindVisibleQuotesAsync("e2e + pab", 3, default));
        Assert.Equal(line.Id.ToString("N"), hit.LineId);
        Assert.DoesNotContain(await service.FindVisibleQuotesAsync("首段", 12, default), x => x.Meeting == ids[0]);
        Assert.Empty(await service.FindVisibleQuotesAsync("E2E PAB", 3, default));
        var key = $"chunk:{line.ChunkId:N}:0";
        Assert.True(external.SetSpeakerExclusion(ids[0], key, true, new Dictionary<Guid, string>()));
        Assert.Empty(await service.FindVisibleQuotesAsync("e2e + pab", 3, default));
        Assert.True(external.SetSpeakerExclusion(ids[0], key, false, new Dictionary<Guid, string>()));
        Assert.Single(await service.FindVisibleQuotesAsync("PAB", 3, default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.FindVisibleQuotesAsync("PAB", 3, cancelled.Token));
        Assert.Equal(0, h.Generator.MeetingRequests);
    }

    private sealed class QuestionReply(Func<Task> afterSend) : ITextCompletionClient
    {
        internal int Requests;
        internal int EvidenceCount;

        public async Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
            TextUsagePurpose purpose, TextUsageContext? context, CancellationToken ct)
        {
            Assert.Equal(TextUsagePurpose.MeetingQuestion, purpose);
            Assert.NotNull(context?.BeforeSend);
            await context.BeforeSend(ct);
            Requests++;
            using var request = System.Text.Json.JsonDocument.Parse(userPrompt);
            EvidenceCount = request.RootElement.GetProperty("evidence").GetArrayLength();
            await afterSend();
            return """{"findings":[{"text":"已核对的模型回答","sources":[1]}]}""";
        }

        public Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
            CancellationToken ct = default) => throw new InvalidOperationException("Unexpected untracked text request");
        public Task<TextConnectionResult> TestConnectionAsync(TextApiConfiguration configuration,
            string? unsavedApiKey = null, CancellationToken ct = default) => throw new InvalidOperationException("Unexpected test");
    }

    [Theory]
    [InlineData("progress")]
    [InlineData("title")]
    [InlineData("global-event")]
    [InlineData("trimmed-input")]
    [InlineData("project")]
    public async Task A_paid_question_survives_an_unrelated_meeting_change_without_resending(string change)
    {
        await using var h = new Host();
        var a = h.Seed(RecordingState.Completed, name: "20261117_130000_A.wav");
        var trimmed = change == "trimmed-input";
        var b = trimmed ? h.Seed(RecordingState.Completed, name: "20261117_120000_B.wav")
            : h.Seed(RecordingState.Transcribing, threeChunks: true, name: "20261117_140000_B.wav");
        if (trimmed) h.Store.SaveUtterances([Assert.Single(h.Store.GetUtterances(b)) with { OriginalText = "接口清单" + new string('甲', 550) }]);
        var original = Assert.Single(h.Store.GetUtterances(a)) with { OriginalText = "接口清单需要核对。" };
        h.Store.SaveUtterances([original]);
        await h.Start();
        var service = new FollowUpService(h.Paths, h.Minutes, h.Voice);
        var external = new SqliteRepository(h.Paths);
        var mock = new QuestionReply(async () =>
        {
            switch (change)
            {
                case "progress":
                    var chunk = external.GetChunks(b).Single(chunk => chunk.Index == 1);
                    external.SaveChunk(chunk with { State = ChunkState.Completed });
                    break;
                case "trimmed-input":
                    var trimmedLine = Assert.Single(external.GetUtterances(b));
                    Assert.True(external.SetSpeakerExclusion(b, $"chunk:{trimmedLine.ChunkId:N}:0", true, new Dictionary<Guid, string>()));
                    break;
                case "title": await h.Minutes.SetMeetingMetadataAsync(b, "另一个会议的新标题", null, null); break;
                case "project": await service.LinkMeetingAsync(b, "独立议题"); break;
                default: service.ClearSourceCache(); break;
            }
        });
        var result = await service.AskWithTextAsync("接口清单", mock,
            new("https://fake.invalid", "fixture", InputCharacterLimit: trimmed ? 550 : 24000));
        var finding = Assert.Single(result.Findings);
        Assert.Equal("已核对的模型回答", finding.Text);
        var evidence = Assert.Single(finding.Evidence);
        Assert.Equal(a, evidence.MeetingId);
        Assert.Equal(original.OriginalText, evidence.OriginalText);
        Assert.Equal(1, mock.Requests);
        Assert.Equal(1, mock.EvidenceCount);
        Assert.Equal(0, h.Generator.MeetingRequests + h.Generator.DayRequests + h.Asr.Requests);
    }

    [Theory]
    [InlineData("exclude")]
    [InlineData("delete")]
    [InlineData("title")]
    [InlineData("external-title")]
    [InlineData("reimported-title")]
    [InlineData("speaker")]
    [InlineData("time")]
    [InlineData("original")]
    [InlineData("transcript-version")]
    [InlineData("project")]
    [InlineData("ranking")]
    [InlineData("uncited-input")]
    public async Task A_changed_paid_question_hides_the_reply_and_old_quotes_with_a_charge_notice(string change)
    {
        await using var h = new Host();
        var a = h.Seed(RecordingState.Completed, name: "20261117_130000_A.wav");
        var b = h.Seed(RecordingState.Completed, name: "20261117_140000_B.wav");
        var original = Assert.Single(h.Store.GetUtterances(a)) with { OriginalText = "接口清单需要核对。" };
        var other = Assert.Single(h.Store.GetUtterances(b));
        h.Store.SaveUtterances([original]);
        if (change == "uncited-input") h.Store.SaveUtterances([other with { OriginalText = "接口清单单独检查。" }]);
        var person = new PersonProfile(Guid.NewGuid(), "林工", 0, null);
        h.Voice.People = [person];
        await h.Start();
        var service = new FollowUpService(h.Paths, h.Minutes, h.Voice);
        var external = new SqliteRepository(h.Paths);
        var mock = new QuestionReply(async () =>
        {
            switch (change)
            {
                case "exclude" or "uncited-input":
                    Assert.True(external.SetSpeakerExclusion(a, $"chunk:{original.ChunkId:N}:0", true, new Dictionary<Guid, string>()));
                    break;
                case "delete": await h.Engine.DeleteRecordingsAsync([a], recycleImportedAudio: false); break;
                case "title": await h.Minutes.SetMeetingMetadataAsync(a, "新的会议标题", null, null); break;
                case "external-title" or "reimported-title":
                    var repo = new MeetingMinutesRepository(h.Paths);
                    var previous = repo.ReadImportedSources(null)[a];
                    repo.UpdateMeeting(a, meeting => meeting with { UserTitle = "外部修改标题" });
                    if (change == "reimported-title")
                    {
                        var latest = repo.ReadForImport(a).RowVersion;
                        Assert.True(repo.MarkImportedSources(new() { [a] = (previous, latest!) }, "fixture"));
                        Assert.Equal(previous, repo.ReadImportedSources(null)[a]);
                    }
                    break;
                case "speaker": external.AssignUtterancePerson([original.Id], person.Id, true); break;
                case "time": external.SaveUtterances([original with { StartMs = 400, LocalStartMs = 400 }]); break;
                case "original": external.SaveUtterances([original with { OriginalText = "接口清单已经取消。" }]); break;
                case "transcript-version":
                    external.SaveUtterances([original with { EditedText = "接口清单修订过，原文检索仍然命中。" }]);
                    break;
                case "project": await service.LinkMeetingAsync(a, "需求项目"); break;
                case "ranking": external.SaveUtterances([other with { OriginalText = "接口清单的新会议排在前面。" }]); break;
            }
        });
        var result = await service.AskWithTextAsync("接口清单", mock, new("https://fake.invalid", "fixture"));
        Assert.Empty(result.Findings);
        Assert.Contains("已发送", result.Answer);
        Assert.Contains("可能计费", result.Answer);
        Assert.Contains("不自动重发", result.Answer);
        Assert.DoesNotContain(original.OriginalText, result.Answer);
        Assert.DoesNotContain("模型回答", result.Answer);
        Assert.Equal(1, mock.Requests);
        Assert.Equal(change == "uncited-input" ? 2 : 1, mock.EvidenceCount);
        Assert.Equal(0, h.Generator.MeetingRequests + h.Generator.DayRequests + h.Asr.Requests);
    }

    private sealed class NoCallsClient : ITextCompletionClient
    {
        public Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt,
            string userPrompt, CancellationToken ct = default) => throw new InvalidOperationException("Unexpected text request");
        public Task<TextConnectionResult> TestConnectionAsync(TextApiConfiguration configuration,
            string? unsavedApiKey = null, CancellationToken ct = default) => throw new InvalidOperationException("Unexpected test");
    }
}
