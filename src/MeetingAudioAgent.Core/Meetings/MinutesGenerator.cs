using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Core.Meetings;

/// <summary>Evidence-checked meetings, with optional bounded extraction for over-capacity transcripts.</summary>
public sealed partial class MinutesGenerator(ITextCompletionClient client) : IMinutesGenerator
{
    internal bool UsesSavedTextService => client is TextCompletionClient;
    private readonly AppSettings? liveSettings;
    public MinutesGenerator(ITextCompletionClient client, AppSettings? settings) : this(client) => liveSettings = settings;

    internal const string PriorSpeakerCodeTemplateVersion = ApprovedMinutesTemplate.Version + "/fact-evidence-refs-v4";
    internal const string SegmentedFactsTemplateVersion = ApprovedMinutesTemplate.Version + "/segmented-facts-v5";
    internal const string ReconciledEvidenceTemplateVersion = ApprovedMinutesTemplate.Version + "/reconciled-evidence-v6";
    internal const string PriorWholeMeetingTemplateVersion = ApprovedMinutesTemplate.Version + "/whole-meeting-evidence-v7";
    internal const string PreviousSpeakerCodeTemplateVersion = ApprovedMinutesTemplate.Version + "/whole-meeting-evidence-v8";
    internal const string PriorEvidenceTemplateVersion = ApprovedMinutesTemplate.Version + "/whole-meeting-evidence-v9";
    internal const string PriorRosterTemplateVersion = ApprovedMinutesTemplate.Version + "/whole-meeting-evidence-v10";
    internal const string PriorTaskTemplateVersion = ApprovedMinutesTemplate.Version + "/whole-meeting-evidence-v11";
    internal const string SpeakerCodeTemplateVersion = ApprovedMinutesTemplate.Version + "/whole-meeting-evidence-v12";
    internal const string WholeMeetingStage = "整场整理";
    internal const string TaskRetryStage = "任务分类不明确，正在自动重试（1/1）";
    internal const string TaskRetryStep = "extract-0001-task-retry";
    internal static bool HasSpeakerCodes(string template) =>
        RequiresConfirmedSpeakerNames(template) || template is PriorWholeMeetingTemplateVersion
            or ReconciledEvidenceTemplateVersion or SegmentedFactsTemplateVersion or PriorSpeakerCodeTemplateVersion;
    internal static bool RequiresConfirmedSpeakerNames(string template) =>
        template is SpeakerCodeTemplateVersion or PriorTaskTemplateVersion or PriorRosterTemplateVersion or PriorEvidenceTemplateVersion or PreviousSpeakerCodeTemplateVersion;
    public string TemplateVersion => SpeakerCodeTemplateVersion;
    private static readonly string FactSystem = MeetingPromptWithoutSelf()
        + """

        【整场证据传输适配 whole-meeting-evidence-v12】
        本次输入为一场按录音顺序排列的会议。lines 每行是按 line_fields 给出的数组。start_ms、end_ms 为录音位置。speaker_identity 是本次会议内稳定的发言人编号。speakers 只给已人工确认的姓名，其余为 null。同名不同编号保持独立。编号和身份字段只用于区分原话归属。coverage 按输入给定。应用用返回的同一个 JSON 对象排版，逐项核对全场，保留后段对早期意见、任务及时间的修订。
        事项和任务的 evidence 只返回从当前输入逐字复制的行号字符串数组，例如 ["L002","L017"]。topics 的 refs 同样只返回行号。此规则覆盖母版中的 quote 示例。省略 quote，应用会用准确行号填入系统保存的原句。同一事实需要多句支持时逐条给出行号。没有原句依据的事项直接省略。行号只用于证据字段。
        owner 只填人名明确的责任人，可用已人工确认的发言人编号或原话明确指派的姓名。有人明确承接但姓名不明时，保留任务、assignment=assigned 和承诺的原句，owner 留空。保留不同交付、承接、被请求方、接收人、条件及期限。把讨论范围、开关、场景和前提写具体。正式决定需要有拍板或达成一致的原句。保留改口、撤回、完成和条件变化的原句。未决信息写在其相关议题的 open 项，取消独立待确认事项字段。
        涉及姓名不明的发言，正文直接写观点、异议、回应或承诺，省略姓名和发言人编号。被点名的人、意见对象和收件人只承担原话里的角色。items 允许 kind=objection 和 kind=commitment。只有会上确实提出而且未解决的工作问题才写 open。发言人的身份、名字、编号、声纹候选以及由此造成的责任人缺名，都省略。不要把这些转写信息写成议题、待办、风险、需要核对的事项或摘要。会上确实没有分工的工作项仍可列出。出现 recognition_warning 的行仅保留录音位置，使用其余清晰原话。
        people 是人物档案中的正式姓名 name 和别名 aliases。只有原话中明确指向同一人且没有歧义时，纪要正文及任务中的人名使用 name。未明确的人名不推定。名单不能确认某行的发言人，发言人身份继续以 speakers 为准。引语和行号照录原始内容。
        转写会把人名写成同音或近音错字。当某个词在上下文中指人，且读音与 people 中某人的 name 或 aliases 相同或只差声调，并且名单里没有其他读音相同的人时，正文、任务和负责人一律写成该人的 name；读音相近但上下文指物、指项目或有两人可能时保持原样。
        正文、任务、负责人和议题里不要出现 S01、S02 这类发言人编号，也不要写“发言人 S01”。已确认身份的人只写姓名；身份未确认的发言直接写观点或承诺，不写编号。
        """;
    private static readonly string TodaySystem = BuildTodaySystem();
    private const int MaxMergeLayers = 5;

    // The standalone template also supports personal reminders. This client has no self field.
    private static string MeetingPromptWithoutSelf()
    {
        var template = MinutesResources.Read("meeting.system.txt", "cf69aa17ce969dffcab5e98edfbe413fb2eded113f432e7f02a55d18926c712a");
        var start = template.IndexOf("• 对每条会后行动", StringComparison.Ordinal);
        var end = template.IndexOf("• 请求无人接单", StringComparison.Ordinal);
        return (template[..start] +
            "• 每条任务只按会上是否有人承接来分类。明确承诺或正式分工用 assignment=assigned、direction=team，姓名不明时保留承诺证据，owner=null。只有请求、无人承接时用 assignment=requested、direction=unassigned、owner=null。不要根据“我”、名单或收件人推断使用者身份。\n" +
            template[end..])
            .Replace("我在等谁", "谁在等交付", StringComparison.Ordinal)
            .Replace("、self、", "、", StringComparison.Ordinal)
            .Replace("self 是使用者已确认的身份，可为 null。", "", StringComparison.Ordinal)
            .Replace("<mine | waiting | team | unassigned>", "<team | unassigned>", StringComparison.Ordinal);
    }

