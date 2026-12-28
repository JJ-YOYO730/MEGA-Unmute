using System.Windows;
using System.Windows.Controls;
using Binding = System.Windows.Data.Binding;
using DataGrid = System.Windows.Controls.DataGrid;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Views;

public partial class RecordingDetailView
{
    private Guid? _speechOptionsRecording;
    private bool _lastSpeechFilter;
    private bool _reviewingMicrophone;
    internal void LeaveMicrophoneReview() => _reviewingMicrophone = false;

    private void UpdateSpeechOptions(TranscriptDocument document)
    {
        UpdateEchoRecheck(document);
        var recording = document.Recording;
        if (document.SpeakerReview is { } report)
        {
            SpeakerReviewPane.Visibility = Visibility.Visible;
            if (_speechOptionsRecording != recording.Id) SpeakerReviewPane.IsExpanded = false;
            var counts = document.Utterances.CountBy(report.Kind).Select(x => $"{SpeakerGroupName(x.Key)} {x.Value} 句");
            SpeakerReviewNote.Text = string.Join(" · ", counts) + "\n" + report.Evidence + " " + report.Detail;
        }
        else SpeakerReviewPane.Visibility = Visibility.Collapsed;
        RevokePageSpeakerLabelsButton.ToolTip = recording.SegmentCount > 0
            ? "只撤销合并录音的页面姓名候选，原分段的标注和声纹样本均保留。"
            : "撤销本场根据会议页面自动填写的姓名，暂停使用本场自动学习且未复核的声音样本。";
        var known = recording.ChannelLayout == CaptureChannelLayout.LeftMicrophoneRightComputer;
        var filter = _vm.Recordings.FirstOrDefault(row => row.Id == recording.Id)?.Filter;
        var editable = !_vm.IsReviewOnly && (recording.CanConfigureMicrophoneFilter || recording.CanToggleMicrophoneFilter)
            && filter?.Lock is null;
        if (_speechOptionsRecording != recording.Id)
        {
            _reviewingMicrophone = false;
            SpeechOptionsPane.IsExpanded = true;
            ConfirmChannelLayout.IsChecked = known;
            FilterMicrophone.IsChecked = filter?.Enabled ?? recording.MicrophoneSelfOnlyRequested;
        }
        else if (FilterMicrophone.IsChecked == _lastSpeechFilter || !editable)
            FilterMicrophone.IsChecked = filter?.Enabled ?? recording.MicrophoneSelfOnlyRequested;
        if (known) ConfirmChannelLayout.IsChecked = true;
        _speechOptionsRecording = recording.Id;
        _lastSpeechFilter = filter?.Enabled ?? recording.MicrophoneSelfOnlyRequested;
        SpeechOptionsPane.IsEnabled = true;
        // Imported audio with no verified receipt stays mixed until a person confirms the sources.
        var canConfirm = !_vm.IsReviewOnly && !known && recording.CanConfigureMicrophoneFilter && recording.IsImported;
        ConfirmChannelLayout.Visibility = canConfirm ? Visibility.Visible : Visibility.Collapsed;
        ConfirmChannelLayout.IsEnabled = canConfirm;
        FilterMicrophone.IsEnabled = SaveSpeechOptions.IsEnabled = editable || canConfirm;
        ViewFullSpeech.IsEnabled = document.AllUtterances.Count > 0 || document.NonSpeechRanges.Count > 0;
        FilterRemedy.Content = filter?.Action;
        FilterRemedy.Visibility = filter?.Action is null ? Visibility.Collapsed : Visibility.Visible;
        RetranscribeButton.IsEnabled = !_vm.IsReviewOnly && recording.RetranscriptionBlockReason is null;
        RetranscribeButton.ToolTip = _vm.IsReviewOnly ? "离线预览无法重新转写。" : recording.RetranscriptionBlockReason;
        RetranscriptionUnavailable.Text = recording.AudioRetiredAtUtc is null ? "" : recording.RetranscriptionBlockReason;
        RetranscriptionUnavailable.Visibility = recording.AudioRetiredAtUtc is null ? Visibility.Collapsed : Visibility.Visible;
        var status = filter is not null ? string.Join(" · ", new[] { filter.Status, filter.Lock }.OfType<string>()) : document.SpeechProcessingNote ?? (editable
            ? "开始转写前可设置。在『我的跟进』确认『这是我』，并在人物页核对本人声音样本。"
            : "本场已开始处理，可在这里查看完整转写和原时间轴。");
        if (document.NonSpeechRanges.Count > 0) status += $" 识别到 {document.NonSpeechRanges.Count} 段长静音或稳定背景声。";
        SpeechStatus.Text = canConfirm
            ? "没有可核验的声道信息。确认左右来源并保存后可分轨转写、核对回声及过滤麦克风。不确定时请保留混合转写。"
            : document.MicrophoneFilterSafetyReason ?? status;
        var unconfirmed = document.MicrophoneReview.Values.Count(value => value == MicrophoneReviewState.Unconfirmed);
        var hidden = document.MicrophoneReview.Count - unconfirmed;
        if (document.MicrophoneReview.Count == 0) _reviewingMicrophone = false;
        ReviewMicrophoneButton.Visibility = document.MicrophoneReview.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ReviewMicrophoneButton.Content = _reviewingMicrophone ? "返回全部转写" : $"核对麦克风（{unconfirmed} 未确认 · {hidden} 已隐藏）";
    }

