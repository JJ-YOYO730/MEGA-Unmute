using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;

namespace MeetingAudioAgent.Core.Meetings;

/// <summary>The approved document is immutable; only its JSON data block is populated.</summary>
public static class ApprovedMinutesTemplate
{
    public const string Version = "approved-feishu-91633a46-json-transport-v2";
    public const string SourceSha256 = "91633a467ee1236fe113af08bcf74c35e916d86266257f40bf6cd96e84c07878";
    public const string HtmlSha256 = "e77a6ea889a30ea21a41ea22743d898752c19f922913d8ad901f2a9862b8db50";
    public const string Placeholder = "__MINUTES_DATA__";
    private static readonly Lazy<string> Prompt = new(() => MinutesResources.Read("approved-minutes-prompt.txt", SourceSha256));
    private static readonly Lazy<string> Template = new(() =>
    {
        var value = MinutesResources.Read("approved-minutes.html", HtmlSha256);
        var start = CanonicalPrompt.IndexOf("【固定 HTML 母版开始】", StringComparison.Ordinal);
        start = CanonicalPrompt.IndexOf("<!doctype html>", start, StringComparison.Ordinal);
        var end = CanonicalPrompt.IndexOf("</html>", start, StringComparison.Ordinal) + "</html>".Length;
        if (value != CanonicalPrompt[start..end] || value.Split(Placeholder).Length != 2)
            throw new InvalidOperationException("固定纪要母版校验失败。");
        return value;
    });
    public static string CanonicalPrompt => Prompt.Value;
    public static string HtmlTemplate => Template.Value;
    internal static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static MinutesArtifact Rebuild(string dataJson, MeetingTranscript source, MeetingAuxiliary auxiliary) =>
        Rebuild(dataJson, source, auxiliary, null);

    internal static MinutesArtifact Rebuild(string dataJson, MeetingTranscript source, MeetingAuxiliary auxiliary,
        MinutesSpeakerNames? speakerNames)
    {
        var normalized = ParseData(dataJson, source, speakerNames).ToJsonString(JsonOptions);
        var data = ParseData(normalized);
        var lead = S(data, "lead");
        var summary = lead.Length > 0 ? lead : string.Join("；", A(O(data, "board"), "summary").Select(v => v!.GetValue<string>()));
        return new MinutesArtifact(normalized, RenderHtml(normalized), RenderPlainText(normalized),
            auxiliary with { Title = S(data, "title"), Summary = summary.Length > 0 ? summary : auxiliary.Summary });
    }

    public static JsonObject ParseData(string modelResponse, MeetingTranscript? source = null) => ParseData(modelResponse, source, null);

    private static JsonObject ParseData(string modelResponse, MeetingTranscript? source, MinutesSpeakerNames? speakerNames)
    {
        var data = ReadJsonObject(modelResponse, allowLegacyDataBlock: true);
        if (data["flow"] is JsonObject flow && !flow.ContainsKey("note")) flow["note"] = "";
        if (source is not null)
        {
            var (date, meta) = SourceMetadata(source);
            data["date"] = date; data["meta"] = meta;
        }
        ValidateData(data, source, speakerNames);
        return data;
    }

