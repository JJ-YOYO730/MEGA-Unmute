using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Assistant;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App.Views;

public partial class CommandPaletteWindow
{
    private readonly Func<string, CancellationToken, Task<FollowUpAnswer?>> _ask;
    private readonly Func<FollowUpEvidence, Task> _openQuestionEvidence;
    private readonly Action _openQuestionSettings;
    private readonly Func<bool>? _offerTextSetup;
    private CancellationTokenSource? _questionWork;

    internal static bool IsMeetingQuestion(string text)
    {
        var query = text.Trim();
        return query.Length > 1 && (FollowUpService.IsLocalMeetingQuery(query) || query.EndsWith('?') || query.EndsWith('？')
            || new[] { "什么", "哪", "谁", "何时", "多少", "有没有", "是否" }
                .Any(prefix => query.StartsWith(prefix, StringComparison.Ordinal)));
    }

    private async Task AskAsync(string question)
    {
        if (_questionWork is not null || QuestionPanel.Visibility == Visibility.Visible) return;
        using var work = new CancellationTokenSource();
        _questionWork = work;
        Results.Visibility = NoResults.Visibility = Visibility.Collapsed;
        KeyboardHints.Text = "Esc 取消";
        QuestionPanel.Visibility = Visibility.Visible;
        QuestionContent.Children.Clear();
        var progress = new DockPanel();
        var avatar = PipAvatar.Create(PipPose.Listen, PipAvatar.CardSize);
        AutomationProperties.SetAutomationId(avatar, "QuestionListenPip");
        DockPanel.SetDock(avatar, Dock.Left);
        progress.Children.Add(avatar);
        var message = AnswerText("正在查看会议原话…", emphasized: true);
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        progress.Children.Add(message);
        QuestionContent.Children.Add(progress);
        try
        {
            var offerSetup = !FollowUpService.IsLocalMeetingQuery(question) && _offerTextSetup?.Invoke() == true;
            var answer = await _ask(question, work.Token);
            if (_questionWork != work || work.IsCancellationRequested) return;
            QuestionContent.Children.Clear();
            KeyboardHints.Text = "Esc 返回搜索";
            if (answer is null)
            {
                QuestionContent.Children.Add(AnswerText("请在设置中配置文字服务后提问。"));
                var settings = AnswerButton("去设置");
                settings.Click += (_, _) => { Close(); _openQuestionSettings(); };
                QuestionContent.Children.Add(settings);
                KeyboardHints.Text = "Tab 选择设置  ·  Enter 打开  ·  Esc 返回搜索";
                return;
            }
            var summary = AnswerText(answer.Answer, emphasized: true);
            summary.FontSize = 16;
            QuestionContent.Children.Add(summary);
            foreach (var finding in answer.Findings)
            {
                var content = new StackPanel();
                var card = new Border { Child = content, CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1), Padding = new Thickness(16, 8, 16, 12), Margin = new Thickness(0, 8, 0, 0) };
                card.SetResourceReference(Border.BorderBrushProperty, "Brush.Shell.Separator");
                QuestionContent.Children.Add(card);
                content.Children.Add(AnswerText(finding.Text, emphasized: true));
                foreach (var source in finding.Evidence)
                {
                    if (source.SourceMeetingDeleted)
                        content.Children.Add(AnswerText($"{source.MeetingTitle} · 来源已删除"));
                    else
                    {
                        var time = source is { SourceAvailable: true, StartMs: { } ms } && source.UtteranceId != Guid.Empty
                            ? " · " + MainViewModel.FormatTime(ms) : "";
                        var link = AnswerButton(source.MeetingTitle + time);
                        link.Click += async (_, _) => { Close(); await _openQuestionEvidence(source); };
                        content.Children.Add(link);
                        KeyboardHints.Text = "Tab 选择来源  ·  Enter 打开  ·  Esc 返回搜索";
                    }
                    if (!string.IsNullOrWhiteSpace(source.OriginalText))
                        content.Children.Add(AnswerText($"{source.Speaker}「{source.OriginalText}」"));
                }
            }
            if (offerSetup)
            {
                QuestionContent.Children.Add(AnswerText("以上为本机检索结果。可在设置中启用文字服务。"));
                var setup = AnswerButton("去设置");
                setup.Click += (_, _) => { Close(); _openQuestionSettings(); };
                QuestionContent.Children.Add(setup);
            }
            QuestionPanel.ScrollToTop();
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (_questionWork != work) return;
            QuestionContent.Children.Clear();
            var notice = error switch
            {
                Core.Meetings.GenerationFailureException { Uncertain: true } =>
                    "文字请求已发出，结果尚不确定。可能已经计费，请先核对用量。程序不会自动重发。",
                Core.Meetings.GenerationFailureException { InvalidResponse: true } =>
                    "文字服务已返回内容，但未通过检查。请先核对用量，重试可能再次计费。",
                _ => "未能完成提问。请检查文字服务设置后重试。"
            };
            QuestionContent.Children.Add(AnswerText(notice));
            KeyboardHints.Text = "Esc 返回搜索";
        }
        finally { if (_questionWork == work) _questionWork = null; }
    }

    private static TextBlock AnswerText(string text, bool emphasized = false)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, emphasized ? 7 : 1, 0, 6), FontWeight = emphasized ? FontWeights.SemiBold : FontWeights.Normal };
        block.SetResourceReference(TextBlock.ForegroundProperty, emphasized ? "Brush.Text.Primary" : "Brush.Text.Secondary");
        return block;
    }

    private Button AnswerButton(string text)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        var button = new Button { Content = label, FontSize = 13, MinHeight = 28, Padding = new Thickness(0, 4, 8, 4),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left };
        AutomationProperties.SetName(button, text);
        button.SetResourceReference(StyleProperty, "PaletteSource");
        return button;
    }

    private void CancelQuestion()
    {
        var work = _questionWork;
        _questionWork = null;
        work?.Cancel();
    }

    private void ShowPaletteResults()
    {
        QuestionPanel.Visibility = Visibility.Collapsed;
        Results.Visibility = Visibility.Visible;
        KeyboardHints.Text = "↑↓ 选择  ·  Enter 打开  ·  Esc 关闭";
        NoResults.Visibility = Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
