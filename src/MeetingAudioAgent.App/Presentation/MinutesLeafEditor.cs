using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using MeetingAudioAgent.Core.Meetings;
using TextBox = System.Windows.Controls.TextBox;
using Panel = System.Windows.Controls.Panel;

namespace MeetingAudioAgent.App.Presentation;

/// <summary>Edits existing leaf text only; the approved schema, array sizes and evidence fields remain intact.</summary>
internal sealed class MinutesLeafEditor
{
    private readonly JsonObject _data;
    private readonly List<(JsonNode Parent, string? Key, int Index, TextBox Input)> _fields = [];
    private readonly Dictionary<string, TextBox> _inputs = [];
    public long Revision { get; private set; }
    private static readonly Dictionary<string, string> Labels = new()
    { ["title"] = "标题", ["date"] = "日期", ["meta"] = "时间信息", ["board"] = "总结看板", ["summary"] = "核心结论", ["cardsTitle"] = "卡片组标题", ["cards"] = "要点", ["items"] = "条目", ["tableTitle"] = "表格标题", ["columns"] = "表头", ["rows"] = "表格行", ["lead"] = "总结正文", ["topics"] = "讨论主题", ["groups"] = "主题分组", ["label"] = "短标签", ["text"] = "正文", ["flow"] = "流程", ["caption"] = "图注", ["steps"] = "阶段", ["note"] = "说明", ["chapters"] = "智能章节", ["at"] = "录音位置", ["decisions"] = "关键决策", ["outcome"] = "决策结果", ["problem"] = "问题", ["options"] = "讨论方案", ["basis"] = "决策依据", ["actions"] = "其他决策", ["task"] = "任务", ["owner"] = "负责人", ["due"] = "期限", ["quotes"] = "金句时刻", ["speaker"] = "说话人", ["why"] = "提取理由" };
    public MinutesLeafEditor(string dataJson, Panel host)
    {
        _data = ApprovedMinutesTemplate.ParseData(dataJson); host.Children.Clear();
        Walk(_data, "", "", host);
    }
    private void Walk(JsonNode node, string path, string label, Panel host)
    {
        if (node is JsonObject obj)
        {
            foreach (var (key, child) in obj)
            {
                if (child is null) continue;
                var next = path + "/" + key; var name = label.Length == 0 ? Labels.GetValueOrDefault(key, key) : label + " · " + Labels.GetValueOrDefault(key, key);
                if (child is JsonValue value && value.TryGetValue<string>(out var text)) Add(obj, key, -1, next, name, text, host);
                else Walk(child, next, name, host);
            }
        }
        else if (node is JsonArray array)
            for (var index = 0; index < array.Count; index++)
            {
                if (array[index] is not { } child) continue;
                var next = path + "/" + index; var name = label + " " + (index + 1);
                if (child is JsonValue value && value.TryGetValue<string>(out var text)) Add(array, null, index, next, name, text, host);
                else Walk(child, next, name, host);
            }
    }
    private void Add(JsonNode parent, string? key, int index, string path, string label, string text, Panel host)
    {
        var locked = path is "/date" or "/meta" || path.StartsWith("/chapters/", StringComparison.Ordinal) && key == "at" || path.StartsWith("/quotes/", StringComparison.Ordinal) && key is "text" or "speaker";
        var input = new TextBox { Text = text, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 38, MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, IsReadOnly = locked, Margin = new Thickness(0, 6, 0, 16) };
        input.SetValue(System.Windows.Automation.AutomationProperties.NameProperty, label + (locked ? "，引用字段只读" : ""));
        host.Children.Add(new TextBlock { Text = label + (locked ? "（来自原始记录，只读）" : ""), TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
        host.Children.Add(input); if (!locked) { _fields.Add((parent, key, index, input)); _inputs[path] = input; input.TextChanged += (_, _) => Revision++; }
    }
    public string GetDataJson()
    {
        foreach (var (parent, key, index, input) in _fields) if (parent is JsonObject obj) obj[key!] = input.Text; else ((JsonArray)parent)[index] = input.Text;
        return _data.ToJsonString();
    }
    public string GetRecoveryText() => string.Join(Environment.NewLine + Environment.NewLine,
        _fields.Select(field => System.Windows.Automation.AutomationProperties.GetName(field.Input) + Environment.NewLine + field.Input.Text));
    public void SetField(string path, string text)
    { if (!_inputs.TryGetValue(path, out var input)) throw new InvalidOperationException("该字段不允许修改或不存在。"); input.Text = text; }
    public string GetField(string path) => _inputs.TryGetValue(path, out var input) ? input.Text : throw new InvalidOperationException("该字段不允许修改或不存在。");
}
