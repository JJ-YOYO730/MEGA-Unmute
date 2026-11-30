using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using MeetingAudioAgent.Core.Meetings;
using FontFamily = System.Windows.Media.FontFamily;

namespace MeetingAudioAgent.App.Presentation;

/// <summary>Native reading view of the approved template; section order and data are shared with HTML export.</summary>
internal static class MinutesDocumentRenderer
{
    public static FlowDocument Render(string dataJson)
    {
        var data = ApprovedMinutesTemplate.ParseData(dataJson);
        var document = new FlowDocument { FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 16, LineHeight = 28,
            PagePadding = new Thickness(28, 20, 36, 32), ColumnWidth = double.PositiveInfinity, Language = System.Windows.Markup.XmlLanguage.GetLanguage("zh-CN") };
        document.SetResourceReference(FlowDocument.ForegroundProperty, "Brush.Text.Primary");
        document.SetResourceReference(FlowDocument.BackgroundProperty, "Brush.Surface");
        void Add(string text, int level = 0, string prefix = "")
        {
            if (text.Length == 0) return;
            var paragraph = new Paragraph { Margin = new Thickness(level >= 2 ? (level - 1) * 16 : 0, level == 1 ? 28 : 6, 0, level == 1 ? 12 : 8), FontSize = level == 1 ? 20 : level == 2 ? 17 : 16,
                FontWeight = level is 1 or 2 ? FontWeights.SemiBold : FontWeights.Normal, KeepWithNext = level is 1 or 2 };
            if (prefix.Length > 0) paragraph.Inlines.Add(new Run(prefix));
            foreach (var part in Regex.Split(text, @"(\*\*[^*\n]{1,24}\*\*)"))
                paragraph.Inlines.Add(part.StartsWith("**", StringComparison.Ordinal) && part.EndsWith("**", StringComparison.Ordinal) && part.Length > 4 ? new Bold(new Run(part[2..^2])) : new Run(part));
            document.Blocks.Add(paragraph);
        }
        static string S(JsonObject o, string name) => o[name]!.GetValue<string>();
        static JsonArray A(JsonObject o, string name) => (JsonArray)o[name]!;
        Add("总结", 1);
        document.Blocks.FirstBlock!.Margin = new Thickness(0, 0, 0, 12);
        Add(S(data, "lead"));
        var board = (JsonObject)data["board"]!;
        var hasBoard = A(board, "summary").Count + A(board, "cards").Count + A(board, "rows").Count > 0;
        if (hasBoard)
        {
            Add(S(board, "title").Length > 0 ? S(board, "title") : S(data, "title"), 2);
            if (A(board, "summary").Count > 0) { Add("核心结论：", 2); foreach (var item in A(board, "summary")) Add(item!.GetValue<string>(), 0, "• "); }
            if (A(board, "cards").Count > 0)
            {
                Add(S(board, "cardsTitle"), 2);
                foreach (var card in A(board, "cards").OfType<JsonObject>()) { Add(S(card, "title"), 2); foreach (var item in A(card, "items")) Add(item!.GetValue<string>(), 0, "• "); }
            }
            if (A(board, "rows").Count > 0)
            {
                Add(S(board, "tableTitle"), 2);
                var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 10, 0, 16), FontSize = 15, LineHeight = 26 };
                foreach (var unused in A(board, "columns")) table.Columns.Add(new TableColumn());
                var rows = new TableRowGroup(); table.RowGroups.Add(rows);
                void Row(IEnumerable<string> values, bool heading)
                {
                    var row = new TableRow(); rows.Rows.Add(row);
                    foreach (var value in values)
                    {
                        var cell = new TableCell(new Paragraph(new Run(Regex.Replace(value, @"\*\*([^*\n]{1,24})\*\*", "$1"))) { Margin = new Thickness(0) }) { Padding = new Thickness(10, 8, 10, 8), BorderThickness = new Thickness(0, 0, 0, 1), FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal };
                        cell.SetResourceReference(TableCell.BorderBrushProperty, "Brush.Border.Subtle");
                        if (heading) cell.SetResourceReference(TableCell.BackgroundProperty, "Brush.Surface.Subtle");
                        row.Cells.Add(cell);
                    }
                }
                Row(A(board, "columns").Select(n => n!.GetValue<string>()), true);
                foreach (var row in A(board, "rows").OfType<JsonArray>()) Row(row.Select(n => n!.GetValue<string>()), false);
                document.Blocks.Add(table);
            }
        }
        foreach (var topic in A(data, "topics").OfType<JsonObject>())
        {
            Add(S(topic, "title"), 2, "• ");
            foreach (var group in A(topic, "groups").OfType<JsonObject>())
            { Add(S(group, "title"), 3, "○ "); foreach (var item in A(group, "items").OfType<JsonObject>()) Add((S(item, "label").Length > 0 ? S(item, "label") + "：" : "") + S(item, "text"), 4, "▪ "); }
        }
        if (!hasBoard && S(data, "lead").Length == 0 && A(data, "topics").Count == 0) Add("未记录可归纳的讨论内容。");
        if (data["flow"] is JsonObject flow)
        { var index = 0; foreach (var step in A(flow, "steps").OfType<JsonObject>()) { Add($"{++index}. {S(step, "title")}", 2); foreach (var item in A(step, "items")) Add(item!.GetValue<string>(), 0, "• "); } Add(flow["note"]?.GetValue<string>() ?? ""); Add(S(flow, "caption")); }
        Add("智能章节", 1);
        foreach (var chapter in A(data, "chapters").OfType<JsonObject>())
        {
            var heading = new Paragraph { Margin = new Thickness(16, 10, 0, 7), FontSize = 17, KeepWithNext = true };
            if (S(chapter, "at").Length > 0) heading.Inlines.Add(new Run(S(chapter, "at") + "  ") { FontWeight = FontWeights.Normal });
            heading.Inlines.Add(new Bold(new Run(S(chapter, "title")))); document.Blocks.Add(heading); Add(S(chapter, "text"));
        }
        if (A(data, "chapters").Count == 0) Add("未记录可单列的讨论章节。");
        Add("关键决策", 1);
        foreach (var decision in A(data, "decisions").OfType<JsonObject>())
        { Add(S(decision, "outcome"), 2, "• "); Add(S(decision, "problem").Length > 0 ? "问题：" + S(decision, "problem") : "", 3, "○ "); if (A(decision, "options").Count > 0) { Add("讨论方案：", 3, "○ "); foreach (var option in A(decision, "options")) Add(option!.GetValue<string>(), 4, "▪ "); } Add(S(decision, "basis").Length > 0 ? "决策依据：" + S(decision, "basis") : "", 3, "○ "); }
        if (A(data, "decisions").Count == 0) Add("未记录明确决策。");
        if (A(data, "actions").Count > 0) { Add("行动项", 2); var index = 0; foreach (var action in A(data, "actions").OfType<JsonObject>()) Add(Alpha(index++) + ". " + (S(action, "owner").Length > 0 ? "由" + S(action, "owner") + " " : "") + S(action, "task") + (S(action, "due").Length > 0 ? "（期限：" + S(action, "due") + "）" : ""), 3); }
        Add("金句时刻", 1);
        foreach (var quote in A(data, "quotes").OfType<JsonObject>()) { Add("「" + S(quote, "text") + "」", 2); Add("—— " + (S(quote, "speaker").Length > 0 ? S(quote, "speaker") + "：" : "") + S(quote, "why")); }
        if (A(data, "quotes").Count == 0) Add("未提取到可核对的原话。");
        var footer = new Paragraph(new Run("AI 整理 · 可对照原始转写核对")) { FontSize = 12, Margin = new Thickness(0, 16, 0, 0) };
        footer.SetResourceReference(TextElement.ForegroundProperty, "Brush.Text.Secondary");
        document.Blocks.Add(footer);
        return document;
    }
    private static string Alpha(int index) { var value = ""; do { value = (char)('a' + index % 26) + value; index = index / 26 - 1; } while (index >= 0); return value; }
}
