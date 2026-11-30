using System.Windows;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Views;

public partial class RecordingDetailView
{
    private bool _checkingEcho;

    private void UpdateEchoRecheck(TranscriptDocument document)
    {
        var available = document.Recording.CanRecheckStereoEcho;
        RecheckStereoEcho.Visibility = available && !_vm.IsReviewOnly ? Visibility.Visible : Visibility.Collapsed;
        RecheckStereoEcho.IsEnabled = available && !_checkingEcho;
    }

    private async void RecheckStereoEcho_Click(object sender, RoutedEventArgs e) => await _run(async () =>
    {
        if (_checkingEcho || _vm.IsReviewOnly || _document is not { } document) return;
        _checkingEcho = true;
        UpdateEchoRecheck(document);
        try
        {
            UiFeedback.Show(Notice, "正在本地比对麦克风和电脑两轨…", StatusTone.Info);
            var result = await _vm.Engine.RecheckStereoEchoAsync(document.Recording.Id);
            if (_document?.Recording.Id != document.Recording.Id) return;
            await RefreshTranscriptAsync(document.Recording.Id);
            if (_document?.Recording.Id != document.Recording.Id) return;
            var message = $"已核验 {result.CheckedPairs} 对音频分片，检出 {result.ConfirmedLines} 条麦克风回声。";
            if (result.PossibleLines > 0) message += $" 另有 {result.PossibleLines} 条疑似回声供试听。";
            if (result.UnavailablePairs > 0) message += $" {result.UnavailablePairs} 对分片缺失或校验失败，保留原记录。";
            if (_document.Recording.MicrophoneSelfOnlyRequested == false) message += " 本场已关闭麦克风过滤，仍显示两路。";
            UiFeedback.Show(Notice, message, StatusTone.Info);
        }
        finally
        {
            _checkingEcho = false;
            if (_document is { } current) UpdateEchoRecheck(current);
        }
    });
}
