using System.Windows;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Views;

public partial class RecordingDetailView
{
    private (Guid RecordingId, string Label, HashSet<Guid> LineIds, SpeakerReviewKind? Kind)? _participantFilter;

    private static string SpeakerGroupName(SpeakerReviewKind kind) => kind switch
    {
        SpeakerReviewKind.Manual => "人工确认",
        SpeakerReviewKind.Voice => "声纹匹配",
        SpeakerReviewKind.Inherited => "同组继承",
        SpeakerReviewKind.Page => "页面标注",
        SpeakerReviewKind.Candidate => "候选待核对",
        SpeakerReviewKind.Conflict => "识别依据冲突",
        _ => "未确定姓名"
    };

    private static object? SpeakerReport(TranscriptDocument doc)
    {
        if (doc.SpeakerReview is not { } report) return null;
        var counts = doc.Utterances.CountBy(report.Kind).ToDictionary();
        SpeakerReviewKind[] order = [SpeakerReviewKind.Conflict, SpeakerReviewKind.Candidate, SpeakerReviewKind.Unknown,
            SpeakerReviewKind.Manual, SpeakerReviewKind.Voice, SpeakerReviewKind.Inherited, SpeakerReviewKind.Page];
        return new
        {
            report.Evidence, report.Detail,
            groups = order.Where(counts.ContainsKey).Select(kind =>
                new { key = kind.ToString(), label = SpeakerGroupName(kind), count = counts[kind] }).ToArray()
        };
    }

    private void FilterSpeakerReview(TranscriptDocument doc, string? key)
    {
        if (doc.SpeakerReview is not { } report || !Enum.TryParse<SpeakerReviewKind>(key, out var kind) || !Enum.IsDefined(kind))
            throw new InvalidOperationException("请重新打开识别情况。");
        var ids = doc.Utterances.Where(l => report.Kind(l) == kind).Select(l => l.Id).ToArray();
        if (ShowParticipantLines(doc.Recording.Id, SpeakerGroupName(kind), ids, kind) == null)
            throw new InvalidOperationException("当前分类已无可核对的发言。");
    }

    internal Guid? ShowParticipantLines(Guid recordingId, string label, IReadOnlyList<Guid> ids, SpeakerReviewKind? kind = null)
    {
        if (_document is not { } document || document.Recording.Id != recordingId || ids.Count == 0) return null;

        var requested = ids.ToHashSet();
        if (document.Utterances.FirstOrDefault(line => requested.Contains(line.Id)) is not { } first) return null;
        CaptureDraft();
        if (_reviewingMicrophone)
        {
            LeaveMicrophoneReview();
            UpdateSpeechOptions(document);
        }
        _participantFilter = (recordingId, label, requested, kind);
        PushReviewFilter();
        RefreshNames();
        return first.Id;
    }

    internal void SelectParticipantLine(Guid recordingId, Guid id)
    {
        if (_participantFilter is { } filter && filter.RecordingId == recordingId && filter.LineIds.Contains(id))
            SelectUtterance(id);
    }

    internal void ClearParticipantLines()
    {
        if (_participantFilter is null) return;

        CaptureDraft();
        _participantFilter = null;
        RefreshNames();
    }

    private List<UtteranceRow> FilterParticipantRows(TranscriptDocument document, List<UtteranceRow> rows)
    {
        if (_participantFilter is not { } filter || filter.RecordingId != document.Recording.Id || _reviewingMicrophone)
        {
            _participantFilter = null;
            ParticipantFilterBanner.Visibility = Visibility.Collapsed;
            ParticipantFilterLabel.Text = string.Empty;
            return rows;
        }

        // A confirmation or undo can move the sentence to a different group during review.
        if (filter.Kind is { } kind && document.SpeakerReview is { } report)
        {
            filter.LineIds = document.Utterances.Where(l => report.Kind(l) == kind).Select(l => l.Id).ToHashSet();
            _participantFilter = filter;
        }
        var matches = rows.Where(row => filter.LineIds.Contains(row.Model.Id)).ToList();
        ParticipantFilterLabel.Text = $"{filter.Label} · {matches.Count} 句";
        ParticipantFilterBanner.Visibility = Visibility.Visible;
        if (matches.Count == 0) EmptyTranscript.Text = "本组已无可查看的发言。可显示全部转写。";
        return matches;
    }

    private void ShowAllParticipantLines_Click(object sender, RoutedEventArgs e) => ClearParticipantLines();
}