    private void ReviewMicrophone_Click(object sender, RoutedEventArgs e)
    {
        if (_document is not { } doc) return;
        var selected = (Sentences.SelectedItem as UtteranceRow)?.Model;
        _reviewingMicrophone = !_reviewingMicrophone;
        UpdateSpeechOptions(doc);
        RefreshNames();
        var paired = selected is null ? null : Sentences.Items.OfType<UtteranceRow>().FirstOrDefault(row =>
            _reviewingMicrophone ? row.Model.FoldedEchoReference == selected.Id
                && row.MicrophoneState == MicrophoneReviewState.Hidden : row.Model.Id == selected.FoldedEchoReference);
        if (paired is not null)
        {
            Sentences.SelectedItem = paired;
            Sentences.ScrollIntoView(paired);
        }
        else if (_reviewingMicrophone && Sentences.SelectedItem is null) Sentences.SelectedIndex = 0;
        Sentences.Focus();
    }

    private async void RestoreMicrophone_Click(object sender, RoutedEventArgs e) => await _run(async () =>
    {
        if (_vm.IsReviewOnly || Sentences.SelectedItem is not UtteranceRow { MicrophoneState: MicrophoneReviewState.Hidden } row) return;
        await _vm.Engine.RestoreMicrophoneSpeechAsync(row.Model.RecordingId, row.Model.Id);
        await RefreshTranscriptAsync(row.Model.RecordingId);
        if (_document?.Recording.Id == row.Model.RecordingId) UiFeedback.Show(Notice, "已设为保留此句。", StatusTone.Success);
    });

    private async void FilterRemedy_Click(object sender, RoutedEventArgs e) => await _run(async () =>
    {
        if (_document is { } doc && Window.GetWindow(this) is MainWindow main)
            await main.ResolveMicrophoneFilterAsync(doc.Recording.Id);
    });

    private async void Retranscribe_Click(object sender, RoutedEventArgs e) => await _run(async () =>
    {
        if (_document is not { } document || Window.GetWindow(this) is not MainWindow main
            || !await main.ConfirmRetranscriptionAsync(document.Recording)) return;
        StopPlayback();
        foreach (var line in document.AllUtterances)
        {
            _drafts.Remove(line.Id);
            _savedTexts.Remove(line.Id);
        }
        if (_document?.Recording.Id == document.Recording.Id)
        {
            _editingUtterance = null;
            await RefreshTranscriptAsync(document.Recording.Id);
        }
    });

    internal void FocusFilterAction(Guid id, string action)
    {
        if (_document?.Recording.Id != id) return;
        var layout = action == "确认声道";
        var pane = layout ? SpeechOptionsPane : VoiceEnrollmentPane;
        pane.IsExpanded = true;
        pane.BringIntoView();
        if (layout && ConfirmChannelLayout.IsEnabled) ConfirmChannelLayout.Focus();
        else UiFeedback.Show(Notice, layout ? "本场声道已锁定。请在新录音开始转写前核对左麦克风、右电脑，并保存处理选项。"
            : "选择本人独说至少 3 秒的一句，试听后在人物栏选择本人并确认归属。", StatusTone.Info);
    }

