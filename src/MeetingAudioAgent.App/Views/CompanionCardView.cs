using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media.Effects;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Contracts;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App.Views;

internal sealed class CompanionCardView : Border
{
    private const int VisibleWrapUpTasks = 3;
    private readonly StackPanel _page = new();
    private readonly Func<string, object?, Task> _act;
    private readonly Func<FollowUpEvidence, string> _evidenceTime;
    private readonly Func<DateTimeOffset, string> _factTime;
    private readonly Style _secondary = CardButtonStyle("Brush.Text.Primary", "Brush.Shell.Fill",
        "Brush.Shell.Hover", "Brush.Surface.Pressed");
    private readonly Style _link = CardButtonStyle("Brush.Link", null, "Brush.Surface", "Brush.Surface");
    private readonly Style _mutedLink = CardButtonStyle("Brush.Text.Tertiary", null, "Brush.Shell.Fill", "Brush.Shell.Hover");
    private Button? _play;
    private Button? _undo;
    private readonly TextBlock _feedback = Text("", 13, lines: 2);

    internal CompanionCardView(CompanionCard card, Func<string, object?, Task> act,
        Func<FollowUpEvidence, string> evidenceTime, Func<DateTimeOffset, string> factTime, TimeZoneInfo zone,
        IReadOnlyList<PersonProfile>? people = null, string? undoMessage = null)
    {
        _act = act;
        _evidenceTime = evidenceTime;
        _factTime = factTime;
        Width = 360;
        Margin = new Thickness(10, 10, 13, 15);
        Padding = new Thickness(16, 12, 16, 10);
        CornerRadius = new CornerRadius(14);
        BorderThickness = new Thickness(1);
        SetResourceReference(BackgroundProperty, "Brush.Shell.Panel");
        SetResourceReference(BorderBrushProperty, "Brush.Shell.Separator");
        SetResourceReference(TextElement.ForegroundProperty, "Brush.Text.Primary");
        SetResourceReference(TextElement.FontFamilyProperty, "FontFamily.Shell");
        if (!Presentation.AppearanceResources.IsHighContrastActive)
            Effect = new DropShadowEffect { Color = System.Windows.Media.Color.FromRgb(15, 23, 42), ShadowDepth = 3, BlurRadius = 20, Opacity = 0.18 };
        AutomationProperties.SetName(this, "伙伴卡片");
        Child = _page;

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var close = ActionLink("×", undoMessage is null && people is null ? "later" : "close", muted: true);
        close.FontSize = 18;
        close.MinWidth = 28;
        close.ToolTip = "收起卡片";
        AutomationProperties.SetName(close, "收起卡片");
        DockPanel.SetDock(close, Dock.Right);
        close.VerticalAlignment = VerticalAlignment.Top;
        header.Children.Add(close);
        var avatar = PipAvatar.Create(PipAvatar.ForCompanion(card.Kind), PipAvatar.CardSize);
        AutomationProperties.SetAutomationId(avatar, "CompanionPipAvatar");
        avatar.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(avatar, Dock.Left);
        header.Children.Add(avatar);
        var heading = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = Text(undoMessage ?? (people is not null ? "指定负责人" : card.Title), 16, muted: false, lines: 1);
        title.FontWeight = FontWeights.SemiBold;
        heading.Children.Add(title);
        heading.Children.Add(Text(PipAvatar.At(card.CreatedAtUtc, zone), 13));
        header.Children.Add(heading);
        _page.Children.Add(header);

        if (undoMessage is not null)
        {
            _page.Children.Add(Actions(ActionButton("撤销", "undo", primary: true), ActionButton("关闭", "close")));
            AddFeedback();
            return;
        }
        if (people is not null)
        {
            AddOwnerPicker(people);
            AddFeedback();
            return;
        }

        var body = Text(card.Body, 14, lines: card.Kind == CompanionKind.WrapUp ? 3 : 2);
        body.ToolTip = card.Body;
        _page.Children.Add(body);
        switch (card.Kind)
        {
            case CompanionKind.AfterMeeting:
                AddEvidenceSection(card.Evidence);
                _page.Children.Add(Actions(ActionButton("全部确认", "confirm-all", primary: true),
                    ActionButton("逐条看", "review"), ActionButton("稍后", "later")));
                break;
            case CompanionKind.WrapUp:
                AddWrapUp(card);
                break;
            case CompanionKind.Question:
                AddQuestion(card);
                break;
            case CompanionKind.CommitmentMention:
                AddEvidenceSection(card.Evidence);
                _page.Children.Add(Actions(ActionButton("查看承诺时间线", "commitment-timeline", primary: true), ActionButton("稍后", "later")));
                break;
            case CompanionKind.WeeklyReview:
                if (card.WeeklyReview is { } review)
                {
                    AddReviewFacts("主要主题", review.Topics);
                    AddReviewFacts("卡住的事", review.Blocked);
                    AddReviewFacts("常见参会人", review.FrequentPeople);
                }
                _page.Children.Add(Actions(ActionButton("打开本周回看", "weekly-review", primary: true), ActionButton("稍后", "later")));
                break;
        }
        AddFeedback();
        var footer = new DockPanel { Margin = new Thickness(0, 7, 0, 0), LastChildFill = false };
        if (card.Kind == CompanionKind.WrapUp)
        {
            _undo = ActionLink("撤销", "undo");
            _undo.Visibility = Visibility.Collapsed;
            DockPanel.SetDock(_undo, Dock.Left);
            footer.Children.Add(_undo);
        }
        var quietActions = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        quietActions.Children.Add(ActionLink("少提醒这类", "less", muted: true));
        quietActions.Children.Add(ActionLink("忽略", "ignore", muted: true));
        DockPanel.SetDock(quietActions, Dock.Right);
        footer.Children.Add(quietActions);
        _page.Children.Add(footer);
        if (card.Kind == CompanionKind.WrapUp && card.CanUndo) SetFeedback(null, canUndo: true);
    }

