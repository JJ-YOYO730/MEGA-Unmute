using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Storage;
using ComboBox = System.Windows.Controls.ComboBox;

namespace MeetingAudioAgent.App;

internal static class TranscriptEditingSmokeChecks
{
    internal static async Task VerifyAsync(MainWindow window, AppServices services, string directory, List<string> checks)
    {
        var store = new SqliteRepository(services.Paths);
        var first = Fixture("first", 5_000);
        var second = Fixture("second", 8_000);
        var removed = await services.Voice.CreatePersonAsync("Alpha fixture");
        var retained = await services.Voice.CreatePersonAsync("Omega fixture");
        var chunk = new Chunk(Guid.NewGuid(), first.Id, 0, first.ConfigVersion, first.SnapshotPath!, 0, 80_000, 16_000, "audio-fixture", ChunkState.Completed);
        store.SaveChunk(chunk);
        const string removedText = "仅此人物的试验发言";
        const string retainedText = "应保留的试验发言";
        var removedLineId = Guid.NewGuid();
        var retainedLineId = Guid.NewGuid();
        store.SaveUtterances([
            new(removedLineId, first.Id, chunk.Id, 0, removedText, null, "0", 0, 1800, 0, 1800, ManualPersonId: removed.Id, IdentitySource: IdentitySource.Manual),
            new(retainedLineId, first.Id, chunk.Id, 1, retainedText, null, "1", 2500, 4000, 2500, 4000, ManualPersonId: retained.Id, IdentitySource: IdentitySource.Manual)
        ]);
        await window.ViewModel.RefreshAsync();
        await window.OpenTranscriptAsync(first.Id);
        window.Detail.SpeakerExclusionsPane.IsExpanded = true;
        window.Detail.SpeakerExclusionChoice.SelectedIndex = 0;
        window.Detail.VoiceEnrollmentPane.IsExpanded = true;
        window.Detail.SelectUtterance(removedLineId);
        await CheckComboLabelsAsync(window.Detail.PersonChoice, "Alpha fixture", "未归属 / 清除人物归属");
        await CheckComboLabelsAsync(window.Detail.SpeakerExclusionChoice, "Alpha fixture · 1 句", "Omega fixture · 1 句");
        await window.Detail.LoadAsync(first.Id);
        CheckSelectedLabel(window.Detail.PersonChoice, "Alpha fixture");
        CheckSelectedLabel(window.Detail.SpeakerExclusionChoice, "Alpha fixture · 1 句");
        checks.Add("原始转写人物下拉框展开及收起均显示名称，刷新后保留同一人物");
        await CheckCreatePersonAsync(window, (SmokeVoiceService)services.Voice);
        checks.Add("转写页刷新期间可选中新建人物，重复提交不会创建第二个人物，问号占位符不会写入");
        await window.Detail.ApplySpeakerExclusionAsync(true);
        Require(window.Detail.Sentences.Items.Count == 1 && window.Detail.RestoreSpeakerButton.IsEnabled,
            "移除本场人物后，原始转写仍显示了已排除发言或缺少恢复操作。");
        CheckSelectedLabel(window.Detail.SpeakerExclusionChoice, "Alpha fixture · 1 句 · 已移除");
        window.Detail.PlayRecordingButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        try
        {
            await UntilAsync(() => window.Detail.PlaybackStatus.Text.StartsWith("正在试听 · ", StringComparison.Ordinal));
            Require(!window.Detail.PlaybackStatus.Text.StartsWith("正在试听 · 00:00", StringComparison.Ordinal),
                "整场试听从已排除人物独占的起始区间开始播放。");
        }
        finally { window.Detail.StopPlayback(); }
        await window.Detail.ApplySpeakerExclusionAsync(false);
        Require(window.Detail.Sentences.Items.Count == 2, "恢复人物后没有找回原转写段落。");
        await CheckMeetingNoiseAsync(window, services, first.Id, removedLineId, retainedLineId);
        checks.Add("原始转写可按所选范围标记本场路人杂音并恢复，未生成新人物档案");

        window.Detail.ShowParticipantLines(first.Id, "Alpha fixture", [removedLineId]);
        Require(window.Detail.Sentences.Items.OfType<UtteranceRow>().Select(row => row.Model.Id).SequenceEqual([removedLineId])
            && window.Detail.ParticipantFilterLabel.Text == "Alpha fixture · 1 句", "参会人筛选未精确显示对应的转写句子。");
        window.Detail.SelectUtterance(removedLineId);
        window.Detail.EditedText = "本组发言的未保存修订";
        await window.Detail.LoadAsync(first.Id);
        Require(window.Detail.Sentences.Items.Count == 1 && window.Detail.EditedText == "本组发言的未保存修订",
            "刷新筛选结果时丢失了参会人筛选或未保存的修订。");
        await window.Detail.SaveEditorAsync();
        Require(window.Detail.Sentences.Items.OfType<UtteranceRow>().Single() is { } saved
            && saved.Model.Id == removedLineId && saved.Model.DisplayText == "本组发言的未保存修订",
            "保存修订后，参会人筛选未保留当前句子的最新内容。");
        await window.Detail.RestoreOriginalAsync();
        window.Detail.ShowAllParticipantLinesButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Require(window.Detail.Sentences.Items.Count == 2 && window.Detail.ParticipantFilterBanner.Visibility == Visibility.Collapsed,
            "显示全部转写后未恢复原列表。");
        window.Detail.ShowParticipantLines(first.Id, "Alpha fixture", [removedLineId]);
        await window.OpenTranscriptAtAsync(first.Id, retainedLineId.ToString("N"));
        Require(window.Detail.Sentences.SelectedItem is UtteranceRow selected && selected.Model.Id == retainedLineId
            && window.Detail.Sentences.Items.Count == 2, "普通原文引用仍受上一次参会人筛选影响。");
        window.Detail.ShowParticipantLines(first.Id, "Alpha fixture", [removedLineId]);
        await window.Detail.LoadAsync(second.Id);
        Require(window.Detail.ShowParticipantLines(first.Id, "Alpha fixture", [removedLineId]) is null
            && window.Detail.ParticipantFilterBanner.Visibility == Visibility.Collapsed, "参会人筛选串到了其他录音。");
        checks.Add("参会人筛选按句定位，刷新保留草稿，支持保存修订和恢复全部，且不影响原文跳转或切换录音");

        var time = DateTimeOffset.UtcNow;
        var pair = new RecordingContinuation(first.Id, first.Name, time, second.Id, second.Name, time.AddSeconds(5), 0, true, true);
        var dialog = new Views.ContinuationDialog([pair], id => services.Engine.GetTranscriptPlaybackTracks(id), services.Engine.DecodePlaybackFileAsync)
            { Owner = window, ShowActivated = false };
        dialog.Show();
        try
        {
            await dialog.PlayPartAsync(1);
            await UntilAsync(() => dialog.SeekPreview.IsEnabled && dialog.PreviewStatus.Text.StartsWith("正在试听第 1 段", StringComparison.Ordinal));
            Require(Math.Abs(dialog.SeekPreview.Maximum - 5_000) < 300, "续录菜单没有打开第一段原录音。");
            await dialog.PlayPartAsync(2);
            await UntilAsync(() => dialog.SeekPreview.IsEnabled && dialog.PreviewStatus.Text.StartsWith("正在试听第 2 段", StringComparison.Ordinal));
            Require(Math.Abs(dialog.SeekPreview.Maximum - 8_000) < 300, "续录菜单没有切换到第二段原录音。");
        }
        finally { dialog.Close(); }
        checks.Add("WPF 移除人物并恢复原转写，整场试听从保留时间开始；续录菜单分别播放两段静音 WAV 和正确时长");

        await CheckReverseMultiSelectAsync(window, services, store, second, retained.Id);
        checks.Add("WPF 逆序多选在人物归属、增句和印章刷新后保留主句、草稿及试听，隐藏主句或编辑错位时不会改写其他句");

        Recording Fixture(string part, int duration)
        {
            var source = Path.Combine(directory, $"audition-{part}.wav");
            WavePcm.Write(source, new(16_000, 1, 16, new byte[duration * 32]));
            return store.SaveRecording(new(Guid.NewGuid(), Path.GetFileName(source), Guid.NewGuid().ToString("N"), source,
                "audio-fixture", RecordingState.Completed, DurationMs: duration));
        }
    }