    private async void SaveSpeechOptions_Click(object sender, RoutedEventArgs e) => await _run(async () =>
    {
        if (_document is not { } document || !SaveSpeechOptions.IsEnabled) return;
        if (ConfirmChannelLayout.IsEnabled && ConfirmChannelLayout.IsChecked != true && FilterMicrophone.IsChecked == true)
        {
            UiFeedback.Show(Notice, "仅保留本人需要先确认左右声道。若来源不确定，请关闭麦克风过滤。", StatusTone.Warning);
            return;
        }
        await _vm.Engine.ConfigureMicrophoneFilterAsync(document.Recording.Id,
            FilterMicrophone.IsChecked == true, ConfirmChannelLayout.IsChecked == true);
        await _vm.RefreshAsync();
        await RefreshTranscriptAsync(document.Recording.Id);
        UiFeedback.Show(Notice, "已保存本场录音处理选项。", StatusTone.Success);
    });

    private void ViewFullSpeech_Click(object sender, RoutedEventArgs e)
    {
        if (_document is not { } document) return;
        var lanes = document.Chunks.ToDictionary(chunk => chunk.Id, chunk => chunk.Channel);
        var table = new DataGrid { IsReadOnly = true, AutoGenerateColumns = false, IsSynchronizedWithCurrentItem = false };
        table.Columns.Add(new DataGridTextColumn { Header = "录音位置", Binding = new Binding(nameof(FullSpeechRow.Time)), Width = 110 });
        table.Columns.Add(new DataGridTextColumn { Header = "来源 / 人物", Binding = new Binding(nameof(FullSpeechRow.Source)), Width = 155 });
        var textStyle = new Style(typeof(TextBlock));
        textStyle.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        textStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(6, 4, 6, 4)));
        table.Columns.Add(new DataGridTextColumn { Header = "记录", Binding = new Binding(nameof(FullSpeechRow.Text)), Width = new DataGridLength(1, DataGridLengthUnitType.Star), ElementStyle = textStyle });
        var self = _readSelfPersonId();
        table.ItemsSource = document.AllUtterances.Select(line =>
        {
            var lane = lanes.GetValueOrDefault(line.ChunkId) switch { AudioChannel.Microphone => "麦克风", AudioChannel.Computer => "电脑", _ => "录音" };
            var person = TranscriptSpeakerName(document, line, self);
            var warning = line.RecognitionWarning is not null && line.EditedText is null ? "【听辨疑点】" : "";
            var state = document.MicrophoneReview.GetValueOrDefault(line.Id) switch
            { MicrophoneReviewState.Hidden when line.ManualEchoOfUtteranceId.HasValue => " · 人工确认回声",
                MicrophoneReviewState.Hidden when line.IsVerifiedWeakEcho => " · 回声折叠", MicrophoneReviewState.Hidden => " · 已隐藏",
                MicrophoneReviewState.Unconfirmed => " · 未确认", _ => "" };
            if (line.PossibleStereoEchoOfUtteranceId.HasValue && !line.ManualEchoOfUtteranceId.HasValue) state += " · 疑似麦克风回声";
            if (line.ExcludesGroupInheritedAudio) state += " · 重叠·同组继承";
            return new FullSpeechRow(line.StartMs ?? long.MaxValue, MainViewModel.FormatTime(line.StartMs),
                lane + " · " + person + state, warning + line.DisplayText);
        }).Concat(document.NonSpeechRanges.Select(range => new FullSpeechRow(range.StartMs, MainViewModel.FormatTime(range.StartMs),
            "音频分析", $"{(range.Kind == AudioNonSpeechKind.NearSilence ? "长静音" : "稳定背景声")}，到 {MainViewModel.FormatTime(range.EndMs)}")))
            .OrderBy(row => row.Position).ToArray();
        var panel = new DockPanel { Margin = new Thickness(16) };
        var description = new TextBlock { Text = "完整识别记录包含处理前两路发言和静音标记，时间以原录音为准。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(description, Dock.Top);
        panel.Children.Add(description);
        panel.Children.Add(table);
        var window = new Window { Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Title = "完整转写与时间轴", Width = 830, Height = 590, MinWidth = 480, MinHeight = 300, Content = panel };
        window.SetResourceReference(BackgroundProperty, "Brush.Surface.App");
        window.ShowDialog();
    }

    private sealed record FullSpeechRow(long Position, string Time, string Source, string Text);
}
