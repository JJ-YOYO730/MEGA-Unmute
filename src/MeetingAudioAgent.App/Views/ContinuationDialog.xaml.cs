using System.Windows;
using System.Windows.Controls;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;

namespace MeetingAudioAgent.App.Views;

public partial class ContinuationDialog : Window
{
    private readonly Func<Guid, IReadOnlyList<TranscriptPlaybackTrack>> _findAudio;
    private readonly Func<TranscriptPlaybackTrack, CancellationToken, Task<string>> _decodeAudio;
    private readonly AudioPreviewPlayer _preview = new();
    private int _part;
    private long _previewRevision;
    private bool _lookingUp;
    private bool _updatingSlider;

    public ContinuationDialog(IReadOnlyList<RecordingContinuation> suggestions, Func<Guid, IReadOnlyList<TranscriptPlaybackTrack>> findAudio,
        Func<TranscriptPlaybackTrack, CancellationToken, Task<string>> decodeAudio)
    {
        _findAudio = findAudio;
        _decodeAudio = decodeAudio;
        InitializeComponent();
        _preview.Changed += UpdatePreview;
        Closed += (_, _) => ResetPreview();
        Pairs.ItemsSource = suggestions.Select(suggestion => new Candidate(suggestion, Describe(suggestion))).ToArray();
        Pairs.SelectedIndex = 0;
        UpdatePreview();
    }

    public RecordingContinuation? Selection => (Pairs.SelectedItem as Candidate)?.Suggestion;

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        if (Selection is not null) DialogResult = true;
    }

    private void Pairs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PreviewFirst is not null) ResetPreview();
    }

    private async void PreviewFirst_Click(object sender, RoutedEventArgs e) => await PlayPartAsync(1);
    private async void PreviewSecond_Click(object sender, RoutedEventArgs e) => await PlayPartAsync(2);

    internal async Task PlayPartAsync(int part)
    {
        if (Selection is not { } selected) return;
        ResetPreview();
        var revision = _previewRevision;
        _part = part;
        _lookingUp = true;
        UpdatePreview();
        try
        {
            var tracks = await Task.Run(() => _findAudio(part == 1 ? selected.FirstId : selected.SecondId));
            if (revision != _previewRevision) return;
            _lookingUp = false;
            if (tracks.Count == 0)
            {
                UpdatePreview();
                PreviewStatus.Text = $"第 {part} 段录音暂不可读，请核对原录音位置。";
            }
            else _preview.Play(tracks, _decodeAudio);
        }
        catch (Exception ex)
        {
            if (revision != _previewRevision) return;
            _lookingUp = false;
            UpdatePreview();
            PreviewStatus.Text = $"第 {part} 段试听失败。{ex.Message}";
        }
    }

    private void StopPreview_Click(object sender, RoutedEventArgs e) => ResetPreview();

    private void ResetPreview()
    {
        _previewRevision++;
        _part = 0;
        _lookingUp = false;
        _preview.Stop();
    }

    private void SeekPreview_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_updatingSlider && _preview.IsActive) _preview.Seek((long)e.NewValue);
    }

    private void UpdatePreview()
    {
        PreviewFirst.IsEnabled = PreviewSecond.IsEnabled = Selection is not null;
        StopPreview.IsEnabled = _lookingUp || _preview.IsActive;
        if (_preview.Error is { } error) PreviewStatus.Text = error;
        else if (_lookingUp || _preview.IsOpening) PreviewStatus.Text = $"正在准备第 {_part} 段…";
        else if (_preview.IsActive)
        {
            var position = MainViewModel.FormatTime(_preview.PositionMs);
            PreviewStatus.Text = $"正在试听第 {_part} 段 · {position}" + (_preview.EndMs is { } end ? " / " + MainViewModel.FormatTime(end) : "");
        }
        else PreviewStatus.Text = "可分别试听两段录音，并拖动进度查看不同位置。";

        _updatingSlider = true;
        SeekPreview.IsEnabled = _preview.IsActive && !_preview.IsOpening && _preview.EndMs is > 0;
        SeekPreview.Maximum = _preview.EndMs is > 0 ? _preview.EndMs.Value : 1;
        SeekPreview.Value = Math.Min(SeekPreview.Maximum, _preview.PositionMs);
        _updatingSlider = false;
    }

    private static string Describe(RecordingContinuation suggestion)
    {
        var evidence = suggestion.NumberedParts ? "连续片段编号" : suggestion.SharedMeetingTitle ? "标题相同"
            : suggestion.RestartTiming ? "短录音后接续长录音，需核对会议主题" : "录音来源相同";
        var interval = suggestion.GapMs < 0 ? $"首尾重叠 {-suggestion.GapMs / 1000.0:0.#} 秒" : $"首尾相隔 {suggestion.GapMs / 1000.0:0.#} 秒";
        return evidence + " · " + interval;
    }

    private sealed record Candidate(RecordingContinuation Suggestion, string Reason);
}