    public async Task<MinutesArtifact> GenerateAsync(MeetingTranscript source, TextApiConfiguration configuration,
        IGenerationCheckpoint checkpoint, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (source.Lines.Count == 0 || source.Lines.All(line => string.IsNullOrWhiteSpace(line.Text)))
            throw new GenerationFailureException("没有可整理的转写原句。");
        if (source.Lines.Any(line => string.IsNullOrWhiteSpace(line.Id))
            || source.Lines.Select(line => line.Id).Distinct(StringComparer.Ordinal).Count() != source.Lines.Count)
            throw new GenerationFailureException("转写原句缺少唯一定位编号。");
        var numberedLines = source.Lines.Select((line, index) => line with { Id = $"L{index + 1:000}" }).ToArray();
        source = source with { PersonRoster = MeetingPersonNames.ForRequest(source, source.PersonRoster) };
        var numbered = source with { Lines = numberedLines };
        var speakers = new MinutesSpeakerLabels(numberedLines, confirmedOnly: true);
        if (numberedLines.All(line => line.RecognitionWarning is not null || string.IsNullOrWhiteSpace(line.Text)))
        {
            const string explanation = "本场转写存在听辨疑点，暂无可核实的会议内容。可核对原录音并修订转写。";
            var local = MinutesPresentation.BuildLocal(source, speakers, new JsonObject
            { ["overview"] = explanation, ["items"] = new JsonArray(), ["topics"] = new JsonArray(), ["tasks"] = new JsonArray() });
            return ApprovedMinutesTemplate.Rebuild(local.ToJsonString(Options), source, new MeetingAuxiliary("", explanation, [], []));
        }
        EnsureConfiguration(configuration);
        ct.ThrowIfCancellationRequested();
        configuration = MeetingGlossary.Effective(configuration, numberedLines);
        if (configuration.MinutesGlossaryError is { } problem) throw new GenerationFailureException(problem);
        if (client is TextCompletionClient transport) configuration = transport.BindForGeneration(configuration);
        var whole = WholeMeetingInput(numbered, speakers);
        MeetingGlossary.AddTo(whole, configuration.MinutesGlossary, numberedLines);
        var system = FactSystem + (whole.ContainsKey("glossary") ? GlossaryGuidance : "");
        var input = whole.ToJsonString(Options);
        var requiredCharacters = (long)system.Length + input.Length + 128;
        if (requiredCharacters > configuration.InputCharacterLimit && !configuration.EnableLongMeetingSplit)
            throw new GenerationFailureException($"整场转写和提示词需要 {requiredCharacters:N0} 字符，当前文本模型输入容量为 {configuration.InputCharacterLimit:N0} 字符。请提高输入容量或在设置中允许分段整理后重试。分段可能额外计费。");
        var lines = numberedLines.Where(line => line.RecognitionWarning is null && MinutesProofQuote.HasWords(line.Text))
            .ToDictionary(line => line.Id, line => line.Text, StringComparer.Ordinal);
        var names = source.PersonRoster is { Count: > 0 } roster ? new MeetingPersonNames(roster) : null;
        var facts = requiredCharacters <= configuration.InputCharacterLimit
            ? await ExtractFactsAsync(system, input, configuration, checkpoint, progress,
                raw => ParseFacts(raw, numbered, lines, names), numberedLines, ct)
            : await GenerateLongMeetingAsync(numbered, speakers, lines, names, configuration, checkpoint, progress, ct);

        ct.ThrowIfCancellationRequested();
        var originalIds = numberedLines.Select((line, index) => (line.Id, OriginalId: source.Lines[index].Id))
            .ToDictionary(line => line.Id, line => line.OriginalId, StringComparer.Ordinal);
        RemapReferences(facts, originalIds);
        OrderAndDeduplicate(facts, source);
        progress?.Report("本地排版");
        var data = MinutesPresentation.BuildLocal(source, speakers, facts);
        var artifact = ApprovedMinutesTemplate.Rebuild(data.ToJsonString(Options), source, BuildAuxiliary(facts, source, speakers, names));
        return new MinutesSpeakerNames(source, confirmedOnly: true).Apply(artifact);
    }

    private async Task<JsonObject> ExtractFactsAsync(string system, string input, TextApiConfiguration configuration,
        IGenerationCheckpoint checkpoint, IProgress<string>? progress, Func<string, JsonObject> parse,
        IReadOnlyList<MeetingLine> sourceLines, CancellationToken ct)
    {
        // Keep the first receipt. Reopening after a crash replays it and follows the same
        // retry key, so a saved retry is reused and an uncertain one is never sent again.
        var step = "extract-0001";
        progress?.Report(WholeMeetingStage);
        while (true)
        {
            try
            {
                return await RequestAsync(step, TextUsagePurpose.MeetingWhole, system, input, configuration, checkpoint, parse, ct, sourceLines);
            }
            catch (GenerationFailureException ex) when (ex.InvalidResponse && !ex.Uncertain
                && ex.InnerException is TaskClassificationException && step != TaskRetryStep)
            {
                ct.ThrowIfCancellationRequested();
                step = TaskRetryStep;
                const string reminder = "\n上次任务分类有误。请按原话重新核对全部任务。只用 assigned/team 或 requested/unassigned，后者执行人必须为空。保留每一项交付及其证据。";
                if (FitsRequest(system + reminder, input, configuration)) system += reminder;
                progress?.Report(TaskRetryStage);
            }
            catch (GenerationFailureException ex) when (ex.InvalidResponse && !ex.Uncertain)
            {
                await checkpoint.InvalidateAsync(step, CancellationToken.None);
                if (step == TaskRetryStep)
                    throw new GenerationFailureException($"已自动重试一次，仍未通过校验。{ex.Message}", stepKey: step, invalidResponse: true, inner: ex);
                throw;
            }
        }
    }