    internal static JsonObject ReadJsonObject(string response, bool allowLegacyDataBlock = false, bool generated = false)
    {
        var input = response.Trim().TrimStart('\uFEFF');
        if (generated)
        {
            var start = input.IndexOf('{');
            if (start < 0) throw new FormatException("纪要必须为 JSON 对象。");
            var depth = 0; var quoted = false; var escaped = false;
            for (var i = start; i < input.Length; i++)
            {
                var c = input[i];
                if (quoted)
                {
                    if (escaped) escaped = false;
                    else if (c == '\\') escaped = true;
                    else if (c == '"') quoted = false;
                }
                else if (c == '"') quoted = true;
                else if (c == '{') depth++;
                else if (c == '}' && --depth == 0) { input = input[start..(i + 1)]; break; }
            }
        }
        if (allowLegacyDataBlock && !input.StartsWith('{'))
        {
            // Read the data envelope only. The application always uses its own renderer.
            var matches = Regex.Matches(input, "<script\\b(?=[^>]*\\bid\\s*=\\s*[\"']minutes-data[\"'])(?=[^>]*\\btype\\s*=\\s*[\"']application/json[\"'])[^>]*>(.*?)</script\\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (matches.Count != 1) throw new FormatException("模型未返回唯一的纪要 JSON 数据块。");
            input = matches[0].Groups[1].Value;
        }
        var options = new JsonDocumentOptions { MaxDepth = 64, AllowTrailingCommas = generated };
        using var document = JsonDocument.Parse(input, options);
        RejectDuplicateKeys(document.RootElement);
        var result = JsonNode.Parse(input, documentOptions: options) as JsonObject ?? throw new FormatException("纪要必须为 JSON 对象。");
        if (generated) NormalizeFormat(result);
        return result;
    }

    private static void NormalizeFormat(JsonNode node)
    {
        if (node is JsonObject obj)
            foreach (var pair in obj.ToArray())
            {
                if (pair.Value is JsonValue value && value.TryGetValue<string>(out var text))
                    obj[pair.Key] = pair.Key == "label" ? text.Trim().TrimEnd(':', '：').TrimEnd() : text.Trim();
                else if (pair.Value is { } child) NormalizeFormat(child);
            }
        else if (node is JsonArray array)
            foreach (var child in array) if (child is not null) NormalizeFormat(child);
    }

    public static void ValidateData(JsonObject data, MeetingTranscript? source = null) => ValidateData(data, source, null);

    private static void ValidateData(JsonObject data, MeetingTranscript? source, MinutesSpeakerNames? speakerNames)
    {
        Keys(data, "title", "date", "meta", "board", "lead", "topics", "flow", "chapters", "decisions", "actions", "quotes");
        foreach (var name in new[] { "title", "date", "meta", "lead" }) S(data, name);
        var board = O(data, "board");
        Keys(board, "title", "summary", "cardsTitle", "cards", "tableTitle", "columns", "rows");
        foreach (var name in new[] { "title", "cardsTitle", "tableTitle" }) S(board, name);
        Strings(A(board, "summary"), 3);
        foreach (var card in Objects(A(board, "cards"), 3)) { Keys(card, "title", "items"); S(card, "title"); Strings(A(card, "items"), 4); }
        var columns = A(board, "columns"); Strings(columns, 4);
        var rows = A(board, "rows"); Limit(rows, 3);
        foreach (var row in rows) { var cells = row as JsonArray ?? throw new FormatException("表格行必须为数组。"); Strings(cells); if (cells.Count != columns.Count) throw new FormatException("表格列数与行宽不一致。"); }
        if ((columns.Count == 0) != (rows.Count == 0)) throw new FormatException("表头与表格数据必须同时有内容。");
        foreach (var topic in Objects(A(data, "topics")))
        {
            Keys(topic, "title", "groups"); S(topic, "title");
            foreach (var group in Objects(A(topic, "groups")))
            {
                Keys(group, "title", "items"); S(group, "title");
                foreach (var item in Objects(A(group, "items"))) { Keys(item, "label", "text"); if (S(item, "label").EndsWith('：') || S(item, "label").EndsWith(':')) throw new FormatException("短标签不能包含末尾冒号。"); S(item, "text"); }
            }
        }
        if (data["flow"] is not null)
        {
            var flow = O(data, "flow");
            if (flow.ContainsKey("note")) { Keys(flow, "caption", "steps", "note"); S(flow, "note"); }
            else Keys(flow, "caption", "steps");
            S(flow, "caption");
            var steps = A(flow, "steps"); if (steps.Count is < 2 or > 4) throw new FormatException("流程图须为2至4个真实阶段。");
            foreach (var step in Objects(steps)) { Keys(step, "title", "items"); S(step, "title"); Strings(A(step, "items")); }
        }
        long previous = -1;
        var knownTimes = source?.Lines.Where(l => l.ReliableTiming && l.StartMs >= 0).Select(l => FormatTime(l.StartMs!.Value)).ToHashSet();
        foreach (var chapter in Objects(A(data, "chapters")))
        {
            Keys(chapter, "at", "title", "text"); var at = S(chapter, "at"); S(chapter, "title"); S(chapter, "text");
            if (at.Length == 0) continue;
            var seconds = ParseTime(at);
            if (seconds < previous || knownTimes is not null && !knownTimes.Contains(at)) throw new FormatException("章节时间缺少可靠转写依据或顺序错误。");
            previous = seconds;
        }
        foreach (var decision in Objects(A(data, "decisions"))) { Keys(decision, "outcome", "problem", "options", "basis"); S(decision, "outcome"); S(decision, "problem"); Strings(A(decision, "options")); S(decision, "basis"); }
        foreach (var action in Objects(A(data, "actions"))) { Keys(action, "task", "owner", "due"); S(action, "task"); S(action, "owner"); S(action, "due"); }
        var speakers = source is null ? null : new MinutesSpeakerLabels(source.Lines);
        foreach (var quote in Objects(A(data, "quotes"), 3))
        {
            Keys(quote, "text", "speaker", "why"); var text = S(quote, "text"); var speaker = S(quote, "speaker"); S(quote, "why");
            if (text.Length == 0) throw new FormatException("空引语应省略。");
            if (source is not null && !IsSourceQuote(source, speakers!, speaker, text)
                && speakerNames?.MatchesQuote(source, speakers!, speaker, text) != true)
                throw new FormatException("金句不是同一说话人的连续原话。");
        }
        if (source is not null)
        {
            var (date, meta) = SourceMetadata(source);
            if (S(data, "date") != date || S(data, "meta") != meta) throw new FormatException("会议日期或元信息与真实输入不符。");
        }
    }

    public static string RenderHtml(string dataJson)
    {
        var data = ParseData(dataJson);
        var json = data.ToJsonString(JsonOptions).Replace("<", "\\u003c", StringComparison.Ordinal);
        return HtmlTemplate.Replace(Placeholder, json, StringComparison.Ordinal);
    }

    /// <summary>Current plain-text layout for any stored version; falls back to the saved text if the data cannot be read.</summary>
    public static string CurrentPlainText(MinutesArtifact artifact)
    {
        try { return RenderPlainText(artifact.DataJson); }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException) { return artifact.PlainText; }
    }

