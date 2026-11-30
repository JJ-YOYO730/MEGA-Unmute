using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Tests;

public sealed class MinutesTemplateTests
{
    private const string Placeholder = "__MINUTES_DATA__";

    [Fact]
    public void Approved_resources_keep_the_delivered_bytes_and_unique_template_slot()
    {
        Assert.Equal("91633a467ee1236fe113af08bcf74c35e916d86266257f40bf6cd96e84c07878", ApprovedMinutesTemplate.SourceSha256);
        Assert.Equal("e77a6ea889a30ea21a41ea22743d898752c19f922913d8ad901f2a9862b8db50", ApprovedMinutesTemplate.HtmlSha256);
        Assert.Equal(ApprovedMinutesTemplate.SourceSha256, Hash(ApprovedMinutesTemplate.CanonicalPrompt));
        Assert.Equal(ApprovedMinutesTemplate.HtmlSha256, Hash(ApprovedMinutesTemplate.HtmlTemplate));
        Assert.Equal(2, Occurrences(ApprovedMinutesTemplate.CanonicalPrompt, Placeholder));
        Assert.Equal(1, Occurrences(ApprovedMinutesTemplate.HtmlTemplate, Placeholder));
        Assert.StartsWith("<!doctype html>", ApprovedMinutesTemplate.HtmlTemplate);
        Assert.EndsWith("</html>", ApprovedMinutesTemplate.HtmlTemplate);
        Assert.Contains(ApprovedMinutesTemplate.HtmlTemplate, ApprovedMinutesTemplate.CanonicalPrompt);
        Assert.False(string.IsNullOrWhiteSpace(ApprovedMinutesTemplate.Version));
    }

    [Fact]
    public void Rendering_replaces_only_the_data_slot_and_escapes_script_termination()
    {
        var data = EmptyData();
        data["title"] = "接口 </script><script>alert(1)</script> 与 <字符>";
        var html = ApprovedMinutesTemplate.RenderHtml(data.ToJsonString());
        var halves = ApprovedMinutesTemplate.HtmlTemplate.Split(Placeholder, StringSplitOptions.None);
        Assert.StartsWith(halves[0], html);
        Assert.EndsWith(halves[1], html);
        var injected = html[halves[0].Length..^halves[1].Length];
        Assert.DoesNotContain("<", injected);
        Assert.DoesNotContain(Placeholder, injected);
        Assert.Equal(data["title"]!.GetValue<string>(), JsonNode.Parse(injected)!["title"]!.GetValue<string>());
        Assert.Equal(ApprovedMinutesTemplate.HtmlTemplate, html.Remove(halves[0].Length, injected.Length).Insert(halves[0].Length, Placeholder));
    }

    [Fact]
    public void Html_compatibility_reads_data_without_adopting_returned_markup()
    {
        var data = EmptyData();
        var modelHtml = "<!doctype html><html><body><script>alert('untrusted')</script>"
            + "<script type=\"application/json\" id=\"minutes-data\">" + data.ToJsonString() + "</script></body></html>";
        var parsed = ApprovedMinutesTemplate.ParseData(modelHtml);
        Assert.Equal("接口范围评审", parsed["title"]!.GetValue<string>());
        var rendered = ApprovedMinutesTemplate.RenderHtml(parsed.ToJsonString());
        Assert.DoesNotContain("alert('untrusted')", rendered);
        Assert.Contains("<h2>智能章节</h2>", rendered);
    }

    [Fact]
    public void Empty_data_renders_all_four_sections_and_the_mother_template_empty_messages()
    {
        var text = ApprovedMinutesTemplate.RenderPlainText(EmptyData().ToJsonString());
        var headings = new[] { "结论与决定", "行动项", "讨论过程" };
        var positions = headings.Select(value => text.IndexOf(value, StringComparison.Ordinal)).ToArray();
        Assert.All(positions, position => Assert.True(position >= 0));
        Assert.Equal(positions.OrderBy(position => position).ToArray(), positions);
        Assert.Contains("未记录明确决定。", text);
        Assert.Contains("未记录行动项。", text);
        Assert.Contains("未记录可归纳的讨论内容。", text);
        Assert.DoesNotContain("智能纪要反馈收集", text);
        Assert.DoesNotContain("原话摘录", text);
        Assert.Equal(1, Occurrences(text, "（部分内容由 AI 整理，请以原始录音为准）"));
    }

