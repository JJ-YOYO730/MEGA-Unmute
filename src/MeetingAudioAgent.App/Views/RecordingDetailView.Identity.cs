using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Domain;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App.Views;

public partial class RecordingDetailView
{
    private bool _resolvingVoiceCandidate;
    private bool _revokingPageSpeakerLabels;

    private static string? PageSpeakerName(Utterance line) => line.MeetingPageSpeakerName ?? line.DingTalkSpeakerName;

    private void UpdateRevokePageSpeakerLabels()
    {
        RevokePageSpeakerLabelsButton.Visibility = _vm?.IsReviewOnly == false && _document?.HasMeetingPageAttribution == true
            ? Visibility.Visible : Visibility.Collapsed;
        RevokePageSpeakerLabelsButton.IsEnabled = !_revokingPageSpeakerLabels;
        RevokePageSpeakerLabelsButton.Content = _document?.Recording.SegmentCount > 0
            ? "撤销合并录音的页面候选" : "撤销本场页面标注";
    }

    private async void RevokePageSpeakerLabels_Click(object sender, RoutedEventArgs e) => await _run(RevokePageSpeakerLabelsAsync);

    private async Task RevokePageSpeakerLabelsAsync()
    {
        if (_revokingPageSpeakerLabels || _vm.IsReviewOnly || _document is not { HasMeetingPageAttribution: true } document) return;
        var recordingId = document.Recording.Id;
        var navigation = _navigationRevision;
        CaptureDraft();
        _revokingPageSpeakerLabels = true;
        UpdateRevokePageSpeakerLabels();
        try
        {
            var count = await _vm.Engine.RevokeMeetingPageSpeakerLabelsAsync(recordingId);
            await RefreshTranscriptAsync(recordingId);
            if (_navigationRevision == navigation && _document?.Recording.Id == recordingId)
                UiFeedback.Show(Notice, document.Recording.SegmentCount > 0
                    ? "已撤销合并录音的页面候选，原分段保持不变。"
                    : count > 0 ? $"已撤销本场 {count} 句会议页面自动标注。" : "已撤销本场会议页面自动标注。", StatusTone.Success);
        }
        finally
        {
            _revokingPageSpeakerLabels = false;
            UpdateRevokePageSpeakerLabels();
        }
    }

    private static string TranscriptSpeakerName(TranscriptDocument document, Utterance line, Guid? selfId)
    {
        if (PageSpeakerName(line) is { } pageName) return pageName;
        if (line.PersonId is { } person)
            return document.PersonNames.GetValueOrDefault(person) is { } name ? person == selfId ? $"我（{name}）" : name : "人物已删除";
        if (line.MeetingPageSuggestion is { } candidate) return candidate.DisplayName;
        return line.MeetingSpeakerNumber is { } number ? $"说话人 {number}" : "未知说话人";
    }

    private async void ResolveVoiceCandidate_Click(object sender, RoutedEventArgs e)
    {
        if (_resolvingVoiceCandidate || _document is not { } document ||
            sender is not Button { DataContext: UtteranceRow { HasVoiceCandidate: true } row, Tag: string answer } ||
            row.Model.AdvisoryPersonId is not { } person) return;
        e.Handled = true;
        _resolvingVoiceCandidate = true;
        var navigation = _navigationRevision;
        var accept = answer == "accept";
        try
        {
            await _run(async () =>
            {
                var resolved = await _vm.Engine.ResolveVoiceAdvisoryAsync(document.Recording.Id, row.Model.Id, person, accept,
                    learnVoice: !_vm.IsReviewOnly);
                if (_navigationRevision != navigation) return;
                await RefreshTranscriptAsync(document.Recording.Id);
                if (_navigationRevision == navigation)
                    UiFeedback.Show(Notice, !resolved ? "发言人状态已更新。" : accept ? "已确认发言人。" : "已排除此候选。",
                        resolved ? StatusTone.Success : StatusTone.Info);
            });
        }
        finally { _resolvingVoiceCandidate = false; }
    }

    private TranscriptDocument? _identitySource;
    private IdentityReview? _identityReview;
    private bool _reviewingIdentity;
    private (Guid Recording, Guid Utterance, Guid Person)? _selectedSuggestion;

    private void UpdateAssignmentSuggestion(Utterance? line, Guid? person) =>
        _selectedSuggestion = TranscriptAssignment.RetainSuggestion(_selectedSuggestion, line, person,
            ScopeChoice.SelectedIndex, Sentences.SelectedItems.Count);

