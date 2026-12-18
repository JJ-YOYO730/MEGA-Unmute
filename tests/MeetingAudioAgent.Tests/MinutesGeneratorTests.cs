using System.Text;
using System.Text.Json.Nodes;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Tests;

public sealed class MinutesGeneratorTests
{
    private static TextApiConfiguration Config(int limit = 24000) => new("https://synthetic.invalid/v1", "fixture", InputCharacterLimit: limit);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Checkpoint_typed_failures_keep_their_message_flags_and_existing_step_key(bool uncertain, bool invalidResponse)
    {
        var original = new GenerationFailureException("输出达到长度上限", uncertain, "saved-extract-step", invalidResponse);
        var client = new FixtureClient();
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() => new MinutesGenerator(client).GenerateAsync(
            MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "内容。")]), Config(), new FailingCheckpoint(original)));
        Assert.Same(original, error); Assert.Equal(original.Message, error.Message);
        Assert.Equal(uncertain, error.Uncertain); Assert.Equal(invalidResponse, error.InvalidResponse);
        Assert.Equal("saved-extract-step", error.StepKey); Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Checkpoint_typed_failure_without_step_key_gets_current_step_and_keeps_flags()
    {
        var original = new GenerationFailureException("原始失败原因", uncertain: false, invalidResponse: true);
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() => new MinutesGenerator(new FixtureClient()).GenerateAsync(
            MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "内容。")]), Config(), new FailingCheckpoint(original)));
        Assert.Equal(original.Message, error.Message); Assert.False(error.Uncertain); Assert.True(error.InvalidResponse);
        Assert.Equal("extract-0001", error.StepKey); Assert.Same(original, error.InnerException);
    }

    [Fact]
    public async Task Durable_known_length_failure_stays_failed_with_original_reason_when_replayed()
    {
        var root = Path.Combine(Path.GetTempPath(), "minutes-known-failure-" + Guid.NewGuid());
        try
        {
            var repository = new MeetingMinutesRepository(new AppPaths(root)); repository.Initialize();
            var source = MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "内容。")]);
            var job = repository.EnsureJob(new(Guid.NewGuid(), MinutesJobKind.Meeting, source.MeetingId.ToString(), "known-length",
                MinutesJobState.Queued, "input", "config", "template", "{}", "{}", DateTimeOffset.UtcNow));
            const string reason = "文字服务返回无效结果：输出达到长度上限，已拒绝保存不完整结果";
            var client = new FixtureClient { Failure = new GenerationFailureException(reason) };
            var generator = new MinutesGenerator(client);
            for (var i = 0; i < 2; i++)
            {
                var error = await Assert.ThrowsAsync<GenerationFailureException>(() => generator.GenerateAsync(source, Config(), new DurableGenerationCheckpoint(repository, job.Id)));
                Assert.Equal(reason, error.Message); Assert.False(error.Uncertain); Assert.False(error.InvalidResponse);
                Assert.Equal("extract-0001", error.StepKey);
                var step = repository.GetStep(job.Id, "extract-0001")!;
                Assert.Equal(CheckpointState.Failed, step.State); Assert.Equal(reason, step.Error);
            }
            Assert.Equal(1, client.FailedCalls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Whole_meeting_uses_one_checkpoint_and_replays_without_a_second_request()
    {
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "先评估接口。", 0, true),
            MinutesTemplateTests.Line("L002", "目前没有决定实施。", 1500, true) with { ChunkIndex = 1 }
        ]) with { SplitForParallelExtraction = true };
        var client = new FixtureClient();
        var checkpoint = new Checkpoint();
        var generator = new MinutesGenerator(client);
        var progress = new List<string>();
        var result = await generator.GenerateAsync(source, Config(), checkpoint, new InlineProgress(progress));

        Assert.Equal(["extract-0001"], checkpoint.Keys);
        Assert.Equal([MinutesGenerator.WholeMeetingStage, "本地排版"], progress);
        Assert.Contains("讨论过程", result.PlainText);
        Assert.Equal("测试议题", result.Auxiliary.Title);
        var again = await generator.GenerateAsync(source, Config(), checkpoint);
        Assert.Equal(result.DataJson, again.DataJson);
        var request = Assert.Single(client.Calls);
        Assert.Equal("full", request.User["coverage"]!.GetValue<string>());
        Assert.DoesNotContain("<style>", request.System);
        Assert.Null(request.User["batches"]);
        Assert.Null(request.User["facts"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("企业微信-会议")]
    public async Task Whole_meeting_saves_a_topic_title_when_the_model_omits_a_specific_title(string? modelTitle)
    {
        const string topic = "接口配置评审";
        var source = MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "本周要评审接口配置。", 0, true)])
            with { RecordingName = "企业微信-会议" };
        var client = new FixtureClient
        {
            ConfigureFacts = (_, fact) =>
            {
                fact["title"] = modelTitle;
                fact["topics"]![0]!["title"] = topic;
            }
        };

        var result = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());

        Assert.Single(client.Calls);
        Assert.Equal(topic, result.Auxiliary.Title);
        Assert.Equal(topic, ApprovedMinutesTemplate.ParseData(result.DataJson)["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task Whole_request_includes_names_and_aliases_and_keeps_source_spelling_for_the_owner()
    {
        var person = new PersonProfile(Guid.NewGuid(), "顾明轩", 0, null) { AliasText = "顾明轩\n明轩\n明宣" };
        var line = MinutesTemplateTests.Line("L001", "明宣下周提交合成清单。", 0, true);
        var other = new PersonProfile(Guid.NewGuid(), "无关参会者", 0, null) { AliasText = "名单外别名" };
        var source = MinutesTemplateTests.Source([line]) with { PersonRoster = MeetingPersonNames.Roster([person, other], person.Id) };
        var client = new FixtureClient
        {
            ConfigureFacts = (_, facts) => facts["tasks"] = new JsonArray(TaskFact("T1", "提交合成清单", "assigned", "L001", "顾明轩"))
        };

        var output = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());
        var call = Assert.Single(client.Calls);
        var roster = Assert.Single(call.User["people"]!.AsArray())!;
        Assert.Equal("顾明轩", roster["name"]!.GetValue<string>());
        Assert.Equal("明宣", Assert.Single(roster["aliases"]!.AsArray())!.GetValue<string>());
        Assert.DoesNotContain(other.Name, call.User.ToString());
        Assert.DoesNotContain("名单外别名", call.User.ToString());
        Assert.Equal(line.Text, call.User["lines"]![0]![5]!.GetValue<string>());
        var owner = Assert.Single(output.Auxiliary.ActionEvidence!);
        Assert.Equal("顾明轩", owner.Owner);
        Assert.Equal("明宣", owner.OwnerSourceSpelling);
        Assert.Equal(["L001"], owner.LineIds);
    }

    [Fact]
    public async Task Whole_input_keeps_exact_transcript_timing_and_remaps_all_short_references()
    {
        var lines = Enumerable.Range(1, 36).Select(i => MinutesTemplateTests.Line($"L{i:000}",
            $"第{i}条真实原句，条件仍需确认。", i * 1000, i % 2 == 0) with
            { Id = Guid.NewGuid().ToString("N"), ChunkIndex = i / 8 }).ToArray();
        var source = MinutesTemplateTests.Source(lines) with { SplitForParallelExtraction = true };
        var client = new FixtureClient { EmptyExtractQuotes = true };
        var result = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());

        var request = Assert.Single(client.Calls).User;
        Assert.Equal(["id", "start_ms", "end_ms", "speaker_identity", "identity", "text"],
            request["line_fields"]!.AsArray().Select(field => field!.GetValue<string>()));
        var posted = request["lines"]!.AsArray();
        Assert.Equal(lines.Select(line => line.Text), posted.Select(line => line![5]!.GetValue<string>()));
        Assert.Equal(lines.Select(line => line.ReliableTiming ? line.StartMs : null), posted.Select(line => line![1]?.GetValue<long>()));
        Assert.Equal(lines.Select(line => line.ReliableTiming ? line.EndMs : null), posted.Select(line => line![2]?.GetValue<long>()));
        Assert.Equal(Enumerable.Range(1, 36).Select(i => $"L{i:000}"), posted.Select(line => line![0]!.GetValue<string>()));
        Assert.Equal(lines.Select(line => line.Id), Assert.Single(result.Auxiliary.Highlights).LineIds);
    }

    [Fact]
    public async Task Default_budget_fits_297_lines_across_multiple_recording_chunks()
    {
        var lines = Enumerable.Range(1, 297).Select(index => MinutesTemplateTests.Line($"L{index:000}",
            "实施条件需要在当前版本中逐项核对。以录音中明确说明的范围为准。", index * 3000L, true) with
            { Id = index.ToString("x32"), ChunkIndex = index / 50, SpeakerIdentity = $"chunk:{index / 50}:speaker:{index % 2}" }).ToArray();
        var source = MinutesTemplateTests.Source(lines) with { SplitForParallelExtraction = true };
        var client = new FixtureClient();
        var settings = new AppSettings { TextApiBaseUrl = "https://synthetic.invalid/v1", TextApiModel = "fixture" };
        var config = TextApiConfiguration.From(settings);

        await new MinutesGenerator(client).GenerateAsync(source, config, new Checkpoint());

        var request = Assert.Single(client.Calls);
        Assert.Equal(lines.Length, request.User["lines"]!.AsArray().Count);
        Assert.True(request.System.Length + request.UserText.Length + 128 <= config.InputCharacterLimit);
    }

    [Fact]
    public async Task Explicit_partial_source_uses_one_request_and_preserves_partial_coverage()
    {
        var source = MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "这里只是会议节选。")]) with { IsComplete = false };
        var client = new FixtureClient();
        await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());

        Assert.Equal("partial", Assert.Single(client.Calls).User["coverage"]!.GetValue<string>());
    }

    [Fact]
    public async Task Saved_whole_meeting_response_is_reused_after_durable_reopen()
    {
        var root = Path.Combine(Path.GetTempPath(), "minutes-whole-meeting-reuse-" + Guid.NewGuid());
        try
        {
            var source = MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "后段明确撤回发送安排。")]);
            var repository = new MeetingMinutesRepository(new AppPaths(root));
            repository.Initialize();
            var client = new FixtureClient();
            var generator = new MinutesGenerator(client);
            var job = repository.EnsureJob(new(Guid.NewGuid(), MinutesJobKind.Meeting, source.MeetingId.ToString(), "paid-whole-reuse",
                MinutesJobState.Queued, source.InputVersion, "config", generator.TemplateVersion, "{}", "{}", DateTimeOffset.UtcNow));
            var original = await generator.GenerateAsync(source, Config(), new DurableGenerationCheckpoint(repository, job.Id));
            var paid = repository.GetStep(job.Id, "extract-0001")!;
            Assert.Equal(CheckpointState.ResponseSaved, paid.State);
            Assert.Single(client.Calls);

            var reopened = new MeetingMinutesRepository(new AppPaths(root));
            reopened.Initialize();
            var resumed = new FixtureClient();
            var replay = await new MinutesGenerator(resumed).GenerateAsync(source, Config(), new DurableGenerationCheckpoint(reopened, job.Id));

            Assert.Empty(resumed.Calls);
            Assert.Equal(original.DataJson, replay.DataJson);
            Assert.Equal(paid, reopened.GetStep(job.Id, "extract-0001"));
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Whole_meeting_rejects_oversize_transcript_before_any_checkpoint_or_network_request()
    {
        var original = "首部" + string.Concat(Enumerable.Repeat("接口😀条件与撤回", 2500)) + new string('界', 9000) + "完整尾部";
        var source = MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", original)]);
        var client = new FixtureClient();
        var checkpoint = new Checkpoint();

        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() =>
            new MinutesGenerator(client).GenerateAsync(source, Config(14000), checkpoint));

        Assert.Contains("需要", failure.Message);
        Assert.Contains(14000.ToString("N0"), failure.Message);
        Assert.Contains("整场转写", failure.Message);
        Assert.Empty(checkpoint.Keys);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Fabricated_evidence_is_rejected_before_local_rendering()
    {
        var client = new FixtureClient { InventQuote = true };
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => new MinutesGenerator(client).GenerateAsync(
            MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "尚待评估。")]), Config(), new Checkpoint()));
        Assert.True(failure.InvalidResponse); Assert.Equal("extract-0001", failure.StepKey); Assert.Single(client.Calls);
    }

    [Fact]
    public async Task Fact_transport_limits_task_categories_without_changing_the_standalone_template()
    {
        var assembly = typeof(MinutesGenerator).Assembly;
        using var stream = assembly.GetManifestResourceStream(assembly.GetManifestResourceNames().Single(name => name.EndsWith("meeting.system.txt", StringComparison.Ordinal)))!;
        using var memory = new MemoryStream(); stream.CopyTo(memory);
        var bytes = memory.ToArray();
        Assert.Equal("cf69aa17ce969dffcab5e98edfbe413fb2eded113f432e7f02a55d18926c712a", Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
        var client = new FixtureClient { EmptyExtractQuotes = true };
        var generator = new MinutesGenerator(client);
        await generator.GenerateAsync(MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "只是待评估。")]), Config(), new Checkpoint());
        Assert.Contains("<mine | waiting | team | unassigned>", Encoding.UTF8.GetString(bytes));
        var prompt = Assert.Single(client.Calls).System;
        Assert.Contains("<assigned | requested>", prompt);
        Assert.Contains("<team | unassigned>", prompt);
        Assert.DoesNotContain("mine", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("waiting", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("self", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("整场证据传输适配 whole-meeting-evidence-v12", prompt);
        Assert.Contains("evidence 只返回从当前输入逐字复制的行号字符串数组", prompt);
        Assert.Contains("取消独立待确认事项字段", prompt);
        Assert.EndsWith("/whole-meeting-evidence-v12", generator.TemplateVersion);
        const string previous = ApprovedMinutesTemplate.Version + "/whole-meeting-evidence-v11";
        Assert.True(MinutesGenerator.HasSpeakerCodes(previous));
        Assert.True(MinutesGenerator.RequiresConfirmedSpeakerNames(previous));
        Assert.NotEqual(ApprovedMinutesTemplate.Version, generator.TemplateVersion);
        Assert.True(MinutesGenerator.HasSpeakerCodes(MinutesGenerator.PreviousSpeakerCodeTemplateVersion));
        Assert.True(MinutesGenerator.RequiresConfirmedSpeakerNames(MinutesGenerator.PreviousSpeakerCodeTemplateVersion));
        Assert.True(MinutesGenerator.HasSpeakerCodes(MinutesGenerator.PriorEvidenceTemplateVersion));
        Assert.True(MinutesGenerator.RequiresConfirmedSpeakerNames(MinutesGenerator.PriorEvidenceTemplateVersion));
        Assert.True(MinutesGenerator.RequiresConfirmedSpeakerNames(generator.TemplateVersion));
    }

    [Theory]
    [InlineData("mine")]
    [InlineData(" Waiting ")]
    public async Task Personal_directions_keep_confirmed_and_anonymous_commitments_with_original_evidence(string direction)
    {
        const string person = "person:12345678111122223333444444444444";
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "如果资料齐全，我负责周五提交清单。", speaker: "李工")
                with { Id = "original-1", Identity = "Manual", SpeakerIdentity = person },
            MinutesTemplateTests.Line("L002", "我负责复核清单。")
                with { Id = "original-2", Identity = "Unknown", SpeakerIdentity = "chunk:2" }
        ]);
        var client = new FixtureClient
        {
            ConfigureFacts = (_, facts) =>
            {
                var submit = TaskFact("T1", "提交清单", " Assigned ", "L001", "S01");
                submit["direction"] = direction;
                submit["condition"] = "资料齐全";
                submit["due"] = new JsonObject { ["raw"] = "周五", ["strength"] = "firm" };
                var review = TaskFact("T2", "复核清单", "assigned", "L002");
                review["direction"] = direction;
                facts["tasks"] = new JsonArray(submit, review);
            }
        };

        var result = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());

        Assert.Single(client.Calls);
        var actions = result.Auxiliary.ActionEvidence!;
        Assert.Equal(2, actions.Count);
        Assert.All(actions, action => Assert.Equal("assigned", action.Assignment));
        var submit = Assert.Single(actions, action => action.Action == "提交清单");
        Assert.Equal("李工", submit.Owner);
        Assert.Equal(person, submit.OwnerIdentity);
        Assert.Equal("资料齐全", submit.Condition);
        Assert.Equal("周五", submit.DueRaw);
        Assert.Equal("firm", submit.DueStrength);
        Assert.Equal(["original-1"], submit.LineIds);
        var review = Assert.Single(actions, action => action.Action == "复核清单");
        Assert.Null(review.Owner);
        Assert.Null(review.OwnerIdentity);
        Assert.Equal(["original-2"], review.LineIds);
    }

    [Theory]
    [InlineData("requested", "waiting")]
    [InlineData("unassigned", "unassigned")]
    [InlineData(" REQUESTED ", " UnAssigned ")]
    public async Task Unaccepted_request_keeps_the_addressee_without_inventing_an_owner(string assignment, string direction)
    {
        var source = MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "请周工把截图发到群里。")]);
        var client = new FixtureClient
        {
            ConfigureFacts = (_, facts) =>
            {
                var task = TaskFact("T1", "把截图发到群里", assignment, "L001");
                task["direction"] = direction;
                task["requested_from"] = "周工";
                task["recipient"] = "群里";
                facts["tasks"] = new JsonArray(task);
            }
        };
        var result = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());

        Assert.Single(client.Calls);
        var request = Assert.Single(result.Auxiliary.ActionEvidence!);
        Assert.Equal("requested", request.Assignment);
        Assert.Equal("周工", request.RequestedFrom);
        Assert.Equal("群里", request.Recipient);
        Assert.Null(request.Owner);
        Assert.Equal(["L001"], request.LineIds);
        Assert.Contains("待落实 · 把截图发到群里", result.PlainText);
    }

    [Theory]
    [InlineData("waiting")]
    [InlineData("unassigned")]
    public async Task Routing_repair_does_not_move_an_explicit_assignment_to_a_different_speaker(string direction)
    {
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "我负责接口，周工负责复核清单。", speaker: "李工")
                with { Identity = "Manual", SpeakerIdentity = "person:12345678111122223333444444444444" }
        ]);
        var client = new FixtureClient
        {
            ConfigureFacts = (_, facts) =>
            {
                var task = TaskFact("T1", "复核清单", "assigned", "L001", "周工");
                task["direction"] = direction;
                facts["tasks"] = new JsonArray(task);
            }
        };
        var result = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());
        Assert.Single(client.Calls);
        var action = Assert.Single(result.Auxiliary.ActionEvidence!);
        Assert.Equal("周工", action.Owner);
        Assert.Null(action.OwnerIdentity);
        Assert.Equal("assigned", action.Assignment);
    }

    [Theory]
    [InlineData("会议决定由周工负责提交清单。", "unassigned", "unassigned")]
    [InlineData("我负责提交清单。", "unassigned", "unassigned")]
    [InlineData("请周工提交清单。", "requested", "mine")]
    [InlineData("请周工提交清单。", "assigned", "unassigned")]
    [InlineData("我负责提交清单。", "requested", "waiting")]
    [InlineData("我负责接口，周工负责复核清单。", "assigned", "waiting")]
    [InlineData("我负责接口，周工负责复核清单。", "assigned", "team")]
    public async Task Conflicting_evidence_is_not_silently_reclassified(string text, string assignment, string direction)
    {
        var client = new FixtureClient
        {
            ConfigureFacts = (_, facts) =>
            {
                var task = TaskFact("T2", text.Contains("复核") ? "复核清单" : "提交清单", assignment, "L001");
                task["direction"] = direction;
                facts["tasks"] = new JsonArray(task);
            }
        };
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() => new MinutesGenerator(client).GenerateAsync(
            MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", text)]), Config(), new Checkpoint()));
        Assert.Contains("T2", error.Message);
        Assert.Equal(2, client.Calls.Count);
    }

    [Theory]
    [InlineData("assignment")]
    [InlineData("direction")]
    [InlineData("owner")]
    public async Task Unresolved_task_conflict_retries_once_and_reports_only_task_and_field(string field)
    {
        const string privateValue = "私有模型返回内容";
        var source = MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "请会后提交清单。")]);
        var client = new FixtureClient
        {
            ConfigureFacts = (_, facts) =>
            {
                var task = TaskFact("T7", "提交清单", "requested", "L001");
                task["direction"] = "unassigned";
                task[field] = privateValue;
                facts["tasks"] = new JsonArray(task);
            }
        };
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() =>
            new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint()));

        Assert.Equal(2, client.Calls.Count);
        Assert.True(error.InvalidResponse);
        Assert.False(error.Uncertain);
        Assert.Contains("T7", error.Message);
        Assert.Contains(field, error.Message);
        Assert.Contains("重试", error.Message);
        Assert.DoesNotContain(privateValue, error.Message);
        Assert.DoesNotContain(privateValue, client.Calls[1].System);
        Assert.Equal(client.Calls[0].UserText, client.Calls[1].UserText);
    }

    [Fact]
    public async Task Cancellation_after_classification_error_prevents_another_request()
    {
        using var cancel = new CancellationTokenSource();
        var source = MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "请会后提交清单。")]);
        var client = new FixtureClient
        {
            ConfigureFacts = (_, facts) =>
            {
                facts["tasks"] = new JsonArray(TaskFact("T1", "提交清单", "invalid", "L001"));
                cancel.Cancel();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint(), ct: cancel.Token));
        Assert.Single(client.Calls);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("uncertain")]
    [InlineData("invalid")]
    public async Task Classification_retry_is_never_resent_on_durable_reopen(string outcome)
    {
        var root = Path.Combine(Path.GetTempPath(), "minutes-task-retry-" + Guid.NewGuid());
        try
        {
            var source = MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "请会后提交清单。")]);
            var attempt = 0;
            var client = new FixtureClient
            {
                ConfigureFacts = (_, facts) =>
                {
                    if (++attempt == 2 && outcome == "uncertain") throw new GenerationFailureException("请求超时", uncertain: true);
                    facts["tasks"] = new JsonArray(TaskFact("T1", "提交清单",
                        attempt == 1 || outcome == "invalid" ? "invalid" : "requested", "L001"));
                }
            };
            var generator = new MinutesGenerator(client);
            var repository = new MeetingMinutesRepository(new AppPaths(root));
            repository.Initialize();
            var job = repository.EnsureJob(new(Guid.NewGuid(), MinutesJobKind.Meeting, source.MeetingId.ToString(), "task-retry",
                MinutesJobState.Queued, source.InputVersion, "config", generator.TemplateVersion, "{}", "{}", DateTimeOffset.UtcNow));
            async Task<string?> Run(MinutesGenerator current, MeetingMinutesRepository store)
            {
                var generation = current.GenerateAsync(source, Config(), new DurableGenerationCheckpoint(store, job.Id));
                if (outcome != "success")
                {
                    var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => generation);
                    Assert.Equal(outcome == "uncertain", failure.Uncertain);
                    if (outcome == "invalid") Assert.Contains("T1", failure.Message);
                    return null;
                }
                var result = await generation;
                Assert.Equal("requested", Assert.Single(result.Auxiliary.ActionEvidence!).Assignment);
                return result.DataJson;
            }

            var original = await Run(generator, repository);
            Assert.Equal(2, client.Calls.Count);
            var reopened = new MeetingMinutesRepository(new AppPaths(root));
            reopened.Initialize();
            var resumed = new FixtureClient();
            Assert.Equal(original, await Run(new MinutesGenerator(resumed), reopened));
            Assert.Empty(resumed.Calls);
            if (outcome == "invalid")
            {
                reopened.SetJobState(job.Id, MinutesJobState.Failed, "invalid");
                reopened.RetryJob(job.Id);
                await new MinutesGenerator(resumed).GenerateAsync(source, Config(), new DurableGenerationCheckpoint(reopened, job.Id));
                Assert.Single(resumed.Calls);
            }
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("L999")]
    [InlineData("")]
    public async Task Empty_quote_cannot_repair_an_unknown_or_empty_reference(string reference)
    {
        var client = new FixtureClient { EmptyExtractQuotes = true, OverrideEvidenceRef = reference };
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => new MinutesGenerator(client).GenerateAsync(
            MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "真实原句。")]), Config(), new Checkpoint()));
        Assert.True(failure.InvalidResponse); Assert.Equal("extract-0001", failure.StepKey); Assert.Single(client.Calls);
    }

    [Fact]
    public async Task Nonempty_quote_joining_separate_speakers_is_rejected_without_repair()
    {
        var client = new FixtureClient { CrossSpeakerQuote = true };
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "我负责发送。", speaker: "甲") with { SpeakerIdentity = "person:first" },
            MinutesTemplateTests.Line("L002", "我负责审核。", speaker: "乙") with { SpeakerIdentity = "person:second" }
        ]);
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint()));
        Assert.True(failure.InvalidResponse); Assert.Equal("extract-0001", failure.StepKey); Assert.Single(client.Calls);
    }

    [Fact]
    public async Task Mixed_proofs_preserve_the_exact_source_quote_and_keep_only_grounded_facts_after_one_whole_request()
    {
        const string originalQuote = "确认（版本 1.2），\t周四提交。";
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "双方" + originalQuote) with { Id = "actual-first" },
            MinutesTemplateTests.Line("L002", "李工负责复核清单。") with { Id = "actual-second" },
            MinutesTemplateTests.Line("L003", "暂不对外发送，清单仅内部核对。") with { Id = "actual-third" },
            MinutesTemplateTests.Line("L004", "识别疑点") with { Id = "actual-doubt", RecognitionWarning = "听辨不清" }
        ]);
        var client = new FixtureClient
        {
            ConfigureFacts = (_, facts) =>
            {
                facts["title"] = "对外发送获准";
                facts["overview"] = "对外发送获准";
                facts["topics"] = new JsonArray(
                    new JsonObject { ["id"] = "P1", ["title"] = "对外发送获准", ["refs"] = new JsonArray("L999", "L004") },
                    new JsonObject { ["id"] = "P2", ["title"] = "对外发送获准", ["refs"] = new JsonArray("L003") });
                facts["items"] = new JsonArray(
                    new JsonObject
                    {
                        ["id"] = "I1", ["topic_id"] = "P1", ["kind"] = "decision", ["text"] = "确认版本后于周四提交。",
                        ["evidence"] = new JsonArray(new JsonObject { ["ref"] = "L001", ["quote"] = "确 认(版本 1.2), 周四提交." })
                    },
                    new JsonObject
                    {
                        ["id"] = "I2", ["topic_id"] = "P1", ["kind"] = "decision", ["text"] = "对外发送获准",
                        ["evidence"] = new JsonArray("L002", new JsonObject { ["ref"] = "L003", ["quote"] = "允许对外发送清单。" })
                    });
                var task = TaskFact("T1", "复核清单", "assigned", "L002", "李工");
                var dropped = TaskFact("T2", "外发清单", "requested", "L002");
                dropped["topic_id"] = "P2";
                dropped["evidence"]!.AsArray().Add("L888");
                facts["tasks"] = new JsonArray(task, dropped);
            }
        };
        var checkpoint = new Checkpoint();

        var artifact = await new MinutesGenerator(client).GenerateAsync(source, Config(), checkpoint);

        Assert.Single(client.Calls);
        Assert.Equal(["extract-0001"], checkpoint.Keys);
        Assert.Equal(["actual-first"], Assert.Single(artifact.Auxiliary.DecisionEvidence!).LineIds);
        Assert.Equal(["actual-second"], Assert.Single(artifact.Auxiliary.ActionEvidence!).LineIds);
        var rendered = ApprovedMinutesTemplate.ParseData(artifact.DataJson);
        Assert.Equal(originalQuote, Assert.Single(rendered["quotes"]!.AsArray())!["text"]!.GetValue<string>());
        var topic = Assert.Single(rendered["topics"]!.AsArray());
        Assert.Equal("相关讨论", topic!["title"]!.GetValue<string>());
        Assert.DoesNotContain("对外发送获准", artifact.PlainText);
        Assert.DoesNotContain("外发清单", artifact.PlainText);
        Assert.DoesNotContain("对外发送获准", artifact.Auxiliary.Summary);
    }

    [Theory]
    [InlineData("不，发新版，周四通知。", "不发新版，周四通知。")]
    [InlineData("测试版本 1。 2 暂缓发布。", "测试版本 1.2 暂缓发布。")]
    [InlineData("测试版本 1. 2 暂缓发布。", "测试版本 1.2 暂缓发布。")]
    [InlineData("接口 A B 待评估。", "接口 AB 待评估。")]
    [InlineData("改由李工负责。", "改由王工负责。")]
    public async Task Meaning_changes_in_sole_evidence_are_rejected_without_substituting_the_full_line(string line, string quote)
    {
        var client = new FixtureClient
        {
            ConfigureFacts = (_, facts) => facts["items"]![0]!["evidence"] =
                new JsonArray(new JsonObject { ["ref"] = "L001", ["quote"] = quote })
        };
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => new MinutesGenerator(client).GenerateAsync(
            MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", line)]), Config(), new Checkpoint()));
        Assert.True(failure.InvalidResponse);
        Assert.Contains("没有可回查的逐字原句", failure.Message);
        Assert.Equal("extract-0001", failure.StepKey);
        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task An_unsupported_overview_without_any_facts_cannot_publish_minutes()
    {
        var client = new FixtureClient
        {
            ConfigureFacts = (_, facts) =>
            {
                facts["items"] = new JsonArray();
                facts["topics"] = new JsonArray();
                facts["overview"] = "对外发送获准";
            }
        };
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => new MinutesGenerator(client).GenerateAsync(
            MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "暂不外发。")]), Config(), new Checkpoint()));
        Assert.True(failure.InvalidResponse);
        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task One_request_preserves_both_an_early_decision_and_a_late_conditional_commitment()
    {
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "双方决定保持 SDK 版本一致。", 1000, true),
            MinutesTemplateTests.Line("L002", "如果仪表方案仍未定，我会另立课题跟进。", 1_192_720, true, "陈工")
                with { ChunkIndex = 5, Identity = "Suggested", SpeakerIdentity = "person:12345678111122223333444444444444" }
        ]) with { SplitForParallelExtraction = true };
        var client = new FixtureClient
        {
            ConfigureFacts = (_, fact) =>
            {
                fact["topics"] = new JsonArray(new JsonObject { ["id"] = "P1", ["title"] = "SDK 版本", ["refs"] = new JsonArray("L001") },
                    new JsonObject { ["id"] = "P2", ["title"] = "仪表方案", ["refs"] = new JsonArray("L002") });
                fact["items"] = new JsonArray(new JsonObject { ["id"] = "I1", ["topic_id"] = "P1", ["kind"] = "decision",
                    ["text"] = "保持 SDK 版本一致。", ["evidence"] = new JsonArray("L001") });
                var task = TaskFact("T1", "另立课题跟进", "assigned", "L002", "陈工（陈工，身份待确认）");
                task["topic_id"] = "P2";
                fact["tasks"] = new JsonArray(task);
            }
        };
        var result = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());

        Assert.False(result.IsProvisional);
        Assert.Equal(["L001"], Assert.Single(result.Auxiliary.DecisionEvidence!).LineIds);
        var action = Assert.Single(result.Auxiliary.ActionEvidence!);
        Assert.Equal(["L002"], action.LineIds);
        Assert.Null(action.Owner);
        Assert.Equal("assigned", action.Assignment);
        Assert.Equal("仪表方案仍未定", action.Condition);
        Assert.Null(action.OwnerIdentity);
        Assert.DoesNotContain("陈工（陈工", result.PlainText);
        Assert.Contains("另立课题跟进；条件：仪表方案仍未定", result.PlainText);
        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task Identical_wording_in_distinct_topics_retains_each_decision_and_action_with_its_own_evidence()
    {
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "接口 A 保留当前配置。请复核默认参数。"),
            MinutesTemplateTests.Line("L002", "接口 B 保留当前配置。请复核默认参数。")
        ]);
        var client = new FixtureClient
        {
            ConfigureFacts = (_, fact) =>
            {
                fact["topics"] = new JsonArray(
                    new JsonObject { ["id"] = "P1", ["title"] = "接口 A", ["refs"] = new JsonArray("L001") },
                    new JsonObject { ["id"] = "P2", ["title"] = "接口 B", ["refs"] = new JsonArray("L002") });
                fact["items"] = new JsonArray(
                    new JsonObject { ["id"] = "I1", ["topic_id"] = "P1", ["kind"] = "decision", ["text"] = "保留当前配置", ["evidence"] = new JsonArray("L001") },
                    new JsonObject { ["id"] = "I2", ["topic_id"] = "P2", ["kind"] = "decision", ["text"] = "保留当前配置", ["evidence"] = new JsonArray("L002") });
                var second = TaskFact("T2", "复核默认参数", "requested", "L002");
                second["topic_id"] = "P2";
                fact["tasks"] = new JsonArray(TaskFact("T1", "复核默认参数", "requested", "L001"), second);
            }
        };

        var result = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());

        Assert.Equal(["L001", "L002"], result.Auxiliary.DecisionEvidence!.Select(decision => Assert.Single(decision.LineIds)));
        Assert.Equal(["L001", "L002"], result.Auxiliary.ActionEvidence!.Select(action => Assert.Single(action.LineIds)));
        var data = ApprovedMinutesTemplate.ParseData(result.DataJson);
        Assert.Equal(["接口 A", "接口 B"], data["topics"]!.AsArray().Select(topic => topic!["title"]!.GetValue<string>()));
        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task Scoped_report_same_name_owners_conditions_and_distinct_deliveries_retain_their_source()
    {
        const string confirmed = "person:12345678111122223333444444444444";
        const string suggested = "person:43215678111122223333444444444444";
        const string recipient = "person:87654321111122223333444444444444";
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "就针对 PAB 软开关的开发文档。", 0, true, "周工") with { Identity = "Manual", SpeakerIdentity = confirmed },
            MinutesTemplateTests.Line("L002", "针对这个功能，我们就是不做功能安全，正常功能会有开发文档。", 600, true, "周工")
                with { Identity = "Manual", SpeakerIdentity = confirmed },
            MinutesTemplateTests.Line("L003", "我拉一下产品。", 1200, true, "周工") with { Identity = "Suggested", SpeakerIdentity = suggested },
            MinutesTemplateTests.Line("L004", "如果接口资料确认，我先跟产品确认，争取明天下午定下来。", 2400, true, "周工")
                with { Identity = "Manual", SpeakerIdentity = confirmed },
            MinutesTemplateTests.Line("L005", "你把链接加截图发到群里。", 3000, true, "周工") with { Identity = "Suggested", SpeakerIdentity = suggested },
            MinutesTemplateTests.Line("L006", "我把链接直接发给郑工吧。", 4200, true, "周工") with { Identity = "Manual", SpeakerIdentity = confirmed },
            MinutesTemplateTests.Line("L007", "需要再核对交互。", 4800, true, "郑工") with { Identity = "Manual", SpeakerIdentity = recipient }
        ], start: new DateTimeOffset(2026, 11, 17, 15, 59, 59, TimeSpan.Zero));
        var client = new FixtureClient
        {
            ConfigureFacts = (_, fact) =>
            {
                var decision = fact["items"]![0]!.AsObject();
                decision["kind"] = "decision";
                decision["text"] = "会上决定针对 PAB 功能不做功能安全。";
                decision["evidence"] = new JsonArray("L002");
                var product = TaskFact("T2", "与产品确认接口资料", "assigned", "L004");
                product["due"] = new JsonObject { ["raw"] = "明天下午", ["value"] = "2026-11-18", ["strength"] = "firm" };
                var screenshot = TaskFact("T3", "把截图发到群里", "requested", "L005");
                screenshot["recipient"] = "群里";
                var link = TaskFact("T4", "发送链接", "assigned", "L006", "S01");
                link["recipient"] = "郑工";
                fact["tasks"] = new JsonArray(TaskFact("T1", "联系产品", "assigned", "L003", "周工（周工，身份待确认）"),
                    product, screenshot, link);
            }
        };
        var result = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());

        Assert.Single(client.Calls);
        Assert.Empty(result.Auxiliary.DecisionEvidence!);
        Assert.DoesNotContain("会上决定针对 PAB 功能", result.PlainText);
        Assert.Contains("PAB 软开关的开发文档", result.PlainText);
        Assert.Contains("待落实 · 把截图发到群里", result.PlainText);
        var actions = result.Auxiliary.ActionEvidence!;
        var contact = Assert.Single(actions, action => action.LineIds.SequenceEqual(["L003"]));
        Assert.Null(contact.Owner);
        Assert.Equal("assigned", contact.Assignment);
        Assert.Null(contact.OwnerIdentity);
        var confirm = Assert.Single(actions, action => action.LineIds.SequenceEqual(["L004"]));
        Assert.Equal("周工", confirm.Owner);
        Assert.Equal(confirmed, confirm.OwnerIdentity);
        Assert.Equal("接口资料确认", confirm.Condition);
        Assert.Equal("争取明天下午", confirm.DueRaw);
        Assert.Equal("2026-11-19", confirm.DueValue);
        Assert.Equal("target", confirm.DueStrength);
        var request = Assert.Single(actions, action => action.Assignment == "requested");
        Assert.Equal("群里", request.Recipient);
        Assert.Null(request.Owner);
        Assert.Equal(recipient, Assert.Single(actions, action => action.Action == "发送链接").RecipientIdentity);
    }

    [Fact]
    public async Task Editing_an_action_or_removing_a_decision_prunes_only_their_automatic_evidence()
    {
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "我们决定保留现有配置。"),
            MinutesTemplateTests.Line("L002", "我负责发送清单。"),
            MinutesTemplateTests.Line("L003", "请把截图同步到群里。")
        ]);
        var client = new FixtureClient
        {
            ConfigureFacts = (_, fact) =>
            {
                fact["items"]![0]!["kind"] = "decision";
                fact["items"]![0]!["text"] = "保留现有配置";
                fact["items"]![0]!["evidence"] = new JsonArray("L001");
                fact["tasks"] = new JsonArray(TaskFact("T1", "发送清单", "assigned", "L002"),
                    TaskFact("T2", "同步截图", "requested", "L003"));
            }
        };
        var original = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());
        var data = ApprovedMinutesTemplate.ParseData(original.DataJson);
        data["actions"]![0]!["task"] = "修订清单";
        data["decisions"]!.AsArray().Clear();
        var edited = MinutesPresentation.KeepUnchangedEvidence(original,
            ApprovedMinutesTemplate.Rebuild(data.ToJsonString(), source, original.Auxiliary));

        Assert.Empty(edited.Auxiliary.DecisionEvidence!);
        var unchanged = Assert.Single(edited.Auxiliary.ActionEvidence!);
        Assert.Equal("同步截图", unchanged.Action);
        Assert.Equal(["L003"], unchanged.LineIds);
        Assert.Equal(2, original.Auxiliary.ActionEvidence!.Count);
        Assert.Single(original.Auxiliary.DecisionEvidence!);
    }

    private static JsonObject TaskFact(string id, string action, string assignment, string reference, string? owner = null) => new()
    {
        ["id"] = id, ["topic_id"] = "P1", ["action"] = action, ["assignment"] = assignment,
        ["owner"] = owner, ["evidence"] = new JsonArray(reference)
    };

    private static JsonObject Item(string id, string kind, string text, string reference) => new()
    { ["id"] = id, ["topic_id"] = "P1", ["kind"] = kind, ["text"] = text, ["evidence"] = new JsonArray(reference) };

    [Fact]
    public async Task Whole_request_contains_revisions_and_keeps_the_latest_evidence_backed_assignment()
    {
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "最初请张工周四提交接口方案。"),
            MinutesTemplateTests.Line("L002", "调整为李工周五提交修订后的接口方案。") with { ChunkIndex = 1 }
        ]) with { SplitForParallelExtraction = true };
        var client = new FixtureClient
        {
            ConfigureFacts = (_, facts) =>
            {
                var task = TaskFact("T1", "提交修订后的接口方案", "assigned", "L001", "李工");
                task["evidence"]!.AsArray().Add("L002");
                task["due"] = new JsonObject { ["raw"] = "周五" };
                facts["tasks"] = new JsonArray(task);
            }
        };
        var result = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());
        var request = Assert.Single(client.Calls);
        Assert.Equal(source.Lines.Select(line => line.Text),
            request.User["lines"]!.AsArray().Select(line => line![5]!.GetValue<string>()));
        var action = Assert.Single(result.Auxiliary.ActionEvidence!);
        Assert.Equal("李工", action.Owner);
        Assert.Equal("周五", action.DueRaw);
        Assert.Equal(["L001", "L002"], action.LineIds);
    }

    [Fact]
    public async Task Legacy_uncertainty_payloads_become_topic_details_without_a_separate_column()
    {
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "已提交评估报告。"),
            MinutesTemplateTests.Line("L002", "接口版本待核对。"),
            MinutesTemplateTests.Line("L003", "版本和升级条件还待确认。")
        ]);
        var client = new FixtureClient
        {
            ConfigureFacts = (_, facts) =>
            {
                facts["uncertainties"] = new JsonArray(new JsonObject { ["text"] = "确认升级条件", ["refs"] = new JsonArray("L003") });
            }
        };
        var artifact = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());

        Assert.Single(client.Calls);
        Assert.Contains("确认升级条件", artifact.PlainText);
        Assert.DoesNotContain("待确认事项", artifact.PlainText);
        Assert.Empty(artifact.Auxiliary.Questions);
    }

    [Fact]
    public async Task Speaker_metadata_is_omitted_while_unnamed_commitments_and_explicit_open_work_remain()
    {
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "我们决定继续采用 B 方案。") with { Identity = "Unknown", SpeakerIdentity = "chunk:0:speaker:0" },
            MinutesTemplateTests.Line("L002", "我会在周五提交清单。") with { Identity = "Unknown", SpeakerIdentity = "chunk:0:speaker:1" },
            MinutesTemplateTests.Line("L003", "谁来负责回归验收。") with { Identity = "Unknown", SpeakerIdentity = "chunk:0:speaker:1" },
            MinutesTemplateTests.Line("L004", "供应商账号的身份认证机制还待确认。") with { Identity = "Unknown", SpeakerIdentity = "chunk:0:speaker:2" }
        ]);
        var client = new FixtureClient
        {
            ConfigureFacts = (_, fact) =>
            {
                fact["title"] = "待核对发言人姓名";
                fact["overview"] = "继续采用 B 方案，发言人 S02 的身份待确认。";
                fact["topics"]![0]!["title"] = "说话人身份待确认";
                fact["items"] = new JsonArray(
                    Item("I1", "decision", "S01决定继续采用 B 方案。", "L001"),
                    Item("I2", "open", "发言人 S02 的姓名与身份均未确认。", "L002"),
                    Item("I3", "open", "执行人待确认。", "L002"),
                    Item("I4", "open", "负责人待确认。", "L003"),
                    Item("I5", "open", "供应商账号的身份认证机制还待确认。", "L004"));
                var commitment = TaskFact("T1", "周五提交清单", "assigned", "L002", "发言人 S02（身份待确认）");
                commitment["due"] = new JsonObject { ["raw"] = "周五" };
                fact["tasks"] = new JsonArray(commitment, TaskFact("T2", "会后核实 S02 的真实姓名", "requested", "L002"));
                fact["uncertainties"] = new JsonArray(new JsonObject
                {
                    ["text"] = "说话人身份未识别", ["refs"] = new JsonArray("L002")
                });
            }
        };

        var artifact = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());

        var call = Assert.Single(client.Calls);
        Assert.Null(call.User["speakers"]!["S02"]);
        Assert.DoesNotContain("说话人身份待确认", artifact.PlainText);
        Assert.DoesNotContain("核实 S02", artifact.PlainText);
        Assert.DoesNotContain("执行人待确认", artifact.PlainText);
        Assert.DoesNotContain("发言人 S02", artifact.PlainText);
        Assert.DoesNotContain("S01决定", artifact.PlainText);
        Assert.Contains("负责人待确认", artifact.PlainText);
        Assert.Contains("供应商账号的身份认证机制还待确认", artifact.PlainText);
        Assert.Equal("决定继续采用 B 方案。", Assert.Single(artifact.Auxiliary.DecisionEvidence!).Text);
        var task = Assert.Single(artifact.Auxiliary.ActionEvidence!);
        Assert.Equal("assigned", task.Assignment);
        Assert.Null(task.Owner);
        Assert.Null(task.OwnerIdentity);
        Assert.Equal("周五", task.DueRaw);
        Assert.Equal(["L002"], task.LineIds);
        Assert.Equal(["L001"], Assert.Single(artifact.Auxiliary.DecisionEvidence!).LineIds);
    }

    [Fact]
    public async Task Identity_only_response_produces_no_agenda_or_actions_after_the_one_whole_request()
    {
        var client = new FixtureClient
        {
            ConfigureFacts = (_, fact) =>
            {
                fact["title"] = "发言人姓名待核实";
                fact["overview"] = "说话人身份未确认";
                fact["items"] = new JsonArray(Item("I1", "open", "确认说话人身份", "L001"));
                fact["tasks"] = new JsonArray(TaskFact("T1", "补录发言人姓名", "requested", "L001"));
            }
        };
        var result = await new MinutesGenerator(client).GenerateAsync(
            MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "那就先到这。")]), Config(), new Checkpoint());

        Assert.Single(client.Calls);
        Assert.Empty(result.Auxiliary.Highlights);
        Assert.Empty(result.Auxiliary.ActionEvidence!);
        Assert.Empty(ApprovedMinutesTemplate.ParseData(result.DataJson)["topics"]!.AsArray());
        Assert.DoesNotContain("说话人身份", result.PlainText);
    }

    [Fact]
    public async Task New_minutes_bind_discussion_to_confirmed_evidence_and_do_not_promote_acoustic_doubts_or_recipients()
    {
        var reporter = "person:" + Guid.NewGuid().ToString("N");
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "我建议先复测。", speaker: "李工") with { Identity = "Manual", SpeakerIdentity = reporter },
            MinutesTemplateTests.Line("L002", "这个阈值不合适，请把评审结果转给王工。", speaker: "待核对姓名") with
            { Identity = "Suggested", SpeakerIdentity = "person:" + Guid.NewGuid().ToString("N") },
            MinutesTemplateTests.Line("L003", "模糊的八百伏限值。") with { RecognitionWarning = "术语及数值听不清" },
            MinutesTemplateTests.Line("L004", "我已经看过邮件。", speaker: "王工") with { Identity = "Manual", SpeakerIdentity = "person:" + Guid.NewGuid().ToString("N") },
            MinutesTemplateTests.Line("L005", "王工说：‘我会复测。’", speaker: "李工") with { Identity = "Manual", SpeakerIdentity = reporter }
        ]);
        var client = new FixtureClient
        {
            ConfigureFacts = (_, facts) =>
            {
                facts["items"] = new JsonArray(Item("I1", "proposal", "S02建议S01先复测", "L001"),
                    Item("I2", "objection", "待核对姓名指出该阈值不合适。", "L002"),
                    Item("I3", "decision", "阈值定为八百伏。", "L003"),
                    Item("I4", "open", "邮件内容有待确认", "L004"));
                var mail = TaskFact("T1", "转交评审结果", "assigned", "L002", "王工");
                mail["recipient"] = "王工";
                facts["tasks"] = new JsonArray(mail, TaskFact("T2", "实施八百伏限值", "assigned", "L003", "李工"),
                    TaskFact("T3", "补一次复测", "assigned", "L005", "李工"));
            }
        };

        var result = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());

        Assert.Contains("李工表示：“我建议先复测。", result.PlainText);
        Assert.Contains("该阈值不合适", result.PlainText);
        Assert.DoesNotContain("发言人 S02", result.PlainText);
        Assert.DoesNotContain("待核对姓名", result.PlainText);
        Assert.DoesNotContain("八百伏", result.PlainText);
        Assert.DoesNotContain("邮件内容有待确认", result.PlainText);
        var action = Assert.Single(result.Auxiliary.ActionEvidence!, row => row.Action == "转交评审结果");
        Assert.Null(action.Owner);
        Assert.Null(action.OwnerIdentity);
        Assert.Equal("requested", action.Assignment);
        Assert.NotNull(action.RecipientIdentity);
        Assert.Null(Assert.Single(result.Auxiliary.ActionEvidence!, row => row.Action == "补一次复测").OwnerIdentity);
        Assert.DoesNotContain("模糊的八百伏", Assert.Single(client.Calls).UserText);

    }

    [Fact]
    public async Task Solely_unclear_transcript_renders_a_local_notice_without_calling_model()
    {
        var source = MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "疑似某名称") with { RecognitionWarning = "名称听不清" }]);
        var client = new FixtureClient();
        var result = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());
        Assert.Empty(client.Calls);
        Assert.Contains("暂无可核实的会议内容", result.PlainText);
        Assert.Empty(result.Auxiliary.Highlights);
    }

    [Fact]
    public async Task Insufficient_prompt_budget_fails_explicitly_without_request_or_truncation()
    {
        var client = new FixtureClient();
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => new MinutesGenerator(client).GenerateAsync(
            MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", "内容。")]), Config(1100), new Checkpoint()));
        Assert.Contains("容量", failure.Message); Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Day_highlights_only_reference_supplied_meetings_and_known_lines()
    {
        var id = Guid.NewGuid(); var aux = new MeetingAuxiliary("接口", "仍待评估。", [new("I1", "仍待评估。", ["L001"])], [new("U1", "身份待确认。", ["L001"])]);
        var client = new FixtureClient(); var checkpoint = new Checkpoint();
        var day = await new MinutesGenerator(client).GenerateDayAsync(new DateOnly(2026, 11, 17), "Asia/Shanghai", [new(id, "接口", "仍待评估。", aux)], Config(), checkpoint);
        var point = Assert.Single(day.Highlights); Assert.Equal(id, Assert.Single(point.MeetingIds)); Assert.Equal("L001", Assert.Single(point.LineIds![id]));
        Assert.DoesNotContain("remind", client.Calls[0].System, StringComparison.OrdinalIgnoreCase);
        client = new FixtureClient { InventDayMeeting = true };
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => new MinutesGenerator(client).GenerateDayAsync(new DateOnly(2026, 11, 17), "Asia/Shanghai", [new(id, "接口", "仍待评估。", aux)], Config(), new Checkpoint()));
        Assert.True(failure.InvalidResponse); Assert.Equal("day-extract-0001", failure.StepKey);
    }

    [Fact]
    public async Task Day_transport_omits_historical_speaker_metadata_and_keeps_the_manual_body_exact()
    {
        const string metadata = "说话人身份待确认";
        const string manualBody = "人工保留：会上确实约定核对发言人身份以完成合规留档。";
        var automatic = new DayMeetingInput(Guid.NewGuid(), "版本评审", "本次采用版本 B，" + metadata + "。",
            new("版本评审", metadata, [new("I1", "采用版本 B", ["L001"]), new("U1", metadata, ["L002"])], []));
        var manual = new DayMeetingInput(Guid.NewGuid(), "人工记录", "", new("", "", [], []), true, manualBody);
        var client = new FixtureClient();

        var result = await new MinutesGenerator(client).GenerateDayAsync(new(2026, 11, 17), "Asia/Shanghai",
            [automatic, manual], Config(), new Checkpoint());

        Assert.Single(result.Highlights);
        var inputs = Assert.Single(client.Calls).User["meetings"]!.AsArray();
        Assert.Equal("本次采用版本 B", inputs[0]!["summary"]!.GetValue<string>());
        Assert.Single(inputs[0]!["highlights"]!.AsArray());
        Assert.Equal(manualBody, inputs[1]!["current_body"]!.GetValue<string>());
        Assert.Equal(2, automatic.Auxiliary.Highlights.Count);
    }

    [Fact]
    public async Task An_automatic_day_meeting_with_only_identity_metadata_needs_no_text_request()
    {
        const string metadata = "发言人身份待确认";
        var input = new DayMeetingInput(Guid.NewGuid(), metadata, "【部分转写，可能遗漏】" + metadata,
            new(metadata, metadata, [new("I1", metadata, ["L001"])], []));
        var client = new FixtureClient();

        var result = await new MinutesGenerator(client).GenerateDayAsync(new(2026, 11, 17), "Asia/Shanghai",
            [input], Config(), new Checkpoint());

        Assert.Empty(result.Highlights);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Same_name_speakers_keep_separate_codes_in_the_whole_request()
    {
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "我发送清单。", speaker: "周工") with { SpeakerIdentity = "person:first" },
            MinutesTemplateTests.Line("L002", "我审核清单。", speaker: "周工") with { SpeakerIdentity = "person:second" }
        ]);
        var client = new FixtureClient();
        await new MinutesGenerator(client).GenerateAsync(source, Config(), new Checkpoint());

        var request = Assert.Single(client.Calls);
        Assert.Equal(new[] { "S01", "S02" }, request.User["lines"]!.AsArray().Select(line => line![3]!.GetValue<string>()));
        Assert.Equal("周工", request.User["speakers"]!["S01"]!.GetValue<string>());
        Assert.Equal("周工", request.User["speakers"]!["S02"]!.GetValue<string>());
        Assert.Contains("同名不同编号", request.System);
    }

    [Fact]
    public async Task Manual_day_request_only_sends_current_body_and_accepts_no_original_line_refs()
    {
        var id = Guid.NewGuid();
        var old = new MeetingAuxiliary("旧标题", "已批准旧方案。", [new("I1", "已批准旧方案。", ["old-line"])], [new("U1", "等待旧方案执行。", ["old-line"])]);
        var meeting = new DayMeetingInput(id, "当前会议", "仍然混入的旧摘要", old, true, "人工修订：已否决旧方案，范围另行评估。");
        var client = new FixtureClient();
        var result = await new MinutesGenerator(client).GenerateDayAsync(new(2026, 11, 17), "Asia/Shanghai", [meeting], Config(), new Checkpoint());
        var call = Assert.Single(client.Calls); var sent = call.User["meetings"]![0]!.AsObject();
        Assert.Equal("manual_current_body", sent["authority"]!.GetValue<string>());
        Assert.Equal(meeting.CurrentBody, sent["current_body"]!.GetValue<string>());
        Assert.False(sent.ContainsKey("summary")); Assert.False(sent.ContainsKey("highlights")); Assert.False(sent.ContainsKey("questions"));
        Assert.DoesNotContain("已批准旧方案", call.UserText); Assert.DoesNotContain("old-line", call.UserText); Assert.DoesNotContain("仍然混入的旧摘要", call.UserText);
        Assert.Contains("唯一内容依据", call.System);
        Assert.Empty(Assert.Single(result.Highlights).LineIds![id]);
    }

    [Fact]
    public async Task Manual_day_cannot_reuse_stale_machine_line_ids()
    {
        var id = Guid.NewGuid(); var old = new MeetingAuxiliary("会议", "旧结论", [new("I1", "旧结论", ["old-line"])], []);
        var client = new FixtureClient { InventManualRefs = true };
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => new MinutesGenerator(client).GenerateDayAsync(new(2026, 11, 17), "Asia/Shanghai",
            [new(id, "会议", "旧结论", old, true, "当前人工结论。")], Config(), new Checkpoint()));
        Assert.True(failure.InvalidResponse); Assert.Equal("day-extract-0001", failure.StepKey);
    }

    [Fact]
    public async Task Manual_day_over_budget_preserves_body_by_failing_without_a_truncated_request()
    {
        var id = Guid.NewGuid(); var client = new FixtureClient();
        var body = "首部" + new string('文', 40000) + "尾部";
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => new MinutesGenerator(client).GenerateDayAsync(new(2026, 11, 17), "Asia/Shanghai",
            [new(id, "会议", "", new("", "", [], []), true, body)], Config(), new Checkpoint()));
        Assert.Contains("容量", failure.Message); Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Manual_authority_and_empty_ref_policy_survive_hierarchical_day_merges()
    {
        var meetings = Enumerable.Range(0, 4).Select(i => new DayMeetingInput(Guid.NewGuid(), "会议" + i, "旧摘要不采用",
            new("", "旧摘要不采用", [new("I1", "已批准旧方案", ["old-line"])], []), true, "当前人工结论" + i + new string('文', 1800))).ToArray();
        var client = new FixtureClient();
        var result = await new MinutesGenerator(client).GenerateDayAsync(new(2026, 11, 17), "Asia/Shanghai", meetings, Config(6000), new Checkpoint());
        var merges = client.Calls.Where(call => call.User["merge"]!.GetValue<bool>()).ToArray();
        Assert.NotEmpty(merges);
        foreach (var call in client.Calls)
        {
            Assert.DoesNotContain("已批准旧方案", call.UserText); Assert.DoesNotContain("old-line", call.UserText);
            Assert.All(call.User["source_authorities"]!.AsArray(), authority =>
            {
                Assert.Equal("manual_current_body", authority!["authority"]!.GetValue<string>());
                Assert.Equal("empty_only_current_body_has_no_original_line_mapping", authority["refs_policy"]!.GetValue<string>());
            });
        }
        Assert.All(result.Highlights, point => Assert.All(point.LineIds!.Values, ids => Assert.Empty(ids)));
    }

    private sealed class InlineProgress(List<string> values) : IProgress<string> { public void Report(string value) => values.Add(value); }
    private sealed class FailingCheckpoint(GenerationFailureException failure) : IGenerationCheckpoint
    {
        public Task<string> GetOrRequestAsync(string stepKey, string requestFingerprint, Func<CancellationToken, Task<string>> request, CancellationToken ct = default)
            => Task.FromException<string>(failure);
        public Task InvalidateAsync(string stepKey, CancellationToken ct = default) => Task.CompletedTask;
    }
    private sealed class Checkpoint : IGenerationCheckpoint
    {
        private readonly Dictionary<string, (string Hash, string Response)> data = [];
        public List<string> Keys { get; } = [];
        public async Task<string> GetOrRequestAsync(string key, string hash, Func<CancellationToken, Task<string>> request, CancellationToken ct = default)
        {
            if (data.TryGetValue(key, out var saved) && saved.Hash == hash) return saved.Response;
            Keys.Add(key); var response = await request(ct); data[key] = (hash, response); return response;
        }
        public Task InvalidateAsync(string key, CancellationToken ct = default) { data.Remove(key); return Task.CompletedTask; }
    }
    private sealed record Call(string System, string UserText, JsonObject User);
    private sealed class FixtureClient : ITextCompletionClient
    {
        public GenerationFailureException? Failure { get; init; }
        public int FailedCalls { get; private set; }
        public List<Call> Calls { get; } = [];
        public bool InventQuote { get; set; }
        public bool EmptyExtractQuotes { get; set; }
        public string? OverrideEvidenceRef { get; set; }
        public bool CrossSpeakerQuote { get; set; }
        public bool InventDayMeeting { get; set; }
        public bool InventManualRefs { get; set; }
        public Action<JsonObject, JsonObject>? ConfigureFacts { get; init; }
        public Task<TextConnectionResult> TestConnectionAsync(TextApiConfiguration configuration, string? unsavedApiKey = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            if (Failure is not null) { FailedCalls++; return Task.FromException<string>(Failure); }
            var input = JsonNode.Parse(userPrompt)!.AsObject();
            lock (Calls) Calls.Add(new(systemPrompt, userPrompt, input));
            if (input["day"] is not null)
            {
                var merge = input["merge"]!.GetValue<bool>();
                var first = input["meetings"]![0]!;
                var id = InventDayMeeting ? Guid.NewGuid().ToString() : (merge ? first["items"]![0]!["sources"]![0]!["meeting_id"]!.GetValue<string>() : first["meeting_id"]!.GetValue<string>());
                var manual = input["source_authorities"]!.AsArray().Any(authority => authority!["meeting_id"]!.GetValue<string>() == id && authority["authority"]!.GetValue<string>() == "manual_current_body");
                var refsForDay = manual ? (InventManualRefs ? new JsonArray("old-line") : new JsonArray()) : new JsonArray("L001");
                return Task.FromResult(new JsonObject
                {
                    ["day"] = input["day"]!.DeepClone(), ["mode"] = "today", ["coverage"] = "仅已收录会议", ["overview"] = "接口仍待评估。",
                    ["items"] = new JsonArray(new JsonObject { ["text"] = "接口待评估", ["detail"] = "仍有未决范围。", ["sources"] = new JsonArray(new JsonObject { ["meeting_id"] = id, ["refs"] = refsForDay }) })
                }.ToJsonString());
            }
            var evidence = new JsonArray();
            foreach (var line in input["lines"]!.AsArray())
            {
                var content = line![5]!.GetValue<string>();
                var end = Math.Min(content.Length, 24);
                if (end < content.Length && end > 0 && char.IsHighSurrogate(content[end - 1])) end--;
                evidence.Add(new JsonObject { ["ref"] = line[0]!.DeepClone(),
                    ["quote"] = InventQuote ? "虚构的已经批准实施" : EmptyExtractQuotes ? "" : content[..end] });
            }
            if (CrossSpeakerQuote)
            {
                evidence[0]!["quote"] = string.Concat(input["lines"]!.AsArray().Select(line => line![5]!.GetValue<string>()));
                while (evidence.Count > 1) evidence.RemoveAt(evidence.Count - 1);
            }
            var refs = new JsonArray(evidence.Select(n => n!["ref"]!.GetValue<string>()).Distinct().Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
            if (OverrideEvidenceRef is not null) evidence[0]!["ref"] = OverrideEvidenceRef;
            var facts = new JsonObject
            {
                ["meeting_id"] = input["meeting_id"]!.DeepClone(), ["coverage"] = input["coverage"]!.DeepClone(),
                ["title"] = "测试议题", ["overview"] = "方案仍需评估。", ["topics"] = new JsonArray(new JsonObject { ["id"] = "P1", ["title"] = "接口", ["refs"] = refs }),
                ["items"] = new JsonArray(new JsonObject { ["id"] = "I1", ["topic_id"] = "P1", ["kind"] = "proposal", ["text"] = "方案仍需评估。", ["evidence"] = evidence }), ["tasks"] = new JsonArray(), ["uncertainties"] = new JsonArray()
            };
            ConfigureFacts?.Invoke(input, facts);
            return Task.FromResult(facts.ToJsonString());
        }
    }
}