    private static JsonObject WholeMeetingInput(MeetingTranscript source, MinutesSpeakerLabels speakers)
    {
        var people = new JsonObject();
        var lines = new JsonArray();
        var fields = new JsonArray("id", "start_ms", "end_ms", "speaker_identity", "identity", "text");
        var hasWarnings = source.Lines.Any(line => line.RecognitionWarning is not null);
        if (hasWarnings) fields.Add("recognition_warning");
        foreach (var line in source.Lines)
        {
            var code = speakers.Code(line);
            if (code is not null)
            {
                var name = MinutesSpeakerLabels.IsConfirmed(line) && !MinutesIdentityText.IsUnknownRole(line.Speaker) ? line.Speaker : null;
                people.TryAdd(code, JsonValue.Create(name));
            }
            var row = new JsonArray(line.Id, line.ReliableTiming ? line.StartMs : null, line.ReliableTiming ? line.EndMs : null,
                code, line.Identity, line.RecognitionWarning is null ? line.Text : "");
            if (hasWarnings) row.Add(line.RecognitionWarning is null ? null : JsonValue.Create("听辨有疑点"));
            lines.Add(row);
        }
        var roster = new JsonArray((source.PersonRoster ?? []).Select(person => new JsonObject
        {
            ["name"] = person.Name,
            ["aliases"] = new JsonArray(person.Aliases.Select(alias => (JsonNode?)JsonValue.Create(alias)).ToArray())
        }).ToArray());
        return new JsonObject
        {
            ["meeting_id"] = source.MeetingId.ToString(), ["recording_name"] = source.RecordingName,
            ["meeting_start"] = source.StartUtc?.ToString("O"), ["timezone"] = source.TimeZoneId,
            ["coverage"] = source.IsComplete ? "full" : "partial", ["coverage_note"] = source.CoverageMessage,
            ["line_fields"] = fields,
            ["speakers"] = people, ["people"] = roster, ["lines"] = lines
        };
    }