    private static async Task CheckReverseMultiSelectAsync(MainWindow window, AppServices services,
        SqliteRepository store, Recording recording, Guid personId)
    {
        var chunk = new Chunk(Guid.NewGuid(), recording.Id, 0, recording.ConfigVersion, recording.SnapshotPath!,
            0, 128_000, 16_000, "audio-fixture", ChunkState.Completed);
        store.SaveChunk(chunk);
        var a = new Utterance(Guid.NewGuid(), recording.Id, chunk.Id, 0, "前句原文", "前句已有修订", "0", 0, 1500, 0, 1500);
        var b = new Utterance(Guid.NewGuid(), recording.Id, chunk.Id, 1, "后句原文", null, "1", 2000, 5000, 2000, 5000);
        store.SaveUtterances([a, b]);
        await window.ViewModel.RefreshAsync();
        await window.OpenTranscriptAsync(recording.Id);
        var detail = window.Detail;
        const string draft = "后句未提交的修订";
        detail.SelectUtterance(b.Id);
        detail.EditedText = draft;
        detail.Sentences.SelectedItems.Add(detail.Sentences.Items.Cast<UtteranceRow>().Single(row => row.Model.Id == a.Id));
        RequirePair(draft, "逆序加选");

        var personIndex = window.ViewModel.Persons.Select(person => person.Id).ToList().IndexOf(personId);
        Require(personIndex >= 0, "合成测试人物未载入。");
        detail.PersonChoice.SelectedIndex = personIndex + 2;
        detail.ScopeChoice.SelectedIndex = 0;
        detail.EnrollVoice.IsChecked = false;
        detail.Editor.Select(1, 3);
        await detail.PlayUtteranceAsync();
        try
        {
            var preview = detail.PreviewForChecks;
            await UntilAsync(() => preview.IsActive && !preview.IsOpening);
            preview.Pause();
            var position = preview.PositionMs;
            await detail.ApplyAssignmentAsync((_, message) =>
            {
                Require(message.Contains("2 句", StringComparison.Ordinal), "人物归属未包含选中的两句。");
                return Task.FromResult(true);
            });
            Require(store.GetUtterances(recording.Id).Count(line => line.ManualPersonId == personId) == 2,
                "多选人物归属没有写入两句。");
            RequirePair(draft, "人物归属");
            var before = await services.Engine.GetReviewTranscriptAsync(recording.Id);
            store.SaveUtterances([new(Guid.NewGuid(), recording.Id, chunk.Id, 2, "新增转写", null, "2", 5500, 7000, 5500, 7000)]);
            var after = await services.Engine.GetReviewTranscriptAsync(recording.Id);
            await detail.CheckReversedReadsAsync(before, after, oldIsBackground: false);
            Require(detail.Sentences.Items.Count == 3, "后台新增转写未显示。");
            RequirePair(draft, "后台增句");
            detail.RefreshStampsForCheck();
            RequirePair(draft, "印章重绘");
            Require(preview.IsActive && preview.IsPaused && preview.PositionMs == position &&
                detail.Editor.SelectionStart == 1 && detail.Editor.SelectionLength == 3,
                "刷新打断了试听或重置了编辑框中的选区。");
        }
        finally { detail.StopPlayback(); }

        await detail.SaveEditorAsync();
        RequireStored(draft);
        RequirePair(draft, "保存正文");
        await detail.RestoreOriginalAsync();
        RequireStored(null);
        RequirePair(b.OriginalText, "恢复原文");

        detail.EditedText = draft;
        detail.ShowParticipantLines(recording.Id, "前句", [a.Id]);
        Require(detail.Sentences.Items.Count == 1 && detail.Sentences.SelectedItems.Count == 0 &&
            detail.Sentences.SelectedItem is null && detail.EditedText == "" &&
            !detail.SaveTextButton.IsEnabled && !detail.RestoreTextButton.IsEnabled,
            "主句隐藏后仍可将原编辑框保存到剩余句子。");
        await detail.SaveEditorAsync();
        await detail.RestoreOriginalAsync();
        RequireStored(null);
        detail.ClearParticipantLines();
        detail.SelectUtterance(b.Id);
        Require(detail.EditedText == draft, "重新选择主句后没有恢复该句草稿。");

        detail.SelectWithoutEditorForCheck(a.Id);
        Require(detail.Sentences.SelectedItem is UtteranceRow other && other.Model.Id == a.Id &&
            detail.EditedText == draft, "未能构造列表与编辑框暂时错位的场景。");
        await detail.SaveEditorAsync();
        RequireStored(null);
        await detail.RestoreOriginalAsync();
        RequireStored(null);
        detail.SelectUtterance(b.Id);
        await detail.RestoreOriginalAsync();

        void RequirePair(string text, string step)
        {
            Require(detail.Sentences.SelectedItem is UtteranceRow primary && primary.Model.Id == b.Id &&
                detail.Sentences.SelectedItems.Cast<UtteranceRow>().Select(row => row.Model.Id).ToHashSet().SetEquals([a.Id, b.Id])
                && detail.EditedText == text, step + "后主选句、多选范围或草稿错位。");
        }
        void RequireStored(string? expectedB)
        {
            var saved = store.GetUtterances(recording.Id).ToDictionary(line => line.Id);
            Require(saved[a.Id].EditedText == a.EditedText && saved[b.Id].EditedText == expectedB,
                "保存或恢复命令写到了另一句转写。");
        }
    }

