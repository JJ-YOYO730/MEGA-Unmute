using System.Windows;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Views;

public partial class RecordingDetailView
{
    private (Guid RecordingId, string Label, HashSet<Guid> LineIds)? _participantFilter;

    internal Guid? ShowParticipantLines(Guid recordingId, string label, IReadOnlyList<Guid> ids)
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
        _participantFilter = (recordingId, label, requested);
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

        var matches = rows.Where(row => filter.LineIds.Contains(row.Model.Id)).ToList();
        ParticipantFilterLabel.Text = $"{filter.Label} · {matches.Count} 句";
        ParticipantFilterBanner.Visibility = Visibility.Visible;
        if (matches.Count == 0) EmptyTranscript.Text = "本组已无可查看的发言。可显示全部转写。";
        return matches;
    }

    private void ShowAllParticipantLines_Click(object sender, RoutedEventArgs e) => ClearParticipantLines();
}