    public static string RenderPlainText(string dataJson)
    {
        // Export order mirrors the reading page: summary, decisions, actions, discussion, supporting quotes.
        var data = ParseData(dataJson); var text = new StringBuilder();
        void Line(string value = "") => text.AppendLine(value);
        string Rich(string value) => Regex.Replace(value, @"\*\*([^*
]{1,24})\*\*", "$1");
        Line(S(data, "title") + (S(data, "date") is { Length: > 0 } date ? "  " + date : ""));
        if (S(data, "meta").Length > 0) Line(S(data, "meta"));
        Line();
        var board = O(data, "board"); var hasBoard = A(board, "summary").Count + A(board, "cards").Count + A(board, "rows").Count > 0;
        if (S(data, "lead").Length > 0 || hasBoard)
        {
            Line("概要");
            if (S(data, "lead").Length > 0) Line(Rich(S(data, "lead")));
            foreach (var s in A(board, "summary")) Line("• " + Rich(s!.GetValue<string>()));
            foreach (var card in Objects(A(board, "cards"))) { Line(S(card, "title")); foreach (var s in A(card, "items")) Line("  • " + Rich(s!.GetValue<string>())); }
            if (A(board, "rows").Count > 0) { Line(string.Join(" | ", A(board, "columns").Select(s => s!.GetValue<string>()))); foreach (var row in A(board, "rows").OfType<JsonArray>()) Line(string.Join(" | ", row.Select(s => Rich(s!.GetValue<string>())))); }
            Line();
        }
        Line("结论与决定");
        var n = 0;
        foreach (var d in Objects(A(data, "decisions")))
        {
            Line($"{++n:00}  {S(d, "outcome")}");
            if (S(d, "problem").Length > 0) Line("    问题：" + S(d, "problem"));
            foreach (var option in A(d, "options")) Line("    方案：" + option!.GetValue<string>());
            if (S(d, "basis").Length > 0) Line("    依据：" + S(d, "basis"));
        }
        if (A(data, "decisions").Count == 0) Line("未记录明确决定。");
        Line();
        Line("行动项");
        foreach (var a in Objects(A(data, "actions")))
            Line("• " + (S(a, "owner").Length > 0 ? S(a, "owner") + " · " : "") + S(a, "task") + (S(a, "due").Length > 0 ? " · " + S(a, "due") : ""));
        if (A(data, "actions").Count == 0) Line("未记录行动项。");
        Line();
        Line("讨论过程");
        foreach (var topic in Objects(A(data, "topics")))
        {
            Line(S(topic, "title"));
            foreach (var group in Objects(A(topic, "groups")))
            {
                if (S(group, "title").Length > 0) Line("  " + S(group, "title"));
                foreach (var item in Objects(A(group, "items"))) Line("  • " + (S(item, "label").Length > 0 ? S(item, "label") + "：" : "") + S(item, "text"));
            }
        }
        if (A(data, "topics").Count == 0)
            foreach (var chapter in Objects(A(data, "chapters"))) { Line((S(chapter, "at").Length > 0 ? S(chapter, "at") + "  " : "") + S(chapter, "title")); Line("  " + S(chapter, "text")); }
        if (A(data, "topics").Count == 0 && A(data, "chapters").Count == 0) Line("未记录可归纳的讨论内容。");
        if (data["flow"] is JsonObject flow && A(flow, "steps").Count > 0)
        {
            Line(); Line(S(flow, "caption").Length > 0 ? S(flow, "caption") : "讨论流程"); var k = 0;
            foreach (var step in Objects(A(flow, "steps"))) { Line($"{++k}. {S(step, "title")}"); foreach (var s in A(step, "items")) Line("  • " + s!.GetValue<string>()); }
        }
        if (A(data, "quotes").Count > 0)
        {
            Line(); Line("原话摘录");
            foreach (var q in Objects(A(data, "quotes"))) Line("「" + S(q, "text") + "」" + (S(q, "speaker").Length > 0 ? "  —— " + S(q, "speaker") : ""));
        }
        Line(); Line("（部分内容由 AI 整理，请以原始录音为准）");
        return text.ToString();
    }

    internal static string FormatTime(long milliseconds) { var seconds = milliseconds / 1000; return seconds >= 3600 ? $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}" : $"{seconds / 60:00}:{seconds % 60:00}"; }
    internal static (string Date, string Meta) SourceMetadata(MeetingTranscript source)
    {
        if (source.StartUtc is not { } start || string.IsNullOrWhiteSpace(source.TimeZoneId)) return ("", "");
        TimeZoneInfo zone; try { zone = MeetingTime.GetTimeZone(source.TimeZoneId); } catch (ArgumentException) { return ("", ""); }
        var local = TimeZoneInfo.ConvertTime(start, zone); var offset = local.Offset;
        var sign = offset < TimeSpan.Zero ? "-" : "+"; var abs = offset.Duration();
        var gmt = $"GMT{sign}{abs.Hours:00}" + (abs.Minutes == 0 ? "" : $":{abs.Minutes:00}");
        return ($"{local.Year}年{local.Month}月{local.Day}日", $"{local.Month}月{local.Day}日(周{new[] { "日", "一", "二", "三", "四", "五", "六" }[(int)local.DayOfWeek]}) {local:HH:mm} ({gmt})");
    }
    internal static JsonArray A(JsonObject value, string key) => value[key] as JsonArray ?? throw new FormatException($"{key} 必须为数组。");
    internal static JsonObject O(JsonObject value, string key) => value[key] as JsonObject ?? throw new FormatException($"{key} 必须为对象。");
    internal static string S(JsonObject value, string key) => value[key] is JsonValue node && node.TryGetValue<string>(out var text) ? text : throw new FormatException($"{key} 必须为字符串，未知用空字符串。");
    internal static void Keys(JsonObject value, params string[] keys) { if (value.Count != keys.Length || keys.Any(k => !value.ContainsKey(k))) throw new FormatException("JSON 字段不符合固定结构。"); }
    internal static IEnumerable<JsonObject> Objects(JsonArray array, int max = int.MaxValue) { Limit(array, max); foreach (var node in array) yield return node as JsonObject ?? throw new FormatException("数组项必须为对象。"); }
    private static void Strings(JsonArray value, int max = int.MaxValue) { Limit(value, max); foreach (var node in value) if (node is not JsonValue item || !item.TryGetValue<string>(out _)) throw new FormatException("数组项必须为字符串。"); }
    private static void Limit(JsonArray value, int max) { if (value.Count > max) throw new FormatException("内容超过固定母版容量，应将细节移至正文。"); }
    private static long ParseTime(string at) { if (!Regex.IsMatch(at, @"^(?:\d{2,}:)?[0-5]\d:[0-5]\d$")) throw new FormatException("章节时间格式错误。"); var parts = at.Split(':').Select(s => long.Parse(s, CultureInfo.InvariantCulture)).ToArray(); var seconds = parts.Length == 3 ? parts[0] * 3600 + parts[1] * 60 + parts[2] : parts[0] * 60 + parts[1]; if (FormatTime(seconds * 1000) != at) throw new FormatException("章节时间未采用规范录音位置格式。"); return seconds; }
    private static string Alpha(int index) { var s = ""; do { s = (char)('a' + index % 26) + s; index = index / 26 - 1; } while (index >= 0); return s; }
    private static void RejectDuplicateKeys(JsonElement element) { if (element.ValueKind == JsonValueKind.Object) { var names = new HashSet<string>(); foreach (var property in element.EnumerateObject()) { if (!names.Add(property.Name)) throw new FormatException("JSON 不能包含重复字段。"); RejectDuplicateKeys(property.Value); } } else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) RejectDuplicateKeys(item); }
    internal static bool IsSourceQuote(MeetingTranscript source, MinutesSpeakerLabels speakers, string speaker, string text)
    {
        var quote = text.Trim();
        return quote.Any(c => !char.IsPunctuation(c) && !char.IsWhiteSpace(c))
            && QuoteRuns(source, speakers, speaker, quote.Length - 1).Any(run => IsQuote(run, quote));
    }

    private static IEnumerable<string> QuoteRuns(MeetingTranscript source, MinutesSpeakerLabels speakers, string speaker, int tailLength)
    {
        string run = "";
        string? lastIdentity = null;
        foreach (var line in source.Lines)
        {
            if (speaker.Length > 0 && !speakers.Matches(line, speaker)) { run = ""; lastIdentity = null; continue; }
            run = !string.IsNullOrWhiteSpace(line.SpeakerIdentity) && line.SpeakerIdentity == lastIdentity ? run + line.Text : line.Text;
            yield return run;
            if (run.Length > tailLength) run = run[^tailLength..];
            lastIdentity = line.SpeakerIdentity;
        }
    }
    private static bool IsQuote(string source, string quote)
    {
        if (source.Contains(quote, StringComparison.Ordinal)) return true;
        for (var start = 0; start < source.Length; start++)
        {
            int pos = start; bool letters = false; bool good = true;
            foreach (var c in quote) { if (pos < source.Length && source[pos] == c) { pos++; if (!char.IsPunctuation(c) && !char.IsWhiteSpace(c)) letters = true; } else if (!char.IsPunctuation(c)) { good = false; break; } }
            if (good && letters) return true;
        }
        return false;
    }
}

internal static class MinutesResources
{
    internal static string Read(string suffix, string? expectedSha256 = null)
    {
        var assembly = typeof(ApprovedMinutesTemplate).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith(suffix, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!; using var memory = new MemoryStream(); stream.CopyTo(memory); var bytes = memory.ToArray();
        if (expectedSha256 is not null && Convert.ToHexStringLower(SHA256.HashData(bytes)) != expectedSha256) throw new InvalidOperationException("纪要提示词资源校验失败。");
        return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
    }
}