    private static async Task CheckMeetingNoiseAsync(MainWindow window, AppServices services, Guid recordingId,
        Guid noiseLineId, Guid retainedLineId)
    {
        var detail = window.Detail;
        var people = await services.Voice.GetPersonsAsync();
        detail.SelectUtterance(noiseLineId);
        detail.PersonChoice.SelectedIndex = 1;
        detail.ScopeChoice.SelectedIndex = 0;
        CheckSelectedLabel(detail.PersonChoice, "路人杂音（仅本场）");
        Require(detail.AssignButton.IsEnabled && Equals(detail.AssignButton.Content, "标记为路人杂音")
            && detail.EnrollVoice.Visibility == Visibility.Collapsed && detail.LockIdentity.Visibility == Visibility.Collapsed,
            "选择路人杂音时，操作或声纹选项显示不正确。");
        await detail.LoadAsync(recordingId);
        CheckSelectedLabel(detail.PersonChoice, "路人杂音（仅本场）");
        detail.PersonChoice.SelectedIndex = 0;
        Require(Equals(detail.AssignButton.Content, "确认人物归属") && detail.EnrollVoice.Visibility == Visibility.Visible
            && detail.LockIdentity.Visibility == Visibility.Visible, "切回普通人物归属后未恢复声纹与锁定选项。");
        detail.PersonChoice.SelectedIndex = 1;
        await detail.ApplyAssignmentAsync((title, message) =>
        {
            Require(title == "标记本场路人杂音" && message.Contains("1 句", StringComparison.Ordinal),
                "标记确认未显示本场和所选句数。");
            return Task.FromResult(true);
        });
        Require(detail.Sentences.Items.OfType<UtteranceRow>().Select(row => row.Model.Id).SequenceEqual([retainedLineId]),
            "标记杂音后隐藏了未选中的句子，或未隐藏已标记的句子。");
        Require((await services.Voice.GetPersonsAsync()).Select(person => person.Id).ToHashSet().SetEquals(people.Select(person => person.Id)),
            "标记本场杂音改变了人物档案。");

        var transcript = await services.Engine.GetTranscriptAsync(recordingId);
        var choices = transcript.Speakers.ToArray();
        var noise = Array.FindIndex(choices, speaker => speaker.IsExcluded && speaker.Name.StartsWith("路人杂音", StringComparison.Ordinal));
        Require(noise >= 0 && choices[noise].UtteranceCount == 1, "本场路人杂音缺少可恢复的记录。");
        detail.SpeakerExclusionChoice.SelectedIndex = noise;
        await detail.ApplySpeakerExclusionAsync(false);
        Require(detail.Sentences.Items.OfType<UtteranceRow>().Any(row => row.Model.Id == noiseLineId),
            "恢复路人杂音后未重新显示原来的句子。");
    }