    private void UpdateIdentityReview(UtteranceRow? selected)
    {
        if (IdentityReviewPanel is null || _vm is null) return;
        var line = selected?.Model;
        var mentions = line is not null ? PersonNameMentions.Find(Editor.Text, _vm.Persons.ToDictionary(person => person.Id, person => person.Name)) : [];
        PersonMentionsNotice.Text = string.Join(" · ", mentions.DistinctBy(mention => mention.PersonId).Take(4).Select(mention => mention.IsExact
            ? $"提到「{mention.KnownName}」" : $"「{mention.SpokenName}」可能指「{mention.KnownName}」"));
        PersonMentionsNotice.Visibility = mentions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_identitySource is not null && !HasSameIdentitySource(_identitySource)) ClearIdentityReview();
        var eligible = line is not null && PageSpeakerName(line) is null
            && PersonIdentitySuggestions.IsUnnamed(line) && !line.IsOverlapping;
        IdentityReviewPanel.Visibility = eligible || _identityReview is not null ? Visibility.Visible : Visibility.Collapsed;
        ReviewIdentityButton.IsEnabled = !_reviewingIdentity && !_assigningPerson && eligible;
        ReviewIdentityButton.Content = _identityReview is not null ? "重新核对" : "猜人";
        if (_identityReview is null && !_reviewingIdentity)
            IdentityReviewStatus.Text = eligible ? "对照自我介绍、点名和应答，查看未命名发言的候选人。" : "";
    }

    private bool HasSameIdentitySource(TranscriptDocument prior) => _document is { } current && current.Recording.Id == prior.Recording.Id
        && (ReferenceEquals(current, prior) || current.Utterances.SequenceEqual(prior.Utterances)
            && current.PersonNames.Count == prior.PersonNames.Count && current.PersonNames.All(person => prior.PersonNames.GetValueOrDefault(person.Key) == person.Value));

    private void ClearIdentityReview()
    {
        _identityReview = null;
        _identitySource = null;
        IdentityReviewCandidates.Children.Clear();
        IdentityReviewStatus.Text = "";
    }

    private async void ReviewIdentity_Click(object sender, RoutedEventArgs e) => await _run(ReviewIdentityAsync);

    private async Task ReviewIdentityAsync()
    {
        if (_reviewingIdentity || _document is not { } prior || Sentences.SelectedItem is not UtteranceRow selected
            || PageSpeakerName(selected.Model) is not null || !PersonIdentitySuggestions.IsUnnamed(selected.Model) || selected.Model.IsOverlapping) return;
        var includeHistory = ReviewIdentityHistory.IsChecked == true;
        var selectedId = selected.Model.Id;
        var recordingId = selected.Model.RecordingId;
        var revision = _navigationRevision;
        _reviewingIdentity = true;
        ClearIdentityReview();
        UpdateIdentityReview(selected);
        UiFeedback.Show(IdentityReviewStatus, "正在核对本机发言…");
        try
        {
            var (document, report) = await Task.Run(async () =>
            {
                var current = await _vm.Engine.GetReviewTranscriptAsync(recordingId);
                var historical = includeHistory ? await _vm.Engine.GetIdentityReviewHistoryAsync(recordingId) : [];
                return (current, PersonIdentitySuggestions.Review(current, selectedId, current.PersonNames, historical));
            });
            if (revision != _navigationRevision || !IsVisible || !HasSameIdentitySource(document)
                || (Sentences.SelectedItem as UtteranceRow)?.Model.Id != selectedId) return;
            _identitySource = _document;
            _identityReview = report;
            RenderIdentityReview(document, report);
        }
        finally
        {
            _reviewingIdentity = false;
            UpdateIdentityReview(Sentences.SelectedItem as UtteranceRow);
        }
    }

    private void RenderIdentityReview(TranscriptDocument document, IdentityReview report)
    {
        var target = document.Utterances.First(line => line.Id == report.UtteranceId);
        var targetLabel = target.StartMs is { } offset ? " · " + MainViewModel.FormatTime(offset) : "";
        UiFeedback.Show(IdentityReviewStatus, (report.HasConflicts ? "线索冲突，保留原说话人标签。"
            : report.Candidates.Any(candidate => candidate.CanSelect) ? "找到可核对的建议，请查看证据后确认。"
            : "证据不足，保留原说话人标签。") + targetLabel);
        var targetButton = IdentityButton("定位待核对句", () => JumpToIdentityLineAsync(document.Recording.Id, target.Id, false));
        IdentityReviewCandidates.Children.Add(targetButton);
        foreach (var candidate in report.Candidates)
        {
            var body = new StackPanel { Margin = new Thickness(0, 5, 0, 4) };
            if (candidate.CanSelect)
                body.Children.Add(IdentityButton("选择此人，继续确认", () => SelectIdentityCandidateAsync(document, report, candidate)));
            foreach (var clue in candidate.Evidence.OrderBy(clue => ClueOrder(clue.Kind)))
            {
                var current = clue.RecordingId == document.Recording.Id;
                var title = ClueText(clue.Kind) + " · " + (current ? "本场" : clue.RecordingName);
                if (clue.StartMs is { } start) title += " · " + MainViewModel.FormatTime(start);
                body.Children.Add(IdentityText(title, "Caption"));
                body.Children.Add(IdentityText(clue.Text, "BodyText"));
                var actions = new WrapPanel();
                actions.Children.Add(IdentityButton("定位原话", () => JumpToIdentityLineAsync(clue.RecordingId, clue.UtteranceId, false), title));
                if (clue.StartMs.HasValue && clue.EndMs > clue.StartMs)
                    actions.Children.Add(IdentityButton("试听原话", () => JumpToIdentityLineAsync(clue.RecordingId, clue.UtteranceId, true), title));
                body.Children.Add(actions);
            }
            var label = candidate.Name + (candidate.CanSelect ? " · 建议核对" : " · 候选线索");
            IdentityReviewCandidates.Children.Add(new Expander { Header = label, Content = body, IsExpanded = candidate.CanSelect,
                Margin = new Thickness(0, 0, 0, 6) });
        }
    }

    private Task SelectIdentityCandidateAsync(TranscriptDocument document, IdentityReview report, IdentityCandidate candidate)
    {
        if (_identityReview != report || !candidate.CanSelect || !HasSameIdentitySource(document)
            || _document!.Utterances.FirstOrDefault(line => line.Id == report.UtteranceId) is not { } target
            || PageSpeakerName(target) is not null || !PersonIdentitySuggestions.IsUnnamed(target)
            || PersonChoice.Items.Cast<PersonOption>().FirstOrDefault(person => person.Id == candidate.PersonId) is not { } option)
            throw new InvalidOperationException("身份建议已变化，请重新核对。");
        Sentences.UnselectAll();
        SelectUtterance(target.Id);
        ScopeChoice.SelectedIndex = 0;
        PersonChoice.SelectedItem = option;
        _selectedSuggestion = (document.Recording.Id, target.Id, candidate.PersonId);
        UiFeedback.Show(AssignmentFeedback, "已选择该候选。核对后，点击「确认人物归属」应用到当前句。");
        AssignButton.Focus();
        return Task.CompletedTask;
    }

    private async Task JumpToIdentityLineAsync(Guid recordingId, Guid utteranceId, bool play)
    {
        if (_document?.Recording.Id != recordingId) await LoadAsync(recordingId);
        if (_document?.Recording.Id != recordingId || !_document.Utterances.Any(line => line.Id == utteranceId))
            throw new InvalidOperationException("这条引用已变化，请重新核对。");
        Sentences.UnselectAll();
        SelectUtterance(utteranceId);
        if (play) await PlayUtteranceAsync(isolatedChannel: true);
    }

    private Button IdentityButton(string label, Func<Task> action, string? description = null)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 8, 6), HorizontalAlignment = System.Windows.HorizontalAlignment.Left };
        button.SetResourceReference(StyleProperty, "Quiet");
        if (description is not null) AutomationProperties.SetHelpText(button, description);
        button.Click += async (_, _) => await _run(action);
        return button;
    }

    private static TextBlock IdentityText(string label, string style)
    {
        var text = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
        text.SetResourceReference(StyleProperty, style);
        return text;
    }

    private static int ClueOrder(IdentityClueKind kind) => kind switch
    {
        IdentityClueKind.Conflict => 0,
        IdentityClueKind.SelfIntroduction or IdentityClueKind.AddressAndReply => 1,
        IdentityClueKind.ConfirmedInRecording or IdentityClueKind.RelatedResponsibility => 2,
        _ => 3
    };

    private static string ClueText(IdentityClueKind kind) => kind switch
    {
        IdentityClueKind.SelfIntroduction => "自我介绍",
        IdentityClueKind.AddressAndReply => "点名与应答",
        IdentityClueKind.ConfirmedInRecording => "本片同组的人工确认",
        IdentityClueKind.RelatedResponsibility => "具体职责在场次间吻合",
        IdentityClueKind.NameMention => "提到姓名",
        IdentityClueKind.ConfirmedAttendance => "本场其他人工确认的发言",
        IdentityClueKind.Conflict => "身份相矛盾的原话",
        _ => "核对原话"
    };
}