    [Fact]
    public void Plain_text_keeps_action_labels_and_never_copies_auxiliary_fields()
    {
        var data = EmptyData();
        data["actions"] = JsonNode.Parse("""[{"task":"发送接口清单。","owner":"周工","due":"尽量周五"},{"task":"评估兼容范围。","owner":"","due":""}]""");
        var text = ApprovedMinutesTemplate.RenderPlainText(data.ToJsonString());
        Assert.Contains("• 周工 · 发送接口清单。 · 尽量周五", text);
        Assert.Contains("• 评估兼容范围。", text);
        Assert.Contains("周工", text);
        Assert.Contains("尽量周五", text);
        Assert.DoesNotContain("今日重点", text);
        Assert.DoesNotContain("待确认", text);
    }

    [Fact]
    public void Optional_flow_note_is_valid_through_validation_plain_text_and_rebuild()
    {
        var data = EmptyData();
        data["flow"] = JsonNode.Parse("""{"caption":"准备后核对","steps":[{"title":"准备","items":["整理原文。"]},{"title":"核对","items":["确认范围。"]}]}""");
        ApprovedMinutesTemplate.ValidateData(data);
        Assert.False(data["flow"]!.AsObject().ContainsKey("note"));
        Assert.Contains("准备后核对", ApprovedMinutesTemplate.RenderPlainText(data.ToJsonString()));
        var result = ApprovedMinutesTemplate.Rebuild(data.ToJsonString(), Source([]), new MeetingAuxiliary("", "", [], []));
        Assert.Contains("准备后核对", result.PlainText);
        Assert.Equal("", JsonNode.Parse(result.DataJson)!["flow"]!["note"]!.GetValue<string>());
        Assert.Contains("准备后核对", ApprovedMinutesTemplate.ParseData(result.Html)["flow"]!["caption"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("null-string")]
    [InlineData("null-array")]
    [InlineData("non-string-item")]
    public void Schema_requires_the_canonical_shape_and_its_empty_value_convention(string invalid)
    {
        var data = EmptyData();
        switch (invalid)
        {
            case "missing": data.Remove("chapters"); break;
            case "extra": data["today_digest"] = new JsonObject(); break;
            case "null-string": data["lead"] = null; break;
            case "null-array": data["chapters"] = null; break;
            case "non-string-item": data["board"]!["summary"] = new JsonArray(42); break;
        }
        Assert.Throws<FormatException>(() => ApprovedMinutesTemplate.ValidateData(data));
    }

    [Theory]
    [InlineData("cards")]
    [InlineData("card-items")]
    [InlineData("columns")]
    [InlineData("rows")]
    [InlineData("row-width")]
    [InlineData("flow-one")]
    [InlineData("flow-five")]
    [InlineData("quotes")]
    public void Data_limits_are_rejected_before_the_template_can_silently_slice_content(string invalid)
    {
        var data = EmptyData();
        var board = data["board"]!.AsObject();
        if (invalid == "cards") board["cards"] = new JsonArray(Enumerable.Range(0, 4).Select(_ => Card(1)).ToArray());
        if (invalid == "card-items") board["cards"] = new JsonArray(Card(5));
        if (invalid is "columns" or "rows" or "row-width")
        {
            board["columns"] = new JsonArray(Enumerable.Range(0, invalid == "columns" ? 5 : 2).Select(i => JsonValue.Create("列" + i)).ToArray());
            board["rows"] = new JsonArray(Enumerable.Range(0, invalid == "rows" ? 4 : 1)
                .Select(_ => (JsonNode)new JsonArray(Enumerable.Range(0, invalid == "row-width" ? 1 : board["columns"]!.AsArray().Count)
                    .Select(i => JsonValue.Create("值" + i)).ToArray())).ToArray());
        }
        if (invalid.StartsWith("flow-", StringComparison.Ordinal))
        {
            var steps = new JsonArray(Enumerable.Range(0, invalid == "flow-one" ? 1 : 5)
                .Select(_ => (JsonNode)new JsonObject { ["title"] = "阶段", ["items"] = new JsonArray("事实。") }).ToArray());
            data["flow"] = new JsonObject { ["caption"] = "流程", ["steps"] = steps, ["note"] = "" };
        }
        if (invalid == "quotes") data["quotes"] = new JsonArray(Enumerable.Range(0, 4)
            .Select(_ => (JsonNode)new JsonObject { ["text"] = "原话", ["speaker"] = "", ["why"] = "说明。" }).ToArray());
        Assert.Throws<FormatException>(() => ApprovedMinutesTemplate.ValidateData(data));
    }

    [Fact]
    public void Parser_forces_unknown_calendar_fields_empty_even_if_recording_name_looks_like_a_date()
    {
        var data = EmptyData();
        data["date"] = "2026年11月17日";
        data["meta"] = "11月17日(周二) 10:00 (GMT+08)";
        var source = Source([], name: "20261117_100000.wav");
        Assert.Throws<FormatException>(() => ApprovedMinutesTemplate.ValidateData(data, source));
        var parsed = ApprovedMinutesTemplate.ParseData(data.ToJsonString(), source);
        Assert.Equal("", parsed["date"]!.GetValue<string>());
        Assert.Equal("", parsed["meta"]!.GetValue<string>());
    }

    [Fact]
    public void Parser_uses_the_real_local_meeting_date_instead_of_model_calendar_text()
    {
        var data = EmptyData();
        data["date"] = "2099年1月1日";
        data["meta"] = "伪造日期";
        var source = Source([], start: new DateTimeOffset(2026, 11, 16, 18, 30, 0, TimeSpan.Zero));
        var parsed = ApprovedMinutesTemplate.ParseData(data.ToJsonString(), source);
        Assert.Equal("2026年11月17日", parsed["date"]!.GetValue<string>());
        Assert.Contains("02:30", parsed["meta"]!.GetValue<string>());
        Assert.DoesNotContain("2099", parsed.ToJsonString());
    }

    [Fact]
    public void Quote_accepts_only_source_words_with_added_punctuation()
    {
        var source = Source([Line("L001", "发送清单之后再评估兼容范围", 0, true, "周工")]);
        var data = EmptyData();
        data["quotes"] = JsonNode.Parse("""[{"text":"发送清单之后，再评估兼容范围。","speaker":"周工","why":"先明确资料再评估。"}]""");
        ApprovedMinutesTemplate.ValidateData(data, source);
        data["quotes"]![0]!["text"] = "发送清单之后，立即实施兼容方案。";
        Assert.Throws<FormatException>(() => ApprovedMinutesTemplate.ValidateData(data, source));
    }

    [Fact]
    public void Quote_cannot_join_different_speakers_into_one_utterance()
    {
        var source = Source([Line("L001", "我发送清单", 0, true, "周工"), Line("L002", "我负责审核", 1000, true, "林工")]);
        var data = EmptyData();
        data["quotes"] = JsonNode.Parse("""[{"text":"我发送清单，我负责审核。","speaker":"周工","why":"分工。"}]""");
        Assert.Throws<FormatException>(() => ApprovedMinutesTemplate.ValidateData(data, source));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("person:one", "person:two")]
    [InlineData("chunk:0:speaker:1", "chunk:1:speaker:1")]
    public void Matching_display_name_does_not_allow_cross_line_quote_without_same_stable_identity(string? first, string? second)
    {
        var source = Source([
            Line("L001", "我发送清单", speaker: "周工") with { SpeakerIdentity = first },
            Line("L002", "我负责审核", speaker: "周工") with { SpeakerIdentity = second }
        ]);
        var data = EmptyData();
        data["quotes"] = JsonNode.Parse("""[{"text":"我发送清单，我负责审核。","speaker":"周工","why":"分工。"}]""");
        Assert.Throws<FormatException>(() => ApprovedMinutesTemplate.ValidateData(data, source));
        data["quotes"]![0]!["text"] = "我发送清单。";
        ApprovedMinutesTemplate.ValidateData(data, source);
    }

    [Fact]
    public void Consecutive_lines_with_one_stable_identity_can_form_a_continuous_quote()
    {
        var source = Source([
            Line("L001", "先发送清单", speaker: "周工") with { SpeakerIdentity = "person:one" },
            Line("L002", "再评估范围", speaker: "周工") with { SpeakerIdentity = "person:one" }
        ]);
        var data = EmptyData();
        data["quotes"] = JsonNode.Parse("""[{"text":"先发送清单，再评估范围。","speaker":"周工","why":"先后顺序。"}]""");
        ApprovedMinutesTemplate.ValidateData(data, source);
    }

    [Fact]
    public void Chapter_uses_floored_recording_position_and_does_not_rebase_excerpt()
    {
        var source = Source([Line("L001", "接口方案仍需评估", 3_661_700, true)]);
        var data = EmptyData();
        data["chapters"] = JsonNode.Parse("""[{"at":"01:01:01","title":"接口方案","text":"接口方案仍待评估。"}]""");
        ApprovedMinutesTemplate.ValidateData(data, source);
        data["chapters"]![0]!["at"] = "00:00";
        Assert.Throws<FormatException>(() => ApprovedMinutesTemplate.ValidateData(data, source));
        data["chapters"]![0]!["at"] = "01:01:02";
        Assert.Throws<FormatException>(() => ApprovedMinutesTemplate.ValidateData(data, source));
    }

    [Fact]
    public void Unreliable_timing_never_becomes_a_chapter_timestamp_and_empty_is_valid()
    {
        var source = Source([Line("L001", "接口方案仍需评估", 1000, false)]);
        var data = EmptyData();
        data["chapters"] = JsonNode.Parse("""[{"at":"00:01","title":"接口方案","text":"接口方案仍待评估。"}]""");
        Assert.Throws<FormatException>(() => ApprovedMinutesTemplate.ValidateData(data, source));
        data["chapters"]![0]!["at"] = "";
        ApprovedMinutesTemplate.ValidateData(data, source);
    }

    internal static JsonObject EmptyData() => JsonNode.Parse("""
        {"title":"接口范围评审","date":"","meta":"","board":{"title":"","summary":[],"cardsTitle":"","cards":[],"tableTitle":"","columns":[],"rows":[]},"lead":"","topics":[],"flow":null,"chapters":[],"decisions":[],"actions":[],"quotes":[]}
        """)!.AsObject();

    internal static MeetingTranscript Source(IReadOnlyList<MeetingLine> lines, string name = "合成测试录音", DateTimeOffset? start = null)
        => new(Guid.Parse("aa9df5ba-38d6-4995-9ad9-673f38aeae0a"), name, start, null, null,
            "Asia/Shanghai", true, "合成完整转写", "fixture-v1", lines);

    internal static MeetingLine Line(string id, string text, long? startMs = null, bool reliable = false, string speaker = "说话人 1")
        => new(id, Guid.NewGuid(), 0, int.Parse(id.TrimStart('L')), startMs, startMs + 500, speaker, "已确认", text, reliable);

    private static JsonNode Card(int count) => new JsonObject
    {
        ["title"] = "状态",
        ["items"] = new JsonArray(Enumerable.Range(0, count).Select(i => JsonValue.Create("事实" + i + "。")).ToArray())
    };

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static int Occurrences(string value, string search) => value.Split(search, StringSplitOptions.None).Length - 1;
}
