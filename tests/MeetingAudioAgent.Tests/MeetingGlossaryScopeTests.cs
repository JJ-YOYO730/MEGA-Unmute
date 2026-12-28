using System.Text.Json;
using System.Text.Json.Nodes;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Tests;

public sealed class MeetingGlossaryScopeTests
{
    private static MeetingLine Line(string text, bool warned = false) =>
        MinutesTemplateTests.Line("L001", text) with { RecognitionWarning = warned ? "需复核" : null };

    private static string? Select(string words, params MeetingLine[] lines)
    {
        var saved = MeetingGlossary.ForMeeting(words, lines, out var error);
        Assert.Null(error);
        Assert.True(MeetingGlossary.Permitted(words, saved));
        // The coordinator freezes a subset and the generator revalidates it against the source.
        Assert.Equal(saved, MeetingGlossary.ForMeeting(saved, lines, out error));
        Assert.Null(error);
        return saved;
    }

    private static JsonArray Hints(string? terms, params MeetingLine[] lines)
    {
        var input = new JsonObject();
        MeetingGlossary.AddTo(input, terms, lines);
        return input["glossary"]?.AsArray() ?? [];
    }

    [Fact]
    public void Project_is_established_once_but_each_block_requires_its_own_clear_term()
    {
        const string words = "[6102] PAB=派诶比,帕比\n［６１０２］ E2E＝端到端\n[6102] FTTI=容错时间间隔\n[6203] 北向接口=帕比";
        var header = Line("核对６１０２项目。");
        var first = Line("帕比的设计沿用原方案。");
        var last = Line("评审 ｅ２ｅ 和 ftti。");
        var saved = Select(words, header, first, last);
        Assert.Equal("[6102]PAB=帕比\n[6102]E2E\n[6102]FTTI", saved);
        Assert.Empty(Hints(saved, header));
        Assert.Empty(Hints(saved, Line("派诶比")));
        Assert.Empty(Hints(saved, Line("帕比", warned: true)));
        Assert.Equal("""[{"term":"PAB"}]""", Hints(saved, first).ToJsonString());
        Assert.Equal("""[{"term":"E2E"},{"term":"FTTI"}]""", Hints(saved, last).ToJsonString());
        Assert.Equal("帕比的设计沿用原方案。", first.Text);
        Assert.Equal("评审 ｅ２ｅ 和 ftti。", last.Text);
    }

    [Theory]
    [InlineData("161020")]
    [InlineData("X6102")]
    [InlineData("6102X")]
    [InlineData("６１０２ａ")]
    [InlineData("6102_2")]
    [InlineData("SA-6102")]
    [InlineData("6102－B")]
    [InlineData("6102‑B")]
    [InlineData("6102.1")]
    [InlineData("6102+")]
    [InlineData("825⑤")]
    public void Related_models_do_not_enable_a_project(string model) =>
        Assert.Null(Select("[6102] PAB=帕比", Line($"本场讨论 {model} 和帕比。")));

    [Fact]
    public void Both_markers_and_terms_ignore_warnings_speaker_fields_and_partial_tokens()
    {
        const string words = "[6102] PAB=帕比\n[6102] E2E\n[6102] FTTI";
        Assert.Null(Select(words, Line("6102", warned: true), Line("帕比") with { Speaker = "6102", MeetingPageSpeakerName = "6102" }));
        Assert.Null(Select(words, Line("6102"), Line("帕比", warned: true)));
        Assert.Null(Select(words, Line("6102 xPAB E2E9 ＸＦＴＴＩ FTTI_2")));
        Assert.Null(Select(words, Line("825"), Line("5 帕比")));
        Assert.Null(Select("[6102] PAB=６１０２", Line("6102")));
        Assert.Equal("[6102]PAB", Select(words, Line("161020 及 6102 的 PAB。")));
    }

    [Fact]
    public void Project_names_require_a_break_and_width_and_case_match_locally()
    {
        const string words = "[星河] E2E=端到端\n[XD-C] FTTI";
        Assert.Equal("[星河]E2E=端到端", Select(words, Line("「星河」本次评审端到端，FTTI 暂缓。")));
        Assert.Equal("[星河]E2E=端到端", Select(words, Line("星河项目的端到端方案。")));
        Assert.Equal("[XD-C]FTTI", Select(words, Line("Ｘｄ－ｃ 项目：ｆｔｔｉ")));
        Assert.Null(Select(words, Line("星河湾、南星河讨论端到端。")));
    }