    private static async Task CheckCreatePersonAsync(MainWindow window, SmokeVoiceService voice)
    {
        var detail = window.Detail;
        detail.NewPersonName.Text = "？";
        await detail.CreatePersonAsync();
        Require(detail.AssignmentFeedback.Text == "请填写新人物姓名。"
            && (await voice.GetPersonsAsync()).All(person => person.Name != "？"), "问号占位符被保存为人物。");

        const string createdName = "转写页新建人物";
        detail.NewPersonName.Text = createdName;
        var timeout = TimeSpan.FromSeconds(5);
        var personsRead = voice.DelayNextPersonsRead();
        var create = detail.CreatePersonAsync();
        SmokeVoiceService.PendingRead? transcriptRead = null;
        try
        {
            await personsRead.Entered.Task.WaitAsync(timeout);
            // Keep the transcript snapshot waiting after the view model has published the person list.
            transcriptRead = voice.DelayNextPersonsRead();
            detail.NewPersonName.Text = createdName;
            await detail.CreatePersonAsync().WaitAsync(timeout);
            detail.NewPersonName.Text = "等待期间的新输入";
            personsRead.Release.TrySetResult();
            await transcriptRead.Entered.Task.WaitAsync(timeout);
            await create.WaitAsync(timeout);
            CheckSelectedLabel(detail.PersonChoice, createdName);
            Require(detail.NewPersonName.Text == "等待期间的新输入"
                && window.ViewModel.Persons.Count(person => person.Name == createdName) == 1, "新建人物时丢失新输入或重复创建记录。");
        }
        finally
        {
            personsRead.Release.TrySetResult();
            transcriptRead?.Release.TrySetResult();
            detail.NewPersonName.Clear();
        }
    }