    private void AddWrapUp(CompanionCard card)
    {
        if (card.WrapUp is { } wrap)
        {
            if (wrap.WeeklyPraise is { } praise)
                _page.Children.Add(Text(praise, 13, muted: false, margin: new Thickness(0, 6, 0, 2)));
            if (card.Tasks.Count > 0)
            {
                _page.Children.Add(Heading("到期未动"));
                var tasks = new StackPanel();
                foreach (var task in card.Tasks.Take(VisibleWrapUpTasks))
                {
                    var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                    var actions = new StackPanel
                    {
                        Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0)
                    };
                    var complete = ActionButton("完成", "wrap-complete:" + task.Id, value: task.Id, compact: true);
                    complete.Margin = new Thickness(0, 0, 4, 0);
                    actions.Children.Add(complete);
                    actions.Children.Add(ActionButton("改到明天", "wrap-tomorrow:" + task.Id, value: task.Id, compact: true));
                    DockPanel.SetDock(actions, Dock.Right);
                    row.Children.Add(actions);
                    var label = Text(task.Title, 13, muted: false);
                    label.VerticalAlignment = VerticalAlignment.Center;
                    label.ToolTip = task.Title;
                    row.Children.Add(label);
                    tasks.Children.Add(row);
                }
                _page.Children.Add(tasks);
                var remaining = card.Tasks.Skip(VisibleWrapUpTasks).Select(task => task.Id).ToArray();
                if (remaining.Length > 0)
                    _page.Children.Add(ActionLink($"还有 {remaining.Length} 项 ›", "wrap-more", value: remaining));
            }
            if (wrap.FirstTomorrow is { } first)
            {
                _page.Children.Add(Heading("明天第一件事"));
                var label = FactLabel(first);
                var firstButton = ActionButton(label, "tomorrow", value: first, compact: true);
                firstButton.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
                firstButton.Content = Text(label, 13, muted: false);
                _page.Children.Add(firstButton);
            }
            else _page.Children.Add(Text("明天暂无已排事项。", 13, margin: new Thickness(0, 6, 0, 0)));
            if (wrap.Habit is { } habit)
            {
                var observation = Text(habit.Text, 13, lines: 2, margin: new Thickness(0, 8, 0, 0));
                observation.ToolTip = habit.Text;
                _page.Children.Add(observation);
            }
        }
        AddEvidenceSection(card.Evidence, card.WrapUp);
        _page.Children.Add(Actions(ActionButton("收好了", "wrap-done", primary: true), ActionButton("稍后", "later")));
    }

    private void AddReviewFacts(string heading, IReadOnlyList<WeeklyReviewFact> items)
    {
        if (items.Count == 0) return;
        var text = string.Join("、", items.Select(item => item.Text));
        _page.Children.Add(Heading(heading));
        var details = Text(text, 13, lines: 2);
        details.ToolTip = text;
        _page.Children.Add(details);
    }

    private void AddQuestion(CompanionCard card)
    {
        if (card.Evidence.FirstOrDefault() is { } evidence)
        {
            var quote = Text("“" + evidence.OriginalText + "”", 14, muted: false, lines: 2, margin: new Thickness(0, 8, 0, 2));
            quote.ToolTip = evidence.OriginalText;
            _page.Children.Add(quote);
            if (evidence.SourceAvailable && evidence.StartMs is { } start && evidence.EndMs > start)
                _play = ActionButton("播放这一句", "play", value: evidence, compact: true);
            AddEvidenceSection(card.Evidence, inlineAction: _play);
        }
        _page.Children.Add(card.VoicePersonId.HasValue
            ? Actions(ActionButton("是他", "voice-yes", primary: true), ActionButton("不是", "voice-no"), ActionButton("稍后", "later"))
            : Actions(ActionButton("是我的", "mine", primary: true), ActionButton("不是我的", "other"), ActionButton("跳过", "skip")));
    }

    private void AddOwnerPicker(IReadOnlyList<PersonProfile> people)
    {
        if (people.Count == 0) _page.Children.Add(Text("还没有其他人物档案。", 13));
        else _page.Children.Add(PagedRows(people, 4, "people", (person, _) =>
        {
            var button = ActionButton(person.Name, "person:" + person.Id, value: person.Id, compact: true);
            button.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left;
            button.Margin = new Thickness(0, 0, 0, 3);
            return button;
        }));
        _page.Children.Add(Actions(ActionButton("关闭", "close")));
    }

    private void AddEvidenceSection(IReadOnlyList<FollowUpEvidence> evidence, CompanionWrapUp? wrap = null,
        Button? inlineAction = null)
    {
        var sources = new List<(FollowUpEvidence? Line, CompanionFact? Fact)>();
        var habitFacts = (wrap?.Habit?.Samples ?? []).SelectMany(fact => fact.Evidence
            .Select(line => (line.MeetingId, line.UtteranceId, Fact: fact)))
            .ToLookup(item => (item.MeetingId, item.UtteranceId), item => item.Fact);
        foreach (var item in evidence.DistinctBy(e => (e.MeetingId, e.LineId)))
        {
            var facts = habitFacts[(item.MeetingId, item.UtteranceId)];
            if (!facts.Any()) sources.Add((item, null));
            else foreach (var fact in facts) sources.Add((item, fact));
        }
        if (wrap is not null)
            foreach (var meeting in wrap.Meetings.Where(fact => fact.Evidence.Count == 0))
                sources.Add((null, meeting));
        if (sources.Count == 0) return;
        var list = PagedRows(sources, 2, "evidence", (entry, index) =>
        {
            if (entry.Line is not { } line)
            {
                var meeting = entry.Fact!;
                var label = FactLabel(meeting);
                var link = ActionLink(label, "fact", value: meeting);
                link.Content = Text(label, 13, muted: false);
                link.ToolTip = label;
                return link;
            }

            var row = new StackPanel { Margin = new Thickness(0, 2, 0, 4) };
            if (entry.Fact is { } sample)
            {
                var claim = Text(sample.Text, 13, muted: false);
                claim.ToolTip = sample.Text;
                row.Children.Add(claim);
            }
            row.Children.Add(EvidenceButton(line, index));
            var excerpt = Text("“" + line.OriginalText + "”", 13);
            excerpt.ToolTip = line.OriginalText;
            row.Children.Add(excerpt);
            return row;
        });
        var panel = new Border
        {
            Child = list, Tag = "evidence-content", Visibility = Visibility.Collapsed,
            Padding = new Thickness(8, 3, 8, 5), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1)
        };
        panel.SetResourceReference(BackgroundProperty, "Brush.Surface");
        panel.SetResourceReference(BorderBrushProperty, "Brush.Shell.Separator");
        var trigger = LinkButton("依据 ›", "evidence-list");
        AutomationProperties.SetName(trigger, "展开依据");
        trigger.Click += (_, _) =>
        {
            var expanded = panel.Visibility == Visibility.Collapsed;
            panel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            trigger.Content = expanded ? "依据 ⌄" : "依据 ›";
            AutomationProperties.SetName(trigger, expanded ? "收起依据" : "展开依据");
        };
        var actions = inlineAction is null ? Actions(trigger) : Actions(inlineAction, trigger);
        actions.Margin = new Thickness(0, 5, 0, 0);
        _page.Children.Add(actions);
        _page.Children.Add(panel);
    }

    private string FactLabel(CompanionFact fact) => fact.TimeUtc is { } when ? _factTime(when) + " · " + fact.Text : fact.Text;

    private Button EvidenceButton(FollowUpEvidence evidence, int index)
    {
        var time = _evidenceTime(evidence);
        var label = string.Join(" · ", new[] { evidence.MeetingTitle, time, evidence.Speaker }.Where(text => !string.IsNullOrWhiteSpace(text)));
        var button = ActionLink(label, "evidence:" + index, value: evidence);
        var source = Text(label, 13, muted: false);
        button.Content = source;
        button.MouseEnter += (_, _) => source.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Accent");
        button.MouseLeave += (_, _) => source.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Primary");
        button.Padding = new Thickness(0, 2, 0, 2);
        button.ToolTip = label + "\n" + evidence.OriginalText;
        button.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left;
        return button;
    }

    internal void PlaybackChanged(bool active) { if (_play is not null) _play.Content = active ? "停止试听" : "播放这一句"; }

    internal void SetFeedback(string? text, bool canUndo = false)
    {
        _feedback.Text = text ?? "";
        _feedback.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        if (canUndo && _undo is not null) _undo.Visibility = Visibility.Visible;
    }

    private void AddFeedback()
    {
        _feedback.Margin = new Thickness(0, 5, 0, 0);
        _feedback.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_feedback, AutomationLiveSetting.Polite);
        _page.Children.Add(_feedback);
    }

    private Button ActionButton(string label, string tag, bool primary = false, object? value = null, bool compact = false)
    {
        var button = new Button
        {
            Tag = tag, FontSize = compact ? 13 : 13.5, MinHeight = compact ? 28 : 32,
            Padding = compact ? new Thickness(10, 3, 10, 3) : new Thickness(14, 5, 14, 5),
            Content = label, ToolTip = label, Cursor = System.Windows.Input.Cursors.Hand
        };
        button.SetResourceReference(Button.FontFamilyProperty, "FontFamily.Shell");
        if (primary) button.SetResourceReference(StyleProperty, "Primary");
        else button.Style = _secondary;
        button.Click += async (_, _) => await _act(tag, value);
        return button;
    }

    private Button LinkButton(string label, string tag, bool muted = false) => new()
    {
        Tag = tag, Content = label, FontSize = 13, MinHeight = 24,
        Padding = new Thickness(6, 2, 6, 2), Style = muted ? _mutedLink : _link,
        HorizontalAlignment = System.Windows.HorizontalAlignment.Left
    };

    private Button ActionLink(string label, string tag, object? value = null, bool muted = false)
    {
        var button = LinkButton(label, tag, muted);
        button.Click += async (_, _) => await _act(tag, value);
        return button;
    }

    private static Style CardButtonStyle(string foreground, string? background, string hover, string pressed)
    {
        var baseStyle = (Style)System.Windows.Application.Current.FindResource("Secondary");
        var style = new Style(typeof(Button), baseStyle);
        style.Setters.Add(new Setter(Button.FontFamilyProperty, new DynamicResourceExtension("FontFamily.Shell")));
        style.Setters.Add(new Setter(Button.ForegroundProperty, new DynamicResourceExtension(foreground)));
        style.Setters.Add(new Setter(BackgroundProperty,
            background is null ? System.Windows.Media.Brushes.Transparent : new DynamicResourceExtension(background)));
        style.Setters.Add(new Setter(BorderThicknessProperty, new Thickness(0)));
        style.Setters.Add(new Setter(CursorProperty, System.Windows.Input.Cursors.Hand));
        if (background is not null) style.Setters.Add(new Setter(Button.FontWeightProperty, FontWeights.Medium));
        foreach (var (state, brush) in new[] { (Button.IsMouseOverProperty, hover), (Button.IsPressedProperty, pressed) })
        {
            var trigger = new MultiTrigger();
            trigger.Conditions.Add(new System.Windows.Condition(Button.IsEnabledProperty, true));
            trigger.Conditions.Add(new System.Windows.Condition(state, true));
            trigger.Setters.Add(new Setter(BackgroundProperty, new DynamicResourceExtension(brush)));
            style.Triggers.Add(trigger);
        }
        return style;
    }

    private StackPanel PagedRows<T>(IReadOnlyList<T> items, int pageSize, string tag, Func<T, int, UIElement> build)
    {
        var container = new StackPanel();
        var rows = new StackPanel();
        container.Children.Add(rows);
        var pageCount = (items.Count + pageSize - 1) / pageSize;
        var page = 0;
        var previous = LinkButton("‹ 上一页", tag + "-prev");
        var next = LinkButton("下一页 ›", tag + "-next");
        var count = Text("", 13);
        count.VerticalAlignment = VerticalAlignment.Center;
        if (pageCount > 1)
        {
            var navigation = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
            navigation.Children.Add(previous);
            navigation.Children.Add(count);
            navigation.Children.Add(next);
            container.Children.Add(navigation);
        }
        previous.Click += (_, _) => Render(page - 1);
        next.Click += (_, _) => Render(page + 1);
        Render(0);
        return container;

        void Render(int target)
        {
            if (target < 0 || target >= pageCount) return;
            page = target;
            rows.Children.Clear();
            var start = page * pageSize;
            for (var index = start; index < Math.Min(start + pageSize, items.Count); index++)
                rows.Children.Add(build(items[index], index));
            previous.IsEnabled = page > 0;
            next.IsEnabled = page + 1 < pageCount;
            count.Text = $"{page + 1} / {pageCount}";
        }
    }

    private static WrapPanel Actions(params Button[] buttons)
    {
        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var button in buttons)
        {
            button.Margin = new Thickness(0, 0, 4, 2);
            actions.Children.Add(button);
        }
        return actions;
    }

    private static TextBlock Heading(string label)
    {
        var title = Text(label, 13, muted: false, margin: new Thickness(0, 8, 0, 1));
        title.FontWeight = FontWeights.SemiBold;
        return title;
    }

    private static TextBlock Text(string label, double size, bool muted = true, int lines = 1, Thickness? margin = null)
    {
        var lineHeight = size + 5;
        var text = new TextBlock
        {
            Text = label, FontSize = size, TextWrapping = lines > 1 ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis, LineHeight = lineHeight, MaxHeight = lineHeight * lines,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Margin = margin ?? new Thickness(0)
        };
        if (muted) text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Tertiary");
        return text;
    }
}
