using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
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
        store.SaveUtterances([
            new(removedLineId, first.Id, chunk.Id, 0, removedText, null, "0", 0, 1800, 0, 1800, ManualPersonId: removed.Id, IdentitySource: IdentitySource.Manual),
            new(Guid.NewGuid(), first.Id, chunk.Id, 1, retainedText, null, "1", 2500, 4000, 2500, 4000, ManualPersonId: retained.Id, IdentitySource: IdentitySource.Manual)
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

        Recording Fixture(string part, int duration)
        {
            var source = Path.Combine(directory, $"audition-{part}.wav");
            WavePcm.Write(source, new(16_000, 1, 16, new byte[duration * 32]));
            return store.SaveRecording(new(Guid.NewGuid(), Path.GetFileName(source), Guid.NewGuid().ToString("N"), source,
                "audio-fixture", RecordingState.Completed, DurationMs: duration));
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