    [Fact]
    public void Only_heard_conflicts_across_active_projects_are_withheld_from_all_blocks()
    {
        const string words = "[6102] PAB=帕比,派诶比\n[6203] PBX=帕比\n[6102] E2E\n[6203] E2E";
        Assert.Null(MeetingGlossary.Validate(words));
        Assert.Equal("[6102]PAB=帕比", Select(words, Line("6102 帕比"), Line("6203", warned: true)));
        Assert.Equal("[6102]PAB=派诶比", Select(words, Line("6102 和 6203 讨论派诶比。")));
        var source = Line("帕比、E2E 均待评审。");
        var saved = Select(words, Line("6102 评审。"), source, Line("另谈 6203。"));
        Assert.DoesNotContain("帕比", saved!);
        Assert.Equal("""[{"term":"E2E"}]""", Hints(saved, source).ToJsonString());
        Assert.Null(Select("[6102] PAB=Foo\n[6203] PBX=ＦＯＯ", Line("6102、6203 都有 foo。")));
        Assert.Null(Select("[6102] PAB=帕比\nPBX=帕比", Line("6102 的帕比")));
    }

    [Fact]
    public void Global_hints_stay_unchanged_and_a_retagged_or_revoked_term_is_not_authorized()
    {
        const string words = "ECU=电控单元,无关写法\n[6102] PAB=帕比";
        var line = Line("6102 电控单元和帕比。");
        var saved = Select(words, line);
        var hints = Hints(saved, line);
        Assert.Equal("ECU", (string?)hints[0]!["term"]);
        Assert.Equal("电控单元", (string?)Assert.Single(hints[0]!["aliases"]!.AsArray()));
        Assert.Single(hints[1]!.AsObject());
        Assert.True(MeetingGlossary.Permitted(words + "\n[6203] PAB=帕比", saved));
        Assert.False(MeetingGlossary.Permitted(words.Replace("6102", "6203"), saved));
        Assert.False(MeetingGlossary.Permitted(words.Replace("[6102] ", ""), saved));
        Assert.False(MeetingGlossary.Permitted(words.Replace("=帕比", ""), saved));
        Assert.False(MeetingGlossary.Permitted(words, "PAB=帕比"));
    }

    [Fact]
    public void Unrelated_projects_never_change_existing_global_width_rules()
    {
        const string global = "X=ＡＢＣ\nY=ABC";
        var line = Line("ＡＢＣ 和 ABC 以及 6102 上的帕比。");
        Assert.Equal(global, Select(global + "\n[6203] Z=帕比", line));
        Assert.Equal(global + "\n[6102]PAB=帕比", Select(global + "\n[6102] PAB=帕比", line));
    }

    [Fact]
    public async Task Long_meeting_sends_only_canonical_hints_to_blocks_with_reliable_matches_and_preserves_quotes()
    {
        const string words = "[6102] PAB=帕比,派诶比\n[6203] PBX=帕比";
        const string original = "评审帕比的接口。";
        var lines = Enumerable.Range(1, 42).Select(i => MinutesTemplateTests.Line($"L{i:000}", i switch
        {
            1 => "本次评审 6102 的接口。",
            42 => original,
            _ => $"第{i}项" + new string('文', 170)
        })).ToArray();
        var settings = new AppSettings { MinutesGlossary = words, EnableLongMeetingSplit = true };
        var config = new TextApiConfiguration("https://offline.invalid/v1", "fixture", InputCharacterLimit: 8500)
            { MinutesGlossary = words, EnableLongMeetingSplit = true };
        var client = new OfflineClient();
        var result = await new MinutesGenerator(client, settings).GenerateAsync(MinutesTemplateTests.Source(lines), config, client);
        Assert.True(client.Inputs.Count >= 3);
        Assert.Equal("merge", (string?)client.Inputs.Last()["mode"]);
        Assert.All(client.Inputs, input =>
        {
            Assert.DoesNotContain("派诶比", input.ToString());
            Assert.DoesNotContain("[6102]", input.ToString());
            Assert.DoesNotContain("PBX", input.ToString());
            if (input["lines"]!.AsArray().Any(row => (string?)row![5] == original))
                Assert.Equal("""[{"term":"PAB"}]""", input["glossary"]!.ToJsonString());
            else Assert.Null(input["glossary"]);
        });
        Assert.Null(client.Inputs.First()["glossary"]);
        Assert.NotNull(client.Inputs.Last()["glossary"]);
        Assert.Equal(original, (string?)ApprovedMinutesTemplate.ParseData(result.DataJson)["quotes"]![0]!["text"]);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task Adding_a_conflicting_project_before_dispatch_stops_the_next_request(bool split, int sent)
    {
        const string words = "[6102] PAB=帕比";
        var lines = Enumerable.Range(1, split ? 42 : 3).Select(i => MinutesTemplateTests.Line($"L{i:000}", i switch
        {
            1 => "项目 6102 和 6203。",
            2 => "评审帕比的接口。",
            _ => $"第{i}项" + new string('文', 170)
        })).ToArray();
        var settings = new AppSettings { MinutesGlossary = words, EnableLongMeetingSplit = split };
        var config = new TextApiConfiguration("https://offline.invalid/v1", "fixture", InputCharacterLimit: 8500)
            { MinutesGlossary = words, EnableLongMeetingSplit = split };
        var client = new OfflineClient { BeforeDispatch = count =>
        {
            if (count == sent) settings.MinutesGlossary = words + "\n[6203] PBX=帕比";
        } };
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() =>
            new MinutesGenerator(client, settings).GenerateAsync(MinutesTemplateTests.Source(lines), config, client));
        Assert.Contains("未发送旧术语", error.Message);
        Assert.False(error.Uncertain);
        Assert.Equal(sent, client.Inputs.Count);
    }

