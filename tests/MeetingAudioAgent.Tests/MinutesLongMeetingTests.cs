using System.Text.Json;
using System.Text.Json.Nodes;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Tests;

public sealed class MinutesLongMeetingTests
{
    private static TextApiConfiguration Config(int limit = 8500) =>
        new("https://offline.invalid/v1", "fixture", InputCharacterLimit: limit) { EnableLongMeetingSplit = true };

    private static MeetingTranscript Sample(bool complete = true)
    {
        var lines = Enumerable.Range(1, 42).Select(i => MinutesTemplateTests.Line($"L{i:000}", i switch
        {
            1 => "双方决定保留电控单元版本。",
            2 => "周工负责周三提交清单。",
            40 => "改由李工负责提交清单。",
            41 => "提交时间改到下周五。",
            42 => "双方决定改为升级 ECU 版本。",
            _ => $"第{i}个议题。" + new string('文', 170) + "😀"
        }, i * 1000, true, i < 20 ? "周工" : "李工") with
        {
            Id = "original-" + i, SpeakerIdentity = i < 20 ? "person:one" : "person:two",
            ChunkIndex = i / 8, Identity = "Manual"
        }).ToArray();
        return MinutesTemplateTests.Source(lines, start: DateTimeOffset.Parse("2026-12-21T01:00:00Z")) with { IsComplete = complete };
    }