internal static class TranscriptAssignment
{
    internal static string? Validate(Utterance? line, bool hasPerson, bool sameSpeaker, bool singleTarget,
        string clipStart, string clipEnd, out Core.Contracts.TimeRange? clip)
    {
        clip = null;
        if (line is null) return "请先选中一句转写文字。";
        if (!hasPerson) return "请选择人物。";
        if (sameSpeaker && string.IsNullOrWhiteSpace(line.RawSpeakerId))
            return "这句没有可靠的原始说话人编号，请使用“选中的句子”。";
        if (!line.IsOverlapping || (clipStart.Length == 0 && clipEnd.Length == 0)) return null;
        if (!singleTarget || line.TimingWarning is not null ||
            line.LocalStartMs is not { } start || line.LocalEndMs is not { } end || start < 0 || end <= start ||
            !long.TryParse(clipStart, out var from) || !long.TryParse(clipEnd, out var to) ||
            from < 0 || to <= from || to > end - start)
            return "请选择单句，并填写句内清晰切片的有效起止毫秒。";
        clip = new(start + from, start + to);
        return null;
    }

    internal static (Guid Recording, Guid Utterance, Guid Person)? RetainSuggestion(
        (Guid Recording, Guid Utterance, Guid Person)? suggestion, Utterance? line, Guid? person,
        int scope, int selectionCount) =>
        scope == 0 && selectionCount == 1 && line is not null && suggestion is { } candidate &&
        candidate.Recording == line.RecordingId && candidate.Utterance == line.Id && candidate.Person == person
            ? suggestion : null;
}