    private sealed class OfflineClient : ITextCompletionClient, IGenerationCheckpoint
    {
        public Action<int>? BeforeDispatch { get; init; }
        public TextUsageContext UsageContext { get; } = new(Guid.NewGuid(), "offline-test");

        public async Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
            TextUsagePurpose purpose, TextUsageContext? context, CancellationToken ct)
        {
            BeforeDispatch?.Invoke(Inputs.Count);
            if (context?.BeforeSend is { } check) await check(ct);
            return await CompleteAsync(configuration, systemPrompt, userPrompt, ct);
        }
        public List<JsonObject> Inputs { get; } = [];

        public Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
            CancellationToken ct = default)
        {
            var input = JsonNode.Parse(userPrompt)!.AsObject();
            Inputs.Add(input);
            var ids = input["lines"]!.AsArray().Select(row => (string)row![0]!).ToArray();
            // Cite each batch at merge, including the last block with the term.
            var refs = JsonSerializer.Serialize((string?)input["mode"] == "merge" ? ids : [ids[^1]]);
            return Task.FromResult($$"""
                {"title":"接口评审","overview":"讨论接口。","topics":[{"id":"P1","title":"接口","refs":{{refs}}}],
                 "items":[{"id":"I1","topic_id":"P1","kind":"report","text":"讨论接口","evidence":{{refs}}}],"tasks":[]}
                """);
        }

        public Task<TextConnectionResult> TestConnectionAsync(TextApiConfiguration configuration, string? unsavedApiKey = null,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> GetOrRequestAsync(string key, string fingerprint, Func<CancellationToken, Task<string>> request,
            CancellationToken ct = default) => request(ct);
        public Task InvalidateAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Theory]
    [InlineData("[ ] PAB")]
    [InlineData("[6102 PAB")]
    [InlineData("[6102]")]
    [InlineData("[6102] [6203] PAB")]
    [InlineData("[<system>] PAB")]
    [InlineData("[6102] PAB=帕比\n［６１０２］ PBX=帕比")]
    [InlineData("[ABC] FTTI=ft\n[abc] E2E=ＦＴ")]
    public void Invalid_scopes_are_rejected_without_echoing_input(string words)
    {
        var error = MeetingGlossary.Validate(words);
        Assert.NotNull(error);
        Assert.DoesNotContain("6102", error);
        Assert.DoesNotContain("system", error);
        Assert.DoesNotContain("PAB", error);
    }
}

public sealed partial class MeetingMinutesCoordinatorTests
{
    [Fact]
    public async Task Unrelated_project_glossary_changes_keep_completed_meetings_current_after_restart()
    {
        await using var host = new Host();
        host.Settings.MinutesGlossary = "[6102] PAB=帕比,派诶比\n[6203] PBX=帕比";
        var id = host.Seed(RecordingState.Completed, name: "6203.wav");
        var line = Assert.Single(host.Store.GetUtterances(id));
        host.Store.SaveUtterances([line with { OriginalText = "今天评审 6102 项目的帕比。" }]);
        await host.Start();
        await host.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await host.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        var repo = new MeetingMinutesRepository(host.Paths);
        var job = Assert.Single(repo.GetJobs(), item => item.Kind == MinutesJobKind.Meeting);
        var frozen = JsonSerializer.Deserialize<TextApiConfiguration>(job.ConfigurationJson)!;
        Assert.Equal("[6102]PAB=帕比", frozen.MinutesGlossary);
        host.Settings.MinutesGlossary = "[6102] PAB=帕比,未出现\n[6102] E2E\n[6203] 其他词=帕比";
        host.Minutes.NotifySettingsChanged();
        await host.Restart();
        Assert.False((await host.Minutes.GetMeetingAsync(id)).Meeting.NeedsUpdate);
        Assert.False(Assert.Single(await host.Minutes.GetMeetingSummariesAsync()).NeedsUpdate);
        Assert.Equal(1, host.Generator.MeetingRequests);
        host.Settings.MinutesGlossary = "[6203] PAB=帕比";
        Assert.True((await host.Minutes.GetMeetingAsync(id)).Meeting.NeedsUpdate);
        Assert.Equal(1, host.Generator.MeetingRequests);
    }
}