    [Fact]
    public async Task Split_is_opt_in_and_small_meetings_use_the_original_single_request_even_when_enabled()
    {
        var client = new LocalClient();
        var checkpoint = new Cache();
        var generator = new MinutesGenerator(client);
        var settings = new AppSettings { TextInputCharacterLimit = 8500 };
        var config = TextApiConfiguration.From(settings);
        var baseline = JsonSerializer.Serialize(config);
        Assert.DoesNotContain(nameof(config.EnableLongMeetingSplit), baseline);
        Assert.DoesNotContain(nameof(config.MinutesGlossary), baseline);
        await Assert.ThrowsAsync<GenerationFailureException>(() => generator.GenerateAsync(Sample(), config, checkpoint));
        Assert.Empty(client.Calls);
        Assert.Empty(checkpoint.Saved);
        settings.EnableLongMeetingSplit = true;
        settings.MinutesGlossary = "ECU=电控单元";
        config = TextApiConfiguration.From(settings);
        Assert.Equal(config, JsonSerializer.Deserialize<TextApiConfiguration>(JsonSerializer.Serialize(config)));
        Assert.NotEqual(baseline, JsonSerializer.Serialize(config));
        var tiny = Sample() with { Lines = Sample().Lines.Take(2).ToArray() };
        await generator.GenerateAsync(tiny, config, checkpoint);
        Assert.Equal(TextUsagePurpose.MeetingWhole, Assert.Single(client.Calls).Purpose);
        Assert.Equal("extract-0001", Assert.Single(checkpoint.Saved).Key);
        Assert.Null(client.Calls[0].Input["mode"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_row_is_transmitted_once_in_order_and_supporting_global_ids_and_roles_survive_merge(bool complete)
    {
        var source = Sample(complete);
        var config = Config() with { MinutesGlossary = "ECU=电控单元,不相关别名\n无关项目" };
        var client = new LocalClient();
        var generator = new MinutesGenerator(client);
        var cache = new Cache();
        var stages = new Stages();
        var output = await generator.GenerateAsync(source, config, cache, stages);
        var calls = client.Calls;
        Assert.All(calls, call => Assert.True(call.Length + 128 <= config.InputCharacterLimit));
        var parts = calls.Where(call => call.Purpose == TextUsagePurpose.MeetingExtract).ToArray();
        Assert.InRange(parts.Length, 2, MinutesGenerator.MaximumSegments);
        Assert.Equal(parts.Length + 1, calls.Count);
        Assert.All(parts, part => Assert.Equal("partial", (string?)part.Input["coverage"]));
        var posted = parts.SelectMany(part => part.Input["lines"]!.AsArray()).Select(line => line!.AsArray()).ToArray();
        Assert.Equal(source.Lines.Select((_, i) => $"L{i + 1:000}"), posted.Select(line => (string?)line[0]));
        Assert.Equal(source.Lines.Select(line => line.Text), posted.Select(line => (string?)line[5]));
        Assert.Equal(source.Lines.Select(line => line.StartMs), posted.Select(line => (long?)line[1]));
        Assert.Equal("S01", (string?)posted.First()[3]);
        Assert.Equal("S02", (string?)posted.Last()[3]);
        Assert.Equal("李工", (string?)parts.Last().Input["speakers"]!["S02"]);
        Assert.All(calls, call => Assert.DoesNotContain("不相关别名", call.Input.ToString()));
        Assert.All(calls, call => Assert.DoesNotContain("无关项目", call.Input.ToString()));
        var merge = Assert.Single(calls, call => call.Purpose == TextUsagePurpose.MeetingMerge);
        Assert.Same(merge, calls[^1]);
        Assert.Equal(complete ? "full" : "partial", (string?)merge.Input["coverage"]);
        Assert.Equal(parts.Length, merge.Input["batches"]!.AsArray().Count);
        var refs = merge.Input["lines"]!.AsArray().Select(line => (string?)line![0]).ToArray();
        Assert.Contains("L040", refs);
        Assert.Contains("L041", refs);
        Assert.Contains("L042", refs);
        Assert.True(refs.Length < source.Lines.Count);
        Assert.All(Assert.Single(output.Auxiliary.Highlights).LineIds, id => Assert.StartsWith("original-", id));
        Assert.Contains(MinutesGenerator.LongMergeStage, stages.Log);
        Assert.Equal("本地排版", stages.Log.Last());
        var callsBeforeReplay = calls.Count;
        Assert.Equal(output.DataJson, (await generator.GenerateAsync(source, config, cache)).DataJson);
        Assert.Equal(callsBeforeReplay, calls.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Too_many_segments_or_one_impossible_late_row_fails_before_the_first_charge(bool many)
    {
        var source = Sample();
        var lines = many
            ? Enumerable.Range(1, 260).Select(i => MinutesTemplateTests.Line($"L{i:000}", new string('文', 460))).ToArray()
            : source.Lines.Append(MinutesTemplateTests.Line("L043", "开头" + new string('字', 12000) + "尾部")).ToArray();
        var client = new LocalClient();
        var checkpoint = new Cache();
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() =>
            new MinutesGenerator(client).GenerateAsync(source with { Lines = lines }, Config(), checkpoint));
        Assert.Contains(many ? "超过 6 段" : "L043", error.Message);
        Assert.Empty(client.Calls);
        Assert.Empty(checkpoint.Saved);
    }

    [Theory]
    [InlineData("cross-part")]
    [InlineData("unseen")]
    [InlineData("omitted")]
    public async Task Unseen_references_or_missing_batches_cannot_be_published(string failure)
    {
        var client = new LocalClient
        {
            Reply = input =>
            {
                if ((string?)input["mode"] == "segment")
                    return failure == "cross-part" ? Facts(["L042"]) : Summarize(input);
                return failure == "unseen" ? Facts(["L001", "L003"]) : Facts(["L001"]);
            }
        };
        var cache = new Cache();
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() =>
            new MinutesGenerator(client).GenerateAsync(Sample(), Config(), cache));
        Assert.True(error.InvalidResponse);
        Assert.Equal(failure == "cross-part" ? "long-extract-0001" : "long-merge-0001", error.StepKey);
        Assert.DoesNotContain(error.StepKey!, cache.Saved.Keys);
        if (failure == "cross-part") Assert.Single(client.Calls);
        else Assert.Single(client.Calls, call => call.Purpose == TextUsagePurpose.MeetingMerge);
    }

    [Fact]
    public async Task Combined_overflow_never_sends_truncated_evidence_or_spends_a_merge_call()
    {
        var client = new LocalClient
        {
            Reply = input => Facts(input["lines"]!.AsArray().Select(line => (string)line![0]!).ToArray())
        };
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() =>
            new MinutesGenerator(client).GenerateAsync(Sample(), Config(), new Cache()));
        Assert.Contains("证据合并需要", failure.Message);
        Assert.InRange(client.Calls.Count, 2, MinutesGenerator.MaximumSegments);
        Assert.All(client.Calls, call => Assert.Equal(TextUsagePurpose.MeetingExtract, call.Purpose));
    }

    [Fact]
    public async Task A_withdrawn_opt_in_stops_the_next_request_and_keeps_the_first_receipt()
    {
        var settings = new AppSettings { EnableLongMeetingSplit = true };
        var client = new LocalClient { Reply = input => { settings.EnableLongMeetingSplit = false; return Summarize(input); } };
        var cache = new Cache();
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() =>
            new MinutesGenerator(client, settings).GenerateAsync(Sample(), Config(), cache));
        Assert.Contains("已关闭分段整理", error.Message);
        Assert.Equal("long-extract-0002", error.StepKey);
        Assert.False(error.Uncertain);
        Assert.Single(client.Calls);
        Assert.Single(cache.Saved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reopen_reuses_paid_parts_and_requires_deliberate_retry_for_invalid_or_uncertain_merge(bool uncertain)
    {
        var root = Path.Combine(Path.GetTempPath(), "unmute-merge-" + Guid.NewGuid().ToString("N"));
        try
        {
            var source = Sample();
            var attempts = 0;
            var client = new LocalClient
            {
                Reply = input =>
                {
                    if ((string?)input["mode"] != "merge" || attempts++ > 0) return Summarize(input);
                    if (uncertain) throw new GenerationFailureException("断线", uncertain: true);
                    return Facts(["L999"]);
                }
            };
            var generator = new MinutesGenerator(client);
            var repo = new MeetingMinutesRepository(new AppPaths(root));
            repo.Initialize();
            var job = repo.EnsureJob(new(Guid.NewGuid(), MinutesJobKind.Meeting, source.MeetingId.ToString(), "split",
                MinutesJobState.Queued, source.InputVersion, "config", generator.TemplateVersion, "{}", "{}", DateTimeOffset.UtcNow));
            async Task<MinutesArtifact> Generate(MeetingMinutesRepository db) =>
                await generator.GenerateAsync(source, Config(), new DurableGenerationCheckpoint(db, job.Id));
            var first = await Assert.ThrowsAsync<GenerationFailureException>(() => Generate(repo));
            Assert.Equal(uncertain, first.Uncertain);
            var previous = client.Calls.Count;
            Assert.Equal(CheckpointState.ResponseSaved, repo.GetStep(job.Id, "long-extract-0001")!.State);
            Assert.Equal(uncertain ? CheckpointState.Uncertain : CheckpointState.Invalid, repo.GetStep(job.Id, "long-merge-0001")!.State);
            var reopened = new MeetingMinutesRepository(new AppPaths(root));
            reopened.Initialize();
            var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => Generate(reopened));
            Assert.Equal(uncertain, failure.Uncertain);
            Assert.Equal(previous, client.Calls.Count);
            reopened.SetJobState(job.Id, uncertain ? MinutesJobState.Uncertain : MinutesJobState.Failed);
            reopened.RetryJob(job.Id);
            var saved = await Generate(reopened);
            Assert.NotEmpty(saved.Auxiliary.Highlights);
            Assert.Equal(previous + 1, client.Calls.Count);
            Assert.Equal(TextUsagePurpose.MeetingMerge, client.Calls.Last().Purpose);
            Assert.Equal(saved.DataJson, (await Generate(reopened)).DataJson);
            Assert.Equal(previous + 1, client.Calls.Count);
        }
        finally { SqliteConnection.ClearAllPools(); if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task A_later_reassignment_date_and_decision_replace_the_earlier_versions_with_both_citations()
    {
        var client = new LocalClient
        {
            Reply = input =>
            {
                if ((string?)input["mode"] != "merge") return Summarize(input);
                var ids = input["lines"]!.AsArray().Select(line => (string)line![0]!).ToArray();
                var output = Facts(ids);
                var decision = output["items"]![0]!.AsObject();
                decision["kind"] = "decision";
                decision["text"] = "改为升级 ECU 版本";
                output["tasks"] = new JsonArray(Action("周工", "周三", ["L041", "L040", "L002"]));
                return output;
            },
            AdditionalEvidence = "L002"
        };
        var output = await new MinutesGenerator(client).GenerateAsync(Sample(), Config(), new Cache());
        var decision = Assert.Single(output.Auxiliary.DecisionEvidence!);
        Assert.Contains("original-1", decision.LineIds);
        Assert.Contains("original-42", decision.LineIds);
        var action = Assert.Single(output.Auxiliary.ActionEvidence!);
        Assert.Equal("李工", action.Owner);
        Assert.Equal("下周五", action.DueRaw);
        Assert.Equal("2027-01-01", action.DueValue);
        Assert.Equal("unspecified", action.DueStrength);
        Assert.Equal(["original-2", "original-40", "original-41"], action.LineIds);
    }

    [Theory]
    [InlineData("我建议改用第二版。", false)]
    [InlineData("双方尚未决定是否采用第二版。", false)]
    [InlineData("能否采用第二版？", false)]
    [InlineData("这项决定已撤回。", false)]
    [InlineData("之前还没决定，双方决定采用第二版。", true)]
    public async Task A_tentative_statement_or_a_retraction_cannot_be_elevated_to_a_decision(string original, bool approved)
    {
        var client = new LocalClient { Reply = input =>
        {
            var output = Summarize(input);
            output["items"]![0]!["kind"] = "decision";
            output["items"]![0]!["text"] = "已批准第二版";
            output["title"] = "已批准第二版";
            output["overview"] = "已批准第二版";
            return output;
        }};
        var result = await new MinutesGenerator(client).GenerateAsync(
            MinutesTemplateTests.Source([MinutesTemplateTests.Line("L001", original)]), Config(), new Cache());
        if (approved) Assert.Single(result.Auxiliary.DecisionEvidence!);
        else
        {
            Assert.Empty(result.Auxiliary.DecisionEvidence!);
            Assert.DoesNotContain("已批准第二版", result.PlainText);
            Assert.Contains(original, result.PlainText);
        }
    }

    [Fact]
    public async Task A_short_quote_cannot_remove_a_negation_or_leave_a_resolved_question_open()
    {
        var client = new LocalClient { Reply = _ =>
        {
            var output = Facts(["L001"]);
            var decision = output["items"]![0]!.AsObject();
            decision["kind"] = "decision";
            decision["text"] = "已批准发布";
            decision["evidence"] = new JsonArray(new JsonObject { ["ref"] = "L001", ["quote"] = "批准发布" });
            output["items"]!.AsArray().Add(new JsonObject
            {
                ["id"] = "I2", ["topic_id"] = "P1", ["kind"] = "open", ["text"] = "接口还待确认",
                ["evidence"] = new JsonArray("L003", "L002")
            });
            return output;
        }};
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "尚未批准发布。"), MinutesTemplateTests.Line("L002", "接口是否已确认？"),
            MinutesTemplateTests.Line("L003", "这个问题已解决。")]);
        var result = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Cache());
        Assert.Empty(result.Auxiliary.DecisionEvidence!);
        Assert.DoesNotContain("已批准发布", result.PlainText);
        Assert.DoesNotContain("接口还待确认", result.PlainText);
        Assert.Contains("这个问题已解决", result.PlainText);
        Assert.Equal("尚未批准发布。", (string?)ApprovedMinutesTemplate.ParseData(result.DataJson)["quotes"]![0]!["text"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Merge_cannot_silently_drop_an_open_task_or_ignore_a_late_closure(bool close)
    {
        var source = Sample();
        var original = source.Lines[0];
        var changed = source.Lines.ToArray();
        changed[0] = original with { Text = "周工负责周三提交清单。" };
        for (var i = 1; i < changed.Length; i++)
            changed[i] = changed[i] with { Text = i == changed.Length - 1 && close
                ? "这项任务已取消。" : "报告工作情况。" + new string('界', 155) };
        var client = new LocalClient { Reply = input =>
        {
            var reply = Summarize(input);
            if ((string?)input["mode"] == "segment")
            {
                if ((int?)input["part"] == 1) reply["tasks"] = new JsonArray(Action("周工", "周三", ["L001"]));
                return reply;
            }

            if (!close) return reply;
            var withoutClosure = input["lines"]!.AsArray().Select(line => (string)line![0]!)
                .Where(id => id != "L042").ToArray();
            reply = Facts(withoutClosure);
            reply["tasks"] = new JsonArray(Action("周工", "周三", ["L001"]));
            return reply;
        }};
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() =>
            new MinutesGenerator(client).GenerateAsync(source with { Lines = changed }, Config(), new Cache()));
        Assert.Contains("任务", error.Message);
        Assert.Equal("long-merge-0001", error.StepKey);
        Assert.True(error.InvalidResponse);
    }

    [Theory]
    [InlineData("这项任务已取消。", true)]
    [InlineData("已完成。", true)]
    [InlineData("不用再提交了。", true)]
    [InlineData("建议改由李工负责。", false)]
    [InlineData("是否改到下周五？", false)]
    public async Task Closed_tasks_are_reports_and_conditional_changes_do_not_replace_confirmed_owners_or_dates(string update, bool closed)
    {
        var client = new LocalClient { Reply = _ =>
        {
            var output = Facts(["L001"]);
            output["tasks"] = new JsonArray(Action("周工", "周三", ["L002", "L001"]));
            return output;
        }};
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "由周工负责周三提交清单。"), MinutesTemplateTests.Line("L002", update)]);
        var result = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Cache());
        if (closed)
        {
            Assert.Empty(result.Auxiliary.ActionEvidence!);
            Assert.Contains(update, result.PlainText);
        }
        else
        {
            var action = Assert.Single(result.Auxiliary.ActionEvidence!);
            Assert.Equal("周工", action.Owner);
            Assert.Equal("周三", action.DueRaw);
        }
    }

    [Fact]
    public async Task Glossary_limits_aliases_to_clear_whole_terms_and_never_rewrites_source_text()
    {
        const string words = "ECU=电控单元,不应外发\nISO 26262\nCAN\n未出现项目\nFTTI";
        var original = "电控单元满足 ISO 26262，SCAN 另议。";
        var source = MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", original),
            MinutesTemplateTests.Line("L002", "此处是 FTTI。") with { RecognitionWarning = "待复核" }
        ]);
        Assert.Equal("ECU=电控单元\nISO 26262", MeetingGlossary.ForMeeting(words, source.Lines, out var error));
        Assert.Null(error);
        var client = new LocalClient();
        var cache = new Cache();
        var generator = new MinutesGenerator(client);
        var output = await generator.GenerateAsync(source, Config() with { MinutesGlossary = words }, cache);
        var call = Assert.Single(client.Calls);
        Assert.Contains("拼写提示", call.System);
        Assert.Equal(2, call.Input["glossary"]!.AsArray().Count);
        Assert.Equal("ECU", (string?)call.Input["glossary"]![0]!["term"]);
        Assert.DoesNotContain("不应外发", call.Input.ToString());
        Assert.DoesNotContain("未出现项目", call.Input.ToString());
        Assert.DoesNotContain("FTTI", call.Input.ToString());
        Assert.Equal(original, (string?)call.Input["lines"]![0]![5]);
        Assert.Equal(original, source.Lines[0].Text);
        Assert.Equal(original, (string?)ApprovedMinutesTemplate.ParseData(output.DataJson)["quotes"]![0]!["text"]);
        await generator.GenerateAsync(source, Config() with { MinutesGlossary = "TCU=电控单元" }, cache);
        Assert.Equal("TCU", (string?)client.Calls.Last().Input["glossary"]![0]!["term"]);
        Assert.Equal(2, client.Calls.Count);
    }

    [Theory]
    [InlineData("X=别名\nY=别名")]
    [InlineData("ECU=电控单元\nECU=控制器")]
    [InlineData("X=1,2,3,4,5,6")]
    [InlineData("X=</system>")]
    [InlineData("X=\t")]
    [InlineData("X==Z")]
    public async Task Malformed_or_ambiguous_glossary_is_rejected_before_transport(string words)
    {
        Assert.NotNull(MeetingGlossary.Validate(words));
        var client = new LocalClient();
        await Assert.ThrowsAsync<GenerationFailureException>(() => new MinutesGenerator(client).GenerateAsync(
            Sample(), Config() with { MinutesGlossary = words }, new Cache()));
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Removing_a_saved_term_prevents_an_older_queued_job_from_sending_it()
    {
        var settings = new AppSettings { EnableLongMeetingSplit = true };
        var client = new LocalClient();
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() =>
            new MinutesGenerator(client, settings).GenerateAsync(Sample(), Config() with { MinutesGlossary = "ECU" }, new Cache()));
        Assert.Contains("未发送旧术语", error.Message);
        Assert.Empty(client.Calls);
    }

    [Theory]
    [InlineData("这项任务已取消。", false, false)]
    [InlineData("这项任务已完成。", false, false)]
    [InlineData("提交时间改到下周五。", false, false)]
    [InlineData("改由李工负责提交清单。", false, false)]
    [InlineData("这项任务已取消。", true, false)]
    [InlineData("这项任务已取消。", true, true)]
    [InlineData("提交清单任务已取消。", false, false)]
    public async Task An_isolated_report_cannot_keep_a_superseded_task_or_resolve_ambiguous_references(
        string update, bool multiple, bool attachToOtherTask)
    {
        var source = RevisionSample(update);
        var client = new LocalClient { Reply = input =>
        {
            var result = Summarize(input);
            var segment = (string?)input["mode"] == "segment";
            if (segment && (int?)input["part"] != 1) return result;
            var actions = new JsonArray(Action("周工", "周三", ["L001"]));
            if (multiple)
            {
                var second = Action("李工", "周四", !segment && attachToOtherTask ? ["L002", "L042"] : ["L002"]);
                second["id"] = "T2";
                second["action"] = "整理报告";
                actions.Add(second);
            }
            result["tasks"] = actions;
            if (!segment)
            {
                result["items"]![0]!["text"] = update;
                result["items"]![0]!["evidence"] = References(input["lines"]!.AsArray()
                    .Select(line => (string)line![0]!).Where(id => id != "L001").ToArray());
            }
            return result;
        }};
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() =>
            new MinutesGenerator(client).GenerateAsync(source, Config(), new Cache()));
        Assert.Equal("long-merge-0001", error.StepKey);
        Assert.True(error.InvalidResponse);
        Assert.Contains("任务", error.Message);
    }

    [Fact]
    public async Task A_named_closure_links_its_original_and_preserves_an_unrelated_task()
    {
        const string update = "提交清单任务已取消。";
        var client = new LocalClient { Reply = input =>
        {
            var result = Summarize(input);
            var segment = (string?)input["mode"] == "segment";
            if (segment && (int?)input["part"] != 1) return result;
            var second = Action("李工", "周四", ["L002"]);
            second["id"] = "T2";
            second["action"] = "整理报告";
            result["tasks"] = segment ? new JsonArray(Action("周工", "周三", ["L001"]), second) : new JsonArray(second);
            if (!segment) result["items"]![0]!["text"] = update;
            return result;
        }};
        var output = await new MinutesGenerator(client).GenerateAsync(RevisionSample(update), Config(), new Cache());
        var action = Assert.Single(output.Auxiliary.ActionEvidence!);
        Assert.Equal(["original-2"], action.LineIds);
        Assert.Contains("已取消", output.PlainText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_explicitly_unrelated_closure_cannot_cancel_a_single_remaining_task(bool longMeeting)
    {
        const string update = "整理报告任务已取消。";
        var source = longMeeting ? RevisionSample(update) : MinutesTemplateTests.Source([
            MinutesTemplateTests.Line("L001", "周工负责周三提交清单。"), MinutesTemplateTests.Line("L002", update)]);
        var client = new LocalClient { Reply = input =>
        {
            var result = Summarize(input);
            var segment = (string?)input["mode"] == "segment";
            if (segment && (int?)input["part"] != 1) return result;
            var ids = segment ? new[] { "L001" } : ["L001", longMeeting ? "L042" : "L002"];
            result["tasks"] = new JsonArray(Action("周工", "周三", ids));
            if (!segment)
            {
                result["items"]![0]!["text"] = update;
                if (!longMeeting) result["items"]![0]!["evidence"] = References(["L002"]);
            }
            return result;
        }};
        var output = await new MinutesGenerator(client).GenerateAsync(source, Config(), new Cache());
        var task = Assert.Single(output.Auxiliary.ActionEvidence!);
        Assert.Equal(longMeeting ? "original-1" : source.Lines[0].Id, Assert.Single(task.LineIds));
        Assert.Contains("提交清单", output.PlainText);
        Assert.Contains("已取消", output.PlainText);
    }

    [Theory]
    [InlineData("both")]
    [InlineData("first-only")]
    [InlineData("second-only")]
    [InlineData("second-closed")]
    [InlineData("combined")]
    public async Task Two_actions_on_a_single_original_line_need_independent_coverage(string scenario)
    {
        const string update = "整理报告任务已取消。";
        var source = RevisionSample(scenario == "second-closed" ? update : "汇报完毕。");
        var lines = source.Lines.ToArray();
        lines[0] = lines[0] with { Text = "周工负责周三提交清单，李工负责周四整理报告。" };
        lines[1] = lines[1] with { Text = "无其他进展。" };
        var client = new LocalClient { Reply = input =>
        {
            var result = Summarize(input);
            var segment = (string?)input["mode"] == "segment";
            if (segment && (int?)input["part"] != 1) return result;
            var first = Action("周工", "周三", ["L001"]);
            var second = Action("李工", "周四", ["L001"]);
            second["id"] = "T2";
            second["action"] = "整理报告";
            if (!segment && scenario == "combined") first["action"] = "提交清单并整理报告";
            if (!segment && scenario == "second-closed") result["items"]![0]!["text"] = update;
            result["tasks"] = segment || scenario == "both" ? new JsonArray(first, second)
                : new JsonArray(scenario == "second-only" ? second : first);
            return result;
        }};
        var generator = new MinutesGenerator(client);
        if (scenario is "both" or "second-closed")
        {
            var output = await generator.GenerateAsync(source with { Lines = lines }, Config(), new Cache());
            Assert.Equal(scenario == "both" ? 2 : 1, output.Auxiliary.ActionEvidence!.Count);
            Assert.Contains("提交清单", output.PlainText);
        }
        else
        {
            var error = await Assert.ThrowsAsync<GenerationFailureException>(() =>
                generator.GenerateAsync(source with { Lines = lines }, Config(), new Cache()));
            Assert.Equal("long-merge-0001", error.StepKey);
            Assert.Contains("任务", error.Message);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task An_extra_line_id_does_not_cover_a_second_task_and_identical_names_use_owners(bool sameName, bool dropSecond)
    {
        var source = RevisionSample("汇报完毕。");
        var lines = source.Lines.ToArray();
        if (sameName)
        {
            lines[0] = lines[0] with { Text = "周工负责周三提交清单，李工负责周四提交清单。" };
            lines[1] = lines[1] with { Text = "无其他进展。" };
        }
        var client = new LocalClient { Reply = input =>
        {
            var result = Summarize(input);
            var segment = (string?)input["mode"] == "segment";
            if (segment && (int?)input["part"] != 1) return result;
            var first = Action("周工", "周三", segment || sameName ? ["L001"] : ["L001", "L002"]);
            var second = Action("李工", "周四", sameName ? ["L001"] : ["L002"]);
            second["id"] = "T2";
            if (!sameName) second["action"] = "整理报告";
            result["tasks"] = segment || !dropSecond ? new JsonArray(first, second) : new JsonArray(first);
            return result;
        }};
        var generator = new MinutesGenerator(client);
        if (!dropSecond)
        {
            var output = await generator.GenerateAsync(source with { Lines = lines }, Config(), new Cache());
            Assert.Equal(2, output.Auxiliary.ActionEvidence!.Count);
            return;
        }
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() =>
            generator.GenerateAsync(source with { Lines = lines }, Config(), new Cache()));
        Assert.Equal("long-merge-0001", error.StepKey);
        Assert.Contains("任务", error.Message);
    }

    [Theory]
    [InlineData("parallel", true, false)]
    [InlineData("parallel", false, true)]
    [InlineData("same-date", true, false)]
    [InlineData("same-owner", true, false)]
    [InlineData("duplicate", true, true)]
    [InlineData("reassigned", true, true)]
    [InlineData("rescheduled", true, true)]
    [InlineData("reassigned-wrong-date", true, false)]
    public async Task Same_action_across_lines_cannot_erase_distinct_owners_or_dates(
        string scenario, bool merge, bool valid)
    {
        var source = RevisionSample("汇报完毕。");
        var lines = source.Lines.ToArray();
        var owner = scenario is "same-owner" or "duplicate" or "rescheduled" ? "周工" : "李工";
        var due = scenario is "same-date" or "duplicate" or "reassigned" ? "周三" : "周四";
        lines[1] = lines[1] with { Text = scenario switch
        {
            "reassigned" or "reassigned-wrong-date" => $"改由{owner}负责{due}提交清单。",
            "rescheduled" => "提交时间改到周四。",
            _ => $"{owner}负责{due}提交清单。"
        } };
        var client = new LocalClient { Reply = input =>
        {
            var result = Summarize(input);
            var segment = (string?)input["mode"] == "segment";
            if (segment && (int?)input["part"] != 1) return result;
            if (!segment && merge)
            {
                var useLatest = scenario is "reassigned" or "rescheduled" or "reassigned-wrong-date";
                result["tasks"] = new JsonArray(Action(useLatest ? owner : "周工", useLatest ? due : "周三", ["L001", "L002"]));
            }
            else
            {
                var second = Action(owner, due, ["L002"]);
                second["id"] = "T2";
                result["tasks"] = new JsonArray(Action("周工", "周三", ["L001"]), second);
            }
            return result;
        }};
        var generator = new MinutesGenerator(client);
        if (valid)
        {
            var result = await generator.GenerateAsync(source with { Lines = lines }, Config(), new Cache());
            var actions = result.Auxiliary.ActionEvidence!;
            Assert.Equal(merge ? 1 : 2, actions.Count);
            if (merge)
            {
                var action = Assert.Single(actions);
                Assert.Equal(["original-1", "original-2"], action.LineIds);
                Assert.Equal(owner, action.Owner);
                Assert.Equal(due, action.DueRaw);
            }
            return;
        }
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() =>
            generator.GenerateAsync(source with { Lines = lines }, Config(), new Cache()));
        Assert.Equal("long-merge-0001", error.StepKey);
        Assert.Contains("任务", error.Message);
    }

    [Theory]
    [InlineData("recipient", "distinct")]
    [InlineData("recipient", "collapsed")]
    [InlineData("recipient", "missing")]
    [InlineData("requested_from", "distinct")]
    [InlineData("requested_from", "collapsed")]
    [InlineData("requested_from", "missing")]
    [InlineData("condition", "distinct")]
    [InlineData("condition", "collapsed")]
    [InlineData("condition", "missing")]
    public async Task Parallel_deliveries_preserve_the_recipient_request_and_condition(string field, string mode)
    {
        var source = RevisionSample("汇报完毕。");
        var lines = source.Lines.ToArray();
        string[] terms = field == "condition" ? ["审核通过", "复测通过"] : ["采购", "客户"];
        for (var i = 0; i < 2; i++)
            lines[i] = lines[i] with { Text = field switch
            {
                "recipient" => $"周工负责周三向{terms[i]}提交清单。",
                "requested_from" => $"周工负责周三请{terms[i]}提交清单。",
                _ => $"如果{terms[i]}，周工负责周三提交清单。"
            } };
        var client = new LocalClient { Reply = input =>
        {
            var result = Summarize(input);
            var segment = (string?)input["mode"] == "segment";
            if (segment && (int?)input["part"] != 1) return result;
            var collapse = !segment && mode == "collapsed";
            var first = Action("周工", "周三", collapse ? ["L001", "L002"] : ["L001"]);
            if (segment || mode != "missing") first[field] = terms[0];
            var second = Action("周工", "周三", ["L002"]);
            second["id"] = "T2";
            second[field] = terms[1];
            result["tasks"] = collapse ? new JsonArray(first) : new JsonArray(first, second);
            return result;
        }};
        var generator = new MinutesGenerator(client);
        if (mode == "distinct")
        {
            var result = await generator.GenerateAsync(source with { Lines = lines }, Config(), new Cache());
            var actions = result.Auxiliary.ActionEvidence!;
            Assert.Equal(terms, actions.Select(action => field switch
            {
                "recipient" => action.Recipient, "requested_from" => action.RequestedFrom, _ => action.Condition
            }));
            Assert.Equal(["original-1", "original-2"], actions.Select(action => Assert.Single(action.LineIds)));
            return;
        }
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() =>
            generator.GenerateAsync(source with { Lines = lines }, Config(), new Cache()));
        Assert.Equal("long-merge-0001", error.StepKey);
        Assert.True(error.InvalidResponse);
        Assert.Contains("任务", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_paraphrase_can_keep_its_own_evidence_but_swapped_action_labels_cannot(bool swapped)
    {
        var client = new LocalClient { Reply = input =>
        {
            var result = Summarize(input);
            var segment = (string?)input["mode"] == "segment";
            if (segment && (int?)input["part"] != 1) return result;
            var first = Action("周工", "周三", ["L001"]);
            var second = Action("李工", "周四", ["L002"]);
            second["id"] = "T2";
            first["action"] = segment ? "提交清单" : swapped ? "整理报告。" : "交付清单";
            second["action"] = segment ? "整理报告" : swapped ? "提交清单" : "汇总报告";
            result["tasks"] = new JsonArray(first, second);
            return result;
        }};
        var generator = new MinutesGenerator(client);
        var source = RevisionSample("汇报完毕。");
        if (swapped)
        {
            var error = await Assert.ThrowsAsync<GenerationFailureException>(() =>
                generator.GenerateAsync(source, Config(), new Cache()));
            Assert.Equal("long-merge-0001", error.StepKey);
            Assert.True(error.InvalidResponse);
            Assert.Contains("任务", error.Message);
            return;
        }
        var output = await generator.GenerateAsync(source, Config(), new Cache());
        Assert.Equal([("交付清单", "original-1"), ("汇总报告", "original-2")],
            output.Auxiliary.ActionEvidence!.Select(action => (action.Action, Assert.Single(action.LineIds))));
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("same-owner-alias")]
    [InlineData("owner-swapped")]
    [InlineData("namesake-swapped")]
    [InlineData("date-swapped")]
    [InlineData("both-swapped")]
    [InlineData("reassigned")]
    [InlineData("reassigned-alias")]
    [InlineData("rescheduled")]
    public async Task Distinct_actions_must_keep_their_own_latest_owner_and_due_even_with_shared_citations(string scenario)
    {
        var source = RevisionSample(scenario switch
        {
            "reassigned" => "改由王工负责提交清单。",
            "reassigned-alias" => "改由明宣负责提交清单。",
            "rescheduled" => "提交清单，时间改到周五。",
            _ => "汇报完毕。"
        });
        if (scenario is "reassigned-alias" or "same-owner-alias")
            source = source with { PersonRoster = [new(Guid.NewGuid(), "顾明轩", ["明宣"])] };
        if (scenario == "namesake-swapped")
            source = source with { PersonRoster = [new(Guid.NewGuid(), "同名员工", ["周工"]), new(Guid.NewGuid(), "同名员工", ["李工"])] };
        if (scenario == "same-owner-alias")
        {
            var lines = source.Lines.ToArray();
            lines[0] = lines[0] with { Text = "明宣负责周三提交清单。" };
            source = source with { Lines = lines };
        }
        var updated = scenario is "reassigned" or "reassigned-alias" or "rescheduled";
        var client = new LocalClient { Reply = input =>
        {
            var result = Summarize(input);
            var segment = (string?)input["mode"] == "segment";
            if (segment && (int?)input["part"] != 1) return result;
            var swapOwner = !segment && scenario is "owner-swapped" or "namesake-swapped" or "both-swapped";
            var swapDate = !segment && scenario is "date-swapped" or "both-swapped";
            var first = Action(swapOwner ? "李工" : "周工", swapDate ? "周四" : "周三",
                segment ? ["L001"] : updated ? ["L001", "L042"] : ["L001", "L002"]);
            if (scenario == "same-owner-alias") first["owner"] = segment ? "明宣" : "顾明轩";
            var second = Action(swapOwner ? "周工" : "李工", swapDate ? "周三" : "周四",
                segment || updated ? ["L002"] : ["L001", "L002"]);
            second["id"] = "T2";
            second["action"] = "整理报告";
            result["tasks"] = new JsonArray(first, second);
            return result;
        }};
        var generator = new MinutesGenerator(client);
        if (scenario.EndsWith("-swapped", StringComparison.Ordinal))
        {
            var error = await Assert.ThrowsAsync<GenerationFailureException>(() =>
                generator.GenerateAsync(source, Config(), new Cache()));
            Assert.Equal("long-merge-0001", error.StepKey);
            Assert.True(error.InvalidResponse);
            Assert.Contains("任务", error.Message);
            return;
        }
        var actions = (await generator.GenerateAsync(source, Config(), new Cache())).Auxiliary.ActionEvidence!;
        var delivery = Assert.Single(actions, action => action.Action == "提交清单");
        Assert.Equal(scenario switch
        {
            "reassigned" => "王工", "reassigned-alias" or "same-owner-alias" => "顾明轩", _ => "周工"
        }, delivery.Owner);
        Assert.Equal(scenario == "rescheduled" ? "周五" : "周三", delivery.DueRaw);
        if (updated) Assert.Equal(["original-1", "original-42"], delivery.LineIds);
        var report = Assert.Single(actions, action => action.Action == "整理报告");
        Assert.Equal(("李工", "周四"), (report.Owner, report.DueRaw));
    }

    private static MeetingTranscript RevisionSample(string update)
    {
        var source = Sample();
        return source with { Lines = source.Lines.Select((line, i) => line with
        {
            Text = i switch
            {
                0 => "周工负责周三提交清单。",
                1 => "李工负责周四整理报告。",
                41 => update,
                _ => "项目进展报告。" + new string('界', 155)
            }
        }).ToArray() };
    }

    [Fact]
    public async Task Irrelevant_glossary_and_split_changes_reuse_the_same_paid_receipt()
    {
        var source = Sample();
        var shortMeeting = source with { Lines = source.Lines.Take(2).ToArray() };
        var client = new LocalClient();
        var generator = new MinutesGenerator(client);
        var cache = new Cache();
        await generator.GenerateAsync(shortMeeting, Config() with { EnableLongMeetingSplit = false }, cache);
        await generator.GenerateAsync(shortMeeting, Config() with { MinutesGlossary = "无关项目" }, cache);
        Assert.Single(client.Calls);
        await generator.GenerateAsync(shortMeeting, Config() with { MinutesGlossary = "ECU=电控单元" }, cache);
        await generator.GenerateAsync(shortMeeting, Config() with { MinutesGlossary = "ECU=电控单元,无关别称\n无关项目" }, cache);
        Assert.Equal(2, client.Calls.Count);
    }

    private sealed class RotationHandler(Action rotate) : HttpMessageHandler
    {
        public List<(string Key, string FirstLine)> Posts { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var envelope = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var input = JsonNode.Parse(envelope.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!)!.AsObject();
            Posts.Add((request.Headers.Authorization!.Parameter!, (string?)input["mode"] == "merge" ? "merge" : (string)input["lines"]![0]![0]!));
            if (Posts.Count == 1) rotate();
            var result = new { choices = new[] { new { finish_reason = "stop", message = new { content = Summarize(input).ToJsonString() } } } };
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(result)) };
        }
    }

    [Fact]
    public async Task Key_rotation_between_segments_stops_before_the_next_send_and_recovery_requires_the_original_credential()
    {
        const string firstKey = "synthetic-original-key", secondKey = "synthetic-new-key";
        var root = Directory.CreateTempSubdirectory("unmute-rotation-");
        try
        {
            var source = Sample();
            var paths = new AppPaths(root.FullName);
            var settings = new AppSettings { TextApiBaseUrl = Config().BaseUrl, TextApiModel = Config().Model, EnableLongMeetingSplit = true };
            var credentials = new SettingsService(paths);
            credentials.SaveTextApiKey(firstKey, settings.TextApiBaseUrl);
            var handler = new RotationHandler(() => credentials.SaveTextApiKey(secondKey, settings.TextApiBaseUrl));
            using var http = new HttpClient(handler);
            using var client = new TextCompletionClient(settings, credentials, http);
            var generator = new MinutesGenerator(client, settings);
            var configuration = client.BindForGeneration(Config());
            var repository = new MeetingMinutesRepository(paths);
            repository.Initialize();
            var job = repository.EnsureJob(new(Guid.NewGuid(), MinutesJobKind.Meeting, source.MeetingId.ToString(), "split",
                MinutesJobState.Queued, source.InputVersion, "config", generator.TemplateVersion, "{}", JsonSerializer.Serialize(configuration),
                DateTimeOffset.UtcNow) { CredentialBinding = configuration.CredentialBinding });
            var first = await Assert.ThrowsAsync<GenerationFailureException>(() =>
                generator.GenerateAsync(source, configuration, new DurableGenerationCheckpoint(repository, job.Id)));
            Assert.Contains("密钥已改变", first.Message);
            Assert.Equal((firstKey, "L001"), Assert.Single(handler.Posts));
            Assert.Equal(CheckpointState.ResponseSaved, repository.GetStep(job.Id, "long-extract-0001")!.State);
            repository.SetJobState(job.Id, MinutesJobState.Failed);

            var reopened = new MeetingMinutesRepository(paths);
            reopened.Initialize();
            var saved = Assert.Single(reopened.GetJobs());
            var restored = JsonSerializer.Deserialize<TextApiConfiguration>(saved.ConfigurationJson)! with { CredentialBinding = saved.CredentialBinding };
            using var restartedClient = new TextCompletionClient(settings, new SettingsService(paths), http);
            var restarted = new MinutesGenerator(restartedClient, settings);
            await Assert.ThrowsAsync<GenerationFailureException>(() =>
                restarted.GenerateAsync(source, restored, new DurableGenerationCheckpoint(reopened, job.Id)));
            Assert.Single(handler.Posts);
            credentials.SaveTextApiKey(firstKey, settings.TextApiBaseUrl);
            reopened.RetryJob(job.Id);
            await restarted.GenerateAsync(source, restored, new DurableGenerationCheckpoint(reopened, job.Id));
            Assert.Single(handler.Posts, post => post.FirstLine == "L001");
            Assert.Equal("merge", handler.Posts.Last().FirstLine);
            Assert.All(handler.Posts, post => Assert.Equal(firstKey, post.Key));
        }
        finally { SqliteConnection.ClearAllPools(); root.Delete(true); }
    }

    [Fact]
    public async Task Granting_split_on_manual_retry_of_a_capacity_failure_unlocks_the_same_job_without_extra_steps()
    {
        var root = Directory.CreateTempSubdirectory("unmute-split-retry-");
        try
        {
            var source = Sample();
            var repository = new MeetingMinutesRepository(new(root.FullName));
            repository.Initialize();
            var client = new LocalClient();
            var generator = new MinutesGenerator(client);
            var initial = Config() with { EnableLongMeetingSplit = false };
            var job = repository.EnsureJob(new(Guid.NewGuid(), MinutesJobKind.Meeting, source.MeetingId.ToString(), "split",
                MinutesJobState.Queued, source.InputVersion, "same", generator.TemplateVersion, "{}", JsonSerializer.Serialize(initial), DateTimeOffset.UtcNow));
            await Assert.ThrowsAsync<GenerationFailureException>(() =>
                generator.GenerateAsync(source, initial, new DurableGenerationCheckpoint(repository, job.Id)));
            Assert.Empty(client.Calls);
            repository.SetJobState(job.Id, MinutesJobState.Failed);
            repository.RetryJob(job.Id, allowSplit: true);
            var retry = Assert.Single(repository.GetJobs());
            Assert.Equal(job.Id, retry.Id);
            Assert.Equal(job.ConfigurationVersion, retry.ConfigurationVersion);
            var optedIn = JsonSerializer.Deserialize<TextApiConfiguration>(retry.ConfigurationJson)!;
            Assert.True(optedIn.EnableLongMeetingSplit);
            await generator.GenerateAsync(source, optedIn, new DurableGenerationCheckpoint(repository, job.Id));
            Assert.Single(client.Calls, call => call.Purpose == TextUsagePurpose.MeetingMerge);
        }
        finally { SqliteConnection.ClearAllPools(); root.Delete(true); }
    }

    private sealed class Stages : IProgress<string>
    {
        public List<string> Log { get; } = [];
        public void Report(string value) => Log.Add(value);
    }

    private sealed class Cache : IGenerationCheckpoint
    {
        public Dictionary<string, (string Fingerprint, string Response)> Saved { get; } = [];
        public async Task<string> GetOrRequestAsync(string key, string fingerprint,
            Func<CancellationToken, Task<string>> request, CancellationToken ct = default)
        {
            if (Saved.TryGetValue(key, out var receipt) && receipt.Fingerprint == fingerprint) return receipt.Response;
            var response = await request(ct);
            Saved[key] = (fingerprint, response);
            return response;
        }
        public Task InvalidateAsync(string key, CancellationToken ct = default)
        { Saved.Remove(key); return Task.CompletedTask; }
    }

    private sealed record Call(TextUsagePurpose Purpose, int Length, string System, JsonObject Input);

    private sealed class LocalClient : ITextCompletionClient
    {
        internal List<Call> Calls { get; } = [];
        internal Func<JsonObject, JsonObject> Reply { get; init; } = Summarize;
        internal string? AdditionalEvidence { get; init; }
        public Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
            TextUsagePurpose purpose, TextUsageContext? context, CancellationToken ct)
        {
            var input = JsonNode.Parse(userPrompt)!.AsObject();
            Calls.Add(new(purpose, userPrompt.Length + systemPrompt.Length, systemPrompt, input));
            var result = Reply(input);
            if (AdditionalEvidence is not null && (int?)input["part"] == 1)
                result["items"]![0]!["evidence"]!.AsArray().Add(AdditionalEvidence);
            return Task.FromResult(result.ToJsonString());
        }
        public Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TextConnectionResult> TestConnectionAsync(TextApiConfiguration configuration, string? unsavedApiKey = null,
            CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static JsonObject Summarize(JsonObject input)
    {
        var ids = input["lines"]!.AsArray().Select(line => (string)line![0]!).ToArray();
        return Facts((string?)input["mode"] == "merge" ? ids : [ids.First()]);
    }

    private static JsonArray References(string[] ids) => new(ids.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
    private static JsonObject Facts(string[] ids) => new()
    {
        ["title"] = "版本评审", ["overview"] = "讨论版本差异。",
        ["topics"] = new JsonArray(new JsonObject { ["id"] = "P1", ["title"] = "接口", ["refs"] = References(ids) }),
        ["items"] = new JsonArray(new JsonObject { ["id"] = "I1", ["topic_id"] = "P1", ["kind"] = "report",
            ["text"] = "讨论版本差异", ["evidence"] = References(ids) }),
        ["tasks"] = new JsonArray()
    };
    private static JsonObject Action(string owner, string date, string[] ids) => new()
    {
        ["id"] = "T1", ["topic_id"] = "P1", ["action"] = "提交清单", ["owner"] = owner,
        ["assignment"] = "assigned", ["direction"] = "team",
        ["due"] = new JsonObject { ["raw"] = date, ["strength"] = "firm" }, ["evidence"] = References(ids)
    };
}