    private static void RemapReferences(JsonObject facts, IReadOnlyDictionary<string, string> originalIds)
    {
        foreach (var topic in ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(facts, "topics")))
        {
            var refs = ApprovedMinutesTemplate.A(topic, "refs");
            for (var i = 0; i < refs.Count; i++) refs[i] = originalIds[refs[i]!.GetValue<string>()];
        }
        foreach (var key in new[] { "items", "tasks" })
            foreach (var item in ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(facts, key)))
                foreach (var proof in Evidence(item)) proof["ref"] = originalIds[Text(proof, "ref")];
    }

    internal TextWorkloadSample? StartWorkload() => (client as TextCompletionClient)?.StartWorkload();
    internal void CompleteWorkload(string configuration, MeetingTranscript source, TimeSpan elapsed, TextWorkloadSample sample)
    {
        if (source.DurationMs is not > 0) return;
        var group = $"{configuration}|{(source.DurationMs.Value + 359_999) / 360_000}|1";
        (client as TextCompletionClient)?.CompleteWorkload(group, 1, elapsed, sample);
    }

    public async Task<DayDigest> GenerateDayAsync(DateOnly day, string timeZoneId, IReadOnlyList<DayMeetingInput> meetings,
        TextApiConfiguration configuration, IGenerationCheckpoint checkpoint, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (meetings.Select(m => m.MeetingId).Distinct().Count() != meetings.Count) throw new GenerationFailureException("今日会议编号重复。");
        // Clean the request copy only. Stored day fingerprints and manually edited inputs remain canonical.
        meetings = meetings.Select(PrepareDayMeeting).OfType<DayMeetingInput>().ToArray();
        if (meetings.Count == 0) return new DayDigest([]);
        EnsureConfiguration(configuration);
        if (client is TextCompletionClient transport) configuration = transport.BindForGeneration(configuration);
        progress?.Report("整理今天的重点");
        var inputs = meetings.Select(DayMeetingNode).ToList();
        // Keep the day request bounded without silently dropping later meetings.
        var groups = PackObjects(inputs, part => DayInput(day, timeZoneId, part, meetings), TodaySystem, configuration);
        var outputs = new List<JsonObject>();
        for (var i = 0; i < groups.Count; i++)
        {
            var allowed = meetings.Select(m => m.MeetingId).ToHashSet();
            outputs.Add(await RequestAsync($"day-extract-{i + 1:0000}", TextUsagePurpose.DayDigest, TodaySystem, DayInput(day, timeZoneId, groups[i], meetings).ToJsonString(Options), configuration, checkpoint,
                raw => ParseDay(raw, day, allowed, meetings), ct));
        }
        for (var layer = 1; outputs.Count > 1 && layer <= MaxMergeLayers; layer++)
        {
            progress?.Report($"合并今日重点第 {layer} 层");
            var grouped = PackObjects(outputs, part => DayInput(day, timeZoneId, part, meetings, true), TodaySystem, configuration);
            var next = new List<JsonObject>();
            for (var i = 0; i < grouped.Count; i++) next.Add(await RequestAsync($"day-merge-{layer}-{i + 1:0000}", TextUsagePurpose.DayDigest, TodaySystem, DayInput(day, timeZoneId, grouped[i], meetings, true).ToJsonString(Options), configuration, checkpoint,
                raw => ParseDay(raw, day, meetings.Select(m => m.MeetingId).ToHashSet(), meetings), ct));
            outputs = next;
        }
        if (outputs.Count != 1) throw new GenerationFailureException("今日重点经多层合并仍超过模型输入容量；请提高输入容量后重试。");
        var result = new List<DayPoint>(); var n = 0;
        foreach (var item in ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(outputs[0], "items")))
        {
            var ids = new List<Guid>(); var refs = new Dictionary<Guid, string[]>();
            foreach (var s in ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(item, "sources")))
            {
                var id = Guid.Parse(ApprovedMinutesTemplate.S(s, "meeting_id")); ids.Add(id);
                refs[id] = ApprovedMinutesTemplate.A(s, "refs").Select(v => v!.GetValue<string>()).Distinct().ToArray();
            }
            var detail = item["detail"]?.GetValue<string>(); var title = ApprovedMinutesTemplate.S(item, "text");
            result.Add(new DayPoint($"D{++n}", string.IsNullOrWhiteSpace(detail) ? title : title + "：" + detail, ids.Distinct().ToArray(), refs));
        }
        return new DayDigest(result);
    }

    private static List<List<JsonObject>> PackObjects(IReadOnlyList<JsonObject> values, Func<IReadOnlyList<JsonObject>, JsonObject> wrap, string system, TextApiConfiguration configuration)
        => TryPackObjects(values, wrap, system, configuration)
            ?? throw new GenerationFailureException("一个完整事实块已超过模型输入容量；请提高输入容量，系统不会截断事实。");

    private static List<List<JsonObject>>? TryPackObjects(IReadOnlyList<JsonObject> values, Func<IReadOnlyList<JsonObject>, JsonObject> wrap, string system, TextApiConfiguration configuration)
    {
        var groups = new List<List<JsonObject>>(); var current = new List<JsonObject>();
        foreach (var item in values)
        {
            if (FitsRequest(system, wrap([.. current, item]).ToJsonString(Options), configuration)) { current.Add(item); continue; }
            if (current.Count > 0) { groups.Add(current); current = []; }
            if (!FitsRequest(system, wrap([item]).ToJsonString(Options), configuration)) return null;
            current.Add(item);
        }
        if (current.Count > 0) groups.Add(current);
        return groups;
    }

    private async Task<T> RequestAsync<T>(string key, TextUsagePurpose purpose, string system, string user, TextApiConfiguration configuration,
        IGenerationCheckpoint checkpoint, Func<string, T> parse, CancellationToken ct, IReadOnlyList<MeetingLine>? sourceLines = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!FitsRequest(system, user, configuration)) throw new GenerationFailureException("当前模型输入容量无法容纳完整提示词和材料；请提高输入容量，系统不会截断材料。", stepKey: key);
        var fingerprint = RequestFingerprint(system, user, configuration);
        string response;
        var usage = checkpoint.UsageContext is { } context ? context with { StepKey = key } : null;
        Task<string> SendAsync(CancellationToken token)
        {
            if (liveSettings is not null && purpose is TextUsagePurpose.MeetingExtract or TextUsagePurpose.MeetingMerge or TextUsagePurpose.MeetingWhole)
            {
                // A queue may outlive its opt-in. Re-check after the limiter as well as before
                // dispatch. Replaying a saved receipt makes no request and needs no new grant.
                void CheckPreferences()
                {
                    if (purpose != TextUsagePurpose.MeetingWhole && !liveSettings.EnableLongMeetingSplit)
                        throw new GenerationFailureException("已关闭分段整理，后续请求已停止。已保存前面成功的步骤。");
                    if (string.IsNullOrWhiteSpace(configuration.MinutesGlossary)) return;
                    // A newly added project can make an existing hint ambiguous, even when
                    // its original entry has not changed. Use the entire frozen transcript.
                    var authorized = sourceLines is null ? null
                        : MeetingGlossary.ForMeeting(liveSettings.MinutesGlossary, sourceLines, out _);
                    if (!MeetingGlossary.Permitted(authorized, configuration.MinutesGlossary))
                        throw new GenerationFailureException("纪要术语已修改，未发送旧术语。请核对设置后重新整理。");
                }
                CheckPreferences();
                if (usage is not null)
                {
                    var previous = usage.BeforeSend;
                    usage = usage with { BeforeSend = async cancellation =>
                    {
                        if (previous is not null) await previous(cancellation);
                        CheckPreferences();
                    }};
                }
            }
            return client.CompleteAsync(configuration, system, user, purpose, usage, token);
        }
        try { response = await checkpoint.GetOrRequestAsync(key, fingerprint, SendAsync, ct); }
        catch (GenerationFailureException ex) when (ex.StepKey is null) { throw new GenerationFailureException(ex.Message, ex.Uncertain, key, ex.InvalidResponse, ex); }
        catch (GenerationFailureException) { throw; }
        catch (ObsoleteMeetingSourceException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { throw new GenerationFailureException("文本请求失败，已保留成功步骤。", true, key, inner: ex); }
        try { return parse(response); }
        catch (GenerationFailureException) { throw; }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or ArgumentException)
        { throw new GenerationFailureException("模型结果未通过结构或证据校验：" + ex.Message, stepKey: key, invalidResponse: true, inner: ex); }
    }

    private string RequestFingerprint(string system, string user, TextApiConfiguration configuration)
    {
        // The split flag is permission, not input. The actual mode, segment and scoped
        // glossary are already in the payload. A different credential must not reuse receipts.
        var binding = configuration.CredentialBinding is { } id ? id.ToString("N") + "\0" : "";
        var normalized = configuration with { EnableLongMeetingSplit = false, MinutesGlossary = null };
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(TemplateVersion + "\0" + binding
            + JsonSerializer.Serialize(normalized, Options) + "\0" + system + "\0" + user)));
    }

    private static JsonObject ParseFacts(string raw, MeetingTranscript source, Dictionary<string, string> lines, MeetingPersonNames? names,
        bool strictReferences = false)
    {
        var fact = ApprovedMinutesTemplate.ReadJsonObject(raw, generated: true);
        if (fact["facts"] is JsonObject wrapped && !fact.ContainsKey("items")) fact = wrapped;
        if (fact["items"] is not JsonArray && fact["tasks"] is not JsonArray)
            throw new FormatException("事实结果缺少事项或任务列表。");
        if (fact["meeting_id"] is not null && (!Guid.TryParse(ApprovedMinutesTemplate.S(fact, "meeting_id"), out var meetingId) || meetingId != source.MeetingId))
            throw new FormatException("事实会议编号错误。");
        fact["meeting_id"] = source.MeetingId.ToString();
        fact["coverage"] = source.IsComplete ? "full" : "partial";
        var legacyNotes = fact["uncertainties"] as JsonArray;
        foreach (var key in new[] { "topics", "items", "tasks" })
            if (fact[key] is null) fact[key] = new JsonArray();
        fact.TryAdd("title", null);
        fact.TryAdd("overview", null);
        KeepFields(fact, "meeting_id", "coverage", "title", "overview", "topics", "items", "tasks");
        NullableString(fact, "title"); NullableString(fact, "overview");
        var topics = ApprovedMinutesTemplate.A(fact, "topics");
        var items = ApprovedMinutesTemplate.A(fact, "items");
        var tasks = ApprovedMinutesTemplate.A(fact, "tasks");
        var hasClaims = topics.Count + items.Count + tasks.Count + (legacyNotes?.Count ?? 0) > 0
            || !string.IsNullOrWhiteSpace(Text(fact, "title")) || !string.IsNullOrWhiteSpace(Text(fact, "overview"));
        var proof = new MinutesFactEvidence(source, names);
        var scopeGuarded = false;
        var discardedEvidence = false;
        var rejectedFacts = false;
        var removedIdentity = CleanIdentityField(fact, "title") | CleanIdentityField(fact, "overview");
        var topicIds = new HashSet<string>(StringComparer.Ordinal); var allIds = new HashSet<string>(StringComparer.Ordinal);
        var affectedTopics = new HashSet<string>(StringComparer.Ordinal);
        foreach (var topic in ApprovedMinutesTemplate.Objects(topics))
        {
            KeepFields(topic, "id", "title", "refs"); var id = ApprovedMinutesTemplate.S(topic, "id");
            if (!System.Text.RegularExpressions.Regex.IsMatch(id, @"^P[1-9]\d*$") || !topicIds.Add(id)) throw new FormatException("议题编号无效或重复。");
            if (MinutesPresentation.IsStandaloneReviewSection(ApprovedMinutesTemplate.S(topic, "title"))) topic["title"] = "相关讨论";
            if (CleanIdentityField(topic, "title"))
            {
                removedIdentity = true;
                if (string.IsNullOrWhiteSpace(Text(topic, "title"))) affectedTopics.Add(id);
            }
            if (topic["refs"] is null) topic["refs"] = new JsonArray();
            var refs = ApprovedMinutesTemplate.A(topic, "refs");
            for (var index = refs.Count - 1; index >= 0; index--)
            {
                if (ReadString(refs[index]) is { } reference && lines.ContainsKey(reference)) continue;
                if (strictReferences) throw new FormatException("长会议题引用的原句超出本次输入。");
                refs.RemoveAt(index);
                affectedTopics.Add(id);
                discardedEvidence = true;
            }
        }
        foreach (var name in new[] { "items", "tasks" })
            foreach (var item in ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(fact, name)).ToArray())
            {
                var id = ApprovedMinutesTemplate.S(item, "id"); var prefix = name == "items" ? "I" : "T";
                if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^" + prefix + @"[1-9]\d*$") || !allIds.Add(id) || !topicIds.Contains(ApprovedMinutesTemplate.S(item, "topic_id"))) throw new FormatException("事项编号或议题引用错误。");
                var body = name == "items" ? "text" : "action";
                ApprovedMinutesTemplate.S(item, body);
                var cleaned = CleanIdentityField(item, body);
                removedIdentity |= cleaned;
                if (cleaned && string.IsNullOrWhiteSpace(Text(item, body)))
                {
                    ApprovedMinutesTemplate.A(fact, name).Remove(item);
                    continue;
                }
                if (name == "items")
                {
                    KeepFields(item, "id", "topic_id", "kind", "text", "evidence"); ApprovedMinutesTemplate.S(item, "text");
                    if (ApprovedMinutesTemplate.S(item, "kind") is not ("decision" or "proposal" or "report" or "risk" or "open" or "objection" or "commitment")) throw new FormatException("事项类型错误。");
                }
                else
                {
                    KeepFields(item, "id", "topic_id", "action", "assignment", "direction", "owner", "requested_from", "recipient", "condition", "due", "evidence");
                    ApprovedMinutesTemplate.S(item, "action");
                    foreach (var key in new[] { "owner", "requested_from", "recipient", "condition" }) { item.TryAdd(key, null); NullableString(item, key); }
                    if (item["due"] is null) item["due"] = new JsonObject();
                    var due = ApprovedMinutesTemplate.O(item, "due");
                    KeepFields(due, "raw", "value", "strength");
                    due.TryAdd("raw", null); due.TryAdd("value", null);
                    if (due["strength"] is null) due["strength"] = "unspecified";
                    NullableString(due, "raw"); NullableString(due, "value");
                    if (ApprovedMinutesTemplate.S(due, "strength") is not ("firm" or "target" or "unspecified")) throw new FormatException("期限确定程度错误。");
                }
                var grounded = TryGroundEvidence(item, lines);
                if (strictReferences && !grounded) throw new FormatException("长会事项或任务缺少本次输入内可核实的逐字原句。");
                if (MinutesIdentityText.IsOwnerOnly(Text(item, body)) && (!grounded || !proof.HasExplicitOwnerQuestion(item)))
                {
                    removedIdentity = true;
                    ApprovedMinutesTemplate.A(fact, name).Remove(item);
                    continue;
                }
                if (!grounded || Text(item, "kind") == "open" && !proof.IsRaisedOpenIssue(item))
                {
                    ApprovedMinutesTemplate.A(fact, name).Remove(item);
                    affectedTopics.Add(Text(item, "topic_id"));
                    discardedEvidence = true;
                    rejectedFacts = true;
                    continue;
                }
                if (name == "tasks")
                {
                    if (proof.ClosedTaskStatement(item) is { } status)
                    {
                        items.Add(new JsonObject
                        {
                            ["id"] = NextFactId(items, "I"), ["topic_id"] = Text(item, "topic_id"),
                            ["kind"] = "report", ["text"] = $"关于“{Text(item, "action")}”，后续原话是“{status}”",
                            ["evidence"] = item["evidence"]!.DeepClone()
                        });
                        tasks.Remove(item);
                    }
                    else if (!proof.NormalizeTask(item)) continue;
                }
                else if (!proof.RestoreDiscussionStatus(item))
                {
                    if (proof.PreserveScopedStatement(item, lines)) scopeGuarded = true;
                    else proof.AttributeDiscussion(item);
                    continue;
                }
                // Do not reintroduce a contradicted decision or obsolete assignment via a heading.
                affectedTopics.Add(Text(item, "topic_id"));
                discardedEvidence = true;
            }
        if (legacyNotes is not null)
        {
            var invalidNotes = FoldLegacyNotes(fact, legacyNotes, lines, proof, ref removedIdentity);
            discardedEvidence |= invalidNotes;
            rejectedFacts |= invalidNotes;
        }
        if (items.Count + tasks.Count == 0)
        {
            if (rejectedFacts || hasClaims && !removedIdentity)
                throw new FormatException("会议事项没有可回查的逐字原句。请核对转写后再整理。");
            fact["title"] = null;
            fact["overview"] = null;
        }
        discardedEvidence |= PruneTopics(topics, items, tasks, affectedTopics);
        if (discardedEvidence) fact["title"] = null;
        if (scopeGuarded || discardedEvidence) fact["overview"] = null;
        return fact;
    }

    private static bool TryGroundEvidence(JsonObject item, IReadOnlyDictionary<string, string> lines)
    {
        if (item["evidence"] is not JsonArray { Count: > 0 } evidence) return false;
        for (var index = 0; index < evidence.Count; index++)
        {
            var candidate = evidence[index];
            var proof = candidate as JsonObject;
            var reference = ReadString(proof is not null ? proof["ref"] : candidate);
            var quoteNode = proof?["quote"];
            var quote = ReadString(quoteNode);
            var exact = reference is not null && (quoteNode is null || quote is not null)
                && lines.TryGetValue(reference, out var line) ? MinutesProofQuote.FromOriginalLine(line, quote) : null;
            // An unverified citation can be the only source claimed for part of the same fact.
            if (exact is null) return false;
            evidence[index] = new JsonObject { ["ref"] = reference, ["quote"] = exact };
        }
        return true;
    }

    private static bool PruneTopics(JsonArray topics, JsonArray items, JsonArray tasks, IReadOnlySet<string> affectedTopics)
    {
        var byTopic = ApprovedMinutesTemplate.Objects(items).Concat(ApprovedMinutesTemplate.Objects(tasks))
            .ToLookup(item => Text(item, "topic_id"), StringComparer.Ordinal);
        var droppedTopic = false;
        foreach (var topic in ApprovedMinutesTemplate.Objects(topics).ToArray())
        {
            var id = Text(topic, "id");
            var refs = byTopic[id].SelectMany(Refs).Distinct(StringComparer.Ordinal).ToArray();
            if (refs.Length == 0)
            {
                topics.Remove(topic);
                droppedTopic = true;
                continue;
            }
            var affected = affectedTopics.Contains(id);
            if (affected) topic["title"] = "相关讨论";
            if (affected || ApprovedMinutesTemplate.A(topic, "refs").Count == 0)
                topic["refs"] = new JsonArray(refs.Select(reference => (JsonNode?)JsonValue.Create(reference)).ToArray());
        }
        return droppedTopic;
    }

    private static bool FoldLegacyNotes(JsonObject fact, JsonArray legacyNotes, Dictionary<string, string> lines, MinutesFactEvidence proof,
        ref bool removedIdentity)
    {
        var topics = ApprovedMinutesTemplate.A(fact, "topics");
        var items = ApprovedMinutesTemplate.A(fact, "items");
        var discarded = false;
        foreach (var candidate in legacyNotes)
        {
            if (candidate is not JsonObject note || ReadString(note["text"]) is not { } value || string.IsNullOrWhiteSpace(value)
                || note["refs"] is not JsonArray references)
            {
                discarded = true;
                continue;
            }
            var cleaned = MinutesIdentityText.Clean(value);
            removedIdentity |= cleaned != value;
            if (string.IsNullOrWhiteSpace(cleaned)) continue;
            var available = references.Select(ReadString).OfType<string>().Where(lines.ContainsKey).ToArray();
            if (available.Length == 0 || available.Length != references.Count) { discarded = true; continue; }
            var refs = available.Distinct(StringComparer.Ordinal).ToArray();
            var topic = topics.OfType<JsonObject>().FirstOrDefault(item => ApprovedMinutesTemplate.A(item, "refs")
                .Any(reference => refs.Contains(reference!.GetValue<string>())));
            if (topic is null)
            {
                topic = new JsonObject { ["id"] = NextFactId(topics, "P"), ["title"] = "讨论情况",
                    ["refs"] = new JsonArray(refs.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()) };
                topics.Add(topic);
            }
            var issue = new JsonObject
            {
                ["id"] = NextFactId(items, "I"), ["topic_id"] = topic["id"]!.DeepClone(), ["kind"] = "open", ["text"] = cleaned,
                ["evidence"] = new JsonArray(refs.Select(id => new JsonObject { ["ref"] = id, ["quote"] = lines[id] }).ToArray())
            };
            if (MinutesIdentityText.IsOwnerOnly(cleaned) && !proof.HasExplicitOwnerQuestion(issue)) removedIdentity = true;
            else if (proof.IsRaisedOpenIssue(issue)) items.Add(issue);
            else discarded = true;
        }
        return discarded;
    }

    private static bool CleanIdentityField(JsonObject item, string key)
    {
        if (ReadString(item[key]) is not { } text) return false;
        var cleaned = MinutesIdentityText.Clean(text);
        if (cleaned == text) return false;
        item[key] = cleaned;
        return true;
    }
    private static void KeepFields(JsonObject value, params string[] keys)
    {
        foreach (var field in value.Select(pair => pair.Key).Where(key => !keys.Contains(key, StringComparer.Ordinal)).ToArray())
            value.Remove(field);
    }
    private static void OrderAndDeduplicate(JsonObject facts, MeetingTranscript source)
    {
        var positions = source.Lines.Select((line, position) => (line.Id, position)).ToDictionary(value => value.Id, value => value.position, StringComparer.Ordinal);
        void Replace(JsonArray target, IEnumerable<JsonNode> ordered)
        {
            var nodes = ordered.ToArray();
            target.Clear();
            foreach (var node in nodes) target.Add(node);
        }
        foreach (var key in new[] { "items", "tasks" })
        {
            var array = ApprovedMinutesTemplate.A(facts, key);
            var ordered = ApprovedMinutesTemplate.Objects(array).OrderBy(item => Refs(item).Min(id => positions[id]));
            var kept = new List<JsonObject>();
            foreach (var item in ordered)
            {
                var duplicate = kept.FirstOrDefault(previous => SameFactContent(previous, item));
                if (duplicate is null) kept.Add(item);
                else
                {
                    var evidence = ApprovedMinutesTemplate.A(duplicate, "evidence");
                    foreach (var proof in Evidence(item).Where(proof => !Covers(Evidence(duplicate), proof)))
                        evidence.Add(proof.DeepClone());
                }
            }
            Replace(array, kept);
            foreach (var item in kept)
            {
                var evidence = ApprovedMinutesTemplate.A(item, "evidence");
                Replace(evidence, Evidence(item).OrderBy(proof => positions[ApprovedMinutesTemplate.S(proof, "ref")]));
            }
        }
        var topics = ApprovedMinutesTemplate.A(facts, "topics");
        foreach (var topic in ApprovedMinutesTemplate.Objects(topics))
        {
            var refs = ApprovedMinutesTemplate.A(topic, "refs");
            Replace(refs, refs.OfType<JsonValue>().DistinctBy(value => value.GetValue<string>())
                .OrderBy(value => positions[value.GetValue<string>()]));
        }
        Replace(topics, ApprovedMinutesTemplate.Objects(topics).OrderBy(topic =>
            ApprovedMinutesTemplate.A(topic, "refs").Min(value => positions[value!.GetValue<string>()])));
    }

    private static IEnumerable<JsonObject> Evidence(JsonObject item) => ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(item, "evidence"));
    private static bool Covers(IEnumerable<JsonObject> candidates, JsonObject evidence)
    {
        var reference = ApprovedMinutesTemplate.S(evidence, "ref");
        var quote = ApprovedMinutesTemplate.S(evidence, "quote");
        return candidates.Any(candidate => ApprovedMinutesTemplate.S(candidate, "ref") == reference
            && ApprovedMinutesTemplate.S(candidate, "quote").Contains(quote, StringComparison.Ordinal));
    }
    private static bool SameFactContent(JsonObject left, JsonObject right) => left
        .Where(pair => pair.Key is not ("id" or "evidence"))
        .All(pair => pair.Key is "text" or "action"
            ? TextKey(Text(left, pair.Key)) == TextKey(Text(right, pair.Key))
            : JsonNode.DeepEquals(pair.Value, right[pair.Key]));
    private static string TextKey(string value) => value.Normalize(NormalizationForm.FormKC).Trim().TrimEnd('。', '.', '！', '!', '；', ';');
    private static string Text(JsonObject node, string key) => node[key]?.GetValue<string>() ?? "";
    private static string? ReadString(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static string NextFactId(JsonArray values, string prefix)
    {
        var taken = ApprovedMinutesTemplate.Objects(values).Select(value => ApprovedMinutesTemplate.S(value, "id")).ToHashSet(StringComparer.Ordinal);
        var next = values.Count + 1;
        while (taken.Contains(prefix + next)) next++;
        return prefix + next;
    }
    private static void NullableString(JsonObject value, string key) { if (value[key] is not null) ApprovedMinutesTemplate.S(value, key); }
    private static void ValidateRefs(JsonArray refs, Dictionary<string, string> lines) { if (refs.Count == 0) throw new FormatException("条目缺原句编号。"); foreach (var reference in refs) if (reference is not JsonValue value || !value.TryGetValue<string>(out var id) || !lines.ContainsKey(id)) throw new FormatException("原句编号无法回查。"); }
    private static MeetingAuxiliary BuildAuxiliary(JsonObject facts, MeetingTranscript source, MinutesSpeakerLabels speakers,
        MeetingPersonNames? names)
    {
        var highlights = new List<EvidencePoint>();
        var decisions = new List<EvidencePoint>();
        var proofs = new MinutesFactEvidence(source, names);
        var tasks = new List<MeetingActionEvidence>();
        foreach (var item in ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(facts, "items")))
        {
            var id = ApprovedMinutesTemplate.S(item, "id"); var text = ApprovedMinutesTemplate.S(item, "text"); var refs = Refs(item);
            var point = new EvidencePoint(id, text, refs);
            if (Text(item, "kind") != "open") highlights.Add(point);
            if (Text(item, "kind") == "decision") decisions.Add(point);
        }
        foreach (var task in ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(facts, "tasks")))
        {
            tasks.Add(proofs.BuildTask(task));
            var text = ApprovedMinutesTemplate.S(task, "action");
            if (task["condition"] is not null) text += "；条件：" + task["condition"]!.GetValue<string>();
            var due = ApprovedMinutesTemplate.O(task, "due"); if (due["raw"] is not null) text += "；期限：" + due["raw"]!.GetValue<string>();
            if (task["owner"] is not null) text += "；执行人：" + speakers.Display(task["owner"]!.GetValue<string>());
            var point = new EvidencePoint(ApprovedMinutesTemplate.S(task, "id"), text, Refs(task));
            if (ApprovedMinutesTemplate.S(task, "assignment") == "assigned") highlights.Add(point);
        }
        return new MeetingAuxiliary(Text(facts, "title"), Text(facts, "overview"), highlights, [])
        {
            ActionEvidence = tasks,
            DecisionEvidence = decisions
        };
    }
    private static string[] Refs(JsonObject item) => ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(item, "evidence")).Select(e => ApprovedMinutesTemplate.S(e, "ref")).Distinct().ToArray();

    internal static DayMeetingInput? PrepareDayMeeting(DayMeetingInput meeting)
    {
        if (meeting.IsManualEdit) return meeting;
        var original = meeting.Auxiliary;
        var highlights = original.Highlights.Select(point => point with { Text = MinutesIdentityText.Clean(point.Text) })
            .Where(point => !string.IsNullOrWhiteSpace(point.Text)).ToArray();
        var title = meeting.Title == original.Title ? MinutesIdentityText.Clean(meeting.Title) : meeting.Title;
        var summary = MinutesIdentityText.Clean(meeting.Summary);
        if (original.Summary.Length > 0 && meeting.Summary.EndsWith(original.Summary, StringComparison.Ordinal))
        {
            var cleaned = MinutesIdentityText.Clean(original.Summary);
            if (cleaned != original.Summary)
                summary = cleaned.Length == 0 ? "" : meeting.Summary[..^original.Summary.Length] + cleaned;
        }
        if (highlights.Length == 0 && string.IsNullOrWhiteSpace(summary)
            && (original.Highlights.Count > 0 || summary != meeting.Summary || title != meeting.Title))
            return null;
        return meeting with { Title = title, Summary = summary, Auxiliary = original with { Highlights = highlights } };
    }

    internal static JsonObject DayMeetingNode(DayMeetingInput meeting)
    {
        if (meeting.IsManualEdit)
        {
            if (string.IsNullOrWhiteSpace(meeting.CurrentBody)) throw new GenerationFailureException("人工纪要缺少当前正文，无法整理今日重点。");
            // The caller may still carry old Auxiliary values. Never send them as current facts.
            return new JsonObject
            {
                ["meeting_id"] = meeting.MeetingId.ToString(), ["title"] = meeting.Title,
                ["authority"] = "manual_current_body", ["current_body"] = meeting.CurrentBody
            };
        }
        return new JsonObject
        {
            ["meeting_id"] = meeting.MeetingId.ToString(), ["title"] = meeting.Title,
            ["authority"] = "verified_meeting_facts", ["summary"] = meeting.Summary,
            ["highlights"] = JsonSerializer.SerializeToNode(meeting.Auxiliary.Highlights, Options)
        };
    }

    private static JsonObject DayInput(DateOnly day, string zone, IReadOnlyList<JsonObject> values,
        IReadOnlyList<DayMeetingInput> originals, bool merge = false)
    {
        var ids = merge
            ? values.SelectMany(value => ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(value, "items")))
                .SelectMany(item => ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(item, "sources")))
                .Select(source => Guid.Parse(ApprovedMinutesTemplate.S(source, "meeting_id"))).ToHashSet()
            : values.Select(value => Guid.Parse(ApprovedMinutesTemplate.S(value, "meeting_id"))).ToHashSet();
        var authorities = originals.Where(meeting => ids.Contains(meeting.MeetingId)).Select(meeting => (JsonNode?)new JsonObject
        {
            ["meeting_id"] = meeting.MeetingId.ToString(),
            ["authority"] = meeting.IsManualEdit ? "manual_current_body" : "verified_meeting_facts",
            ["refs_policy"] = meeting.IsManualEdit ? "empty_only_current_body_has_no_original_line_mapping" : "known_original_line_ids_required"
        }).ToArray();
        return new JsonObject
        {
            ["day"] = day.ToString("yyyy-MM-dd"), ["mode"] = "today", ["timezone"] = zone,
            ["coverage"] = "仅覆盖输入已收录会议，不代表全天", ["merge"] = merge,
            ["source_authorities"] = new JsonArray(authorities),
            ["meetings"] = new JsonArray(values.Select(value => (JsonNode?)value.DeepClone()).ToArray())
        };
    }
    private static JsonObject ParseDay(string raw, DateOnly day, HashSet<Guid> allowed, IReadOnlyList<DayMeetingInput> meetings)
    {
        var data = ApprovedMinutesTemplate.ReadJsonObject(raw, generated: true);
        ApprovedMinutesTemplate.Keys(data, "day", "mode", "coverage", "overview", "items");
        if (ApprovedMinutesTemplate.S(data, "day") != day.ToString("yyyy-MM-dd") || ApprovedMinutesTemplate.S(data, "mode") != "today") throw new FormatException("今日重点的日期或模式错误。");
        ApprovedMinutesTemplate.S(data, "coverage"); NullableString(data, "overview");
        if (data["overview"]?.GetValue<string>().Length > 30) throw new FormatException("今日概览超过30字。");
        foreach (var item in ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(data, "items"), 5))
        {
            ApprovedMinutesTemplate.Keys(item, "text", "detail", "sources"); ApprovedMinutesTemplate.S(item, "text"); NullableString(item, "detail");
            var sources = ApprovedMinutesTemplate.A(item, "sources"); if (sources.Count == 0) throw new FormatException("今日重点缺会议来源。");
            foreach (var source in ApprovedMinutesTemplate.Objects(sources))
            {
                ApprovedMinutesTemplate.Keys(source, "meeting_id", "refs");
                if (!Guid.TryParse(ApprovedMinutesTemplate.S(source, "meeting_id"), out var id) || !allowed.Contains(id)) throw new FormatException("今日重点引用了输入集合以外的会议。");
                var meeting = meetings.Single(m => m.MeetingId == id);
                if (meeting.IsManualEdit)
                {
                    if (ApprovedMinutesTemplate.A(source, "refs").Count != 0) throw new FormatException("人工纪要没有原句映射，不能沿用旧原句编号。");
                    continue;
                }
                var known = meeting.Auxiliary.Highlights.SelectMany(p => p.LineIds).Distinct(StringComparer.Ordinal).ToDictionary(k => k, k => k, StringComparer.Ordinal);
                ValidateRefs(ApprovedMinutesTemplate.A(source, "refs"), known);
            }
        }
        return data;
    }
    private static string BuildTodaySystem()
    {
        var extension = MinutesResources.Read("extensions.md", "dcf95c36a463044117ee18bb3cc473b7b69ad3471dd607c608e80bb00c6defdc");
        var start = extension.IndexOf("## 今天的重点与这一天", StringComparison.Ordinal); var end = extension.IndexOf("## 替你做", start, StringComparison.Ordinal);
        return extension[start..end] + "\n【首页传输适配 v2】本次仅today模式，输出固定JSON形状不变。每场输入的authority明确该场内容依据。authority=manual_current_body时，current_body为当前人工纪要，是该场本轮唯一内容依据；不使用旧机器摘要、旧重点或旧未决项，不声称人工修改已经逐字核验。人工正文没有可靠原句映射，引用该会议的sources.refs必须为[]，只保留真实meeting_id，不能把旧LineIds或编造编号配给新主张。authority=verified_meeting_facts时，输入是已逐字核验、保留LineIds的自动抽取事实和未决项；逐字核验不代表独立核验事实，来源需复制实际LineIds为非空refs。两种来源都必须复制输入实际meeting_id，不能引用输入之外的会议。各会议冲突口径须分别保留，不能改写为已统一。仅生成重点，不生成提醒、不外发消息、不分配或关闭任务。merge时上层items仅为候选，source_authorities持续标明每场authority和refs_policy；人工来源仍只使用当前人工正文生成的候选并保持refs=[]，自动来源保留已有原句定位，再选最多五条。若某场纪要注明分段纪要待核对，引用其事项时保留待核对状态。自动纪要的发言人编号只用于定位，转写发言人缺名、待核对或声纹候选不形成今日重点。";
    }
    private static readonly JsonSerializerOptions Options = ApprovedMinutesTemplate.JsonOptions;
    private static bool FitsRequest(string system, string user, TextApiConfiguration config) => (long)system.Length + user.Length + 128 <= config.InputCharacterLimit;
    private static void EnsureConfiguration(TextApiConfiguration config) { if (config.InputCharacterLimit < 1024 || config.OutputTokenLimit < 256) throw new GenerationFailureException("文本模型输入/输出容量设置过小。"); }
}
