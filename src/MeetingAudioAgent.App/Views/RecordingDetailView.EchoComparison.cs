using System.IO;
using System.Windows;
using System.Windows.Controls;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Domain;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;

namespace MeetingAudioAgent.App.Views;

public partial class RecordingDetailView
{
    private async void CompareEcho_Click(object sender, RoutedEventArgs e) => await _run(async () =>
    {
        if (_vm.IsReviewOnly || _document is not { } document || Sentences.SelectedItem is not UtteranceRow row
            || row.Model.PossibleStereoEchoOfUtteranceId is not { } targetId) return;
        var playback = document.Utterances.FirstOrDefault(line => line.Id == targetId)
            ?? throw new InvalidOperationException("对应的电脑发言当前不可见，无法核对折叠。");
        StopPlayback();
        if (!CompareStereoLines(document, row.Model, playback)) return;
        await _vm.Engine.ConfirmPossibleStereoEchoAsync(document.Recording.Id, row.Model.Id, targetId);
        await RefreshTranscriptAsync(document.Recording.Id);
        UiFeedback.Show(Notice, "已按人工确认折叠麦克风副本，可在「核对麦克风」中恢复。", StatusTone.Success);
    });

    private bool CompareStereoLines(TranscriptDocument document, Utterance microphone, Utterance computer)
    {
        var content = new StackPanel { Margin = new Thickness(16) };
        var window = new Window { Owner = Window.GetWindow(this), Title = "核对疑似麦克风回声",
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = 650, Height = 440,
            Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        window.SetResourceReference(BackgroundProperty, "Brush.Surface.App");
        var status = new TextBlock { Text = "分别试听两路。麦克风里如有独立插话，请保留两条。", TextWrapping = TextWrapping.Wrap };
        var confirm = new Button { Content = "确认是同一句，折叠麦克风副本", IsEnabled = false };
        var player = new AudioPreviewPlayer();
        var played = new HashSet<Guid>();
        Guid? listening = null;
        player.Changed += () =>
        {
            if (player.Error is { } error) status.Text = error;
            if (listening is { } id && player.IsActive && !player.IsOpening)
            {
                played.Add(id);
                confirm.IsEnabled = played.Count == 2;
            }
        };
        window.Closed += (_, _) => player.Stop();
        void AddLane(string name, Utterance line)
        {
            var chunk = document.Chunks.Single(item => item.Id == line.ChunkId);
            var available = File.Exists(chunk.WavPath) && line.EndMs > line.StartMs;
            content.Children.Add(new TextBlock { Text = $"{name}　{MainViewModel.FormatTime(line.StartMs)}–{MainViewModel.FormatTime(line.EndMs)}",
                FontWeight = FontWeights.SemiBold });
            content.Children.Add(new TextBlock { Text = line.DisplayText, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6) });
            var play = new Button { Content = available ? $"试听{name}" : $"{name}分轨音频不可用", IsEnabled = available,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 14) };
            play.Click += (_, _) =>
            {
                listening = line.Id;
                player.Play([new(chunk.WavPath, chunk.StartMs, chunk.DurationMs)], _vm.Engine.DecodePlaybackFileAsync,
                    startMs: line.StartMs!.Value, endMs: line.EndMs);
            };
            content.Children.Add(play);
        }
        AddLane("麦克风", microphone);
        AddLane("电脑", computer);
        content.Children.Add(status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        var keep = new Button { Content = "暂不折叠", IsCancel = true, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        confirm.Click += (_, _) => window.DialogResult = true;
        actions.Children.Add(keep);
        actions.Children.Add(confirm);
        content.Children.Add(actions);
        return window.ShowDialog() == true;
    }
}