    private static async Task CheckComboLabelsAsync(ComboBox combo, string selectedLabel, string otherLabel)
    {
        combo.BringIntoView();
        CheckSelectedLabel(combo, selectedLabel);
        combo.IsDropDownOpen = true;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var labels = Enumerable.Range(0, combo.Items.Count)
                .Select(combo.ItemContainerGenerator.ContainerFromIndex)
                .OfType<FrameworkElement>()
                .Select(RenderedText).ToArray();
            Require(labels.Contains(selectedLabel) && labels.Contains(otherLabel), "下拉列表未显示预期的人物名称。");
        }
        finally { combo.IsDropDownOpen = false; }
        CheckSelectedLabel(combo, selectedLabel);
    }

    private static void CheckSelectedLabel(ComboBox combo, string expected)
    {
        combo.ApplyTemplate();
        var presenter = (ContentPresenter)combo.Template.FindName("Selected", combo);
        Require(RenderedText(presenter) == expected, $"人物下拉框应显示「{expected}」。");
    }

    private static string RenderedText(FrameworkElement element)
    {
        element.ApplyTemplate();
        return element is TextBlock text ? text.Text : string.Concat(
            Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(element))
                .Select(index => VisualTreeHelper.GetChild(element, index))
                .OfType<FrameworkElement>().Select(RenderedText));
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(8);
        while (!condition() && DateTimeOffset.UtcNow < until) await Task.Delay(20);
        Require(condition(), "静音试听夹具未能打开本机播放器。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
