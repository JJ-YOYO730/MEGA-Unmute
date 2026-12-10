using System.Text.Json;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Contracts;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private sealed record SpeakerReviewState(IReadOnlyList<SpeakerReviewCard> Cards, SpeakerReviewPerson[] People);
    private sealed record SpeakerReviewPerson(Guid Id, string Name);
    private SpeakerReviewState? _minutesSpeakerReview;
    private long _speakerReviewRevision;
    private Guid? _speakerReviewPreview;

    private async Task LoadSpeakerReviewAsync(Guid meeting, long revision)
    {
        if (_services.IsReviewOnly) return;
        try
        {
            var cards = await Task.Run(() => _services.Engine.GetSpeakerReviewCards(meeting, includeAll: true));
            var people = cards.Count == 0 ? [] : (await _services.Voice.GetPersonsAsync())
                .OrderBy(person => person.Name, StringComparer.CurrentCulture).Select(person => new SpeakerReviewPerson(person.Id, person.Name)).ToArray();
            if (revision != _minutesRevision || _minutesLoading || Minutes.MeetingId != meeting) return;
            _minutesSpeakerReview = new(cards, people);
            _minutesWeb?.PresentSpeakerReview(MinutesRevision, _minutesSpeakerReview);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLog.Write("SpeakerReview", error);
        }
    }

    private SpeakerReviewCard? ReadSpeakerReviewCard(JsonElement args) =>
        _services.IsReviewOnly || !args.TryGetProperty("lineId", out var line) || line.ValueKind != JsonValueKind.String
            || !line.TryGetGuid(out var id) ? null : _minutesSpeakerReview?.Cards.FirstOrDefault(card => card.UtteranceId == id);

    private async Task PlaySpeakerReviewAsync(Guid meeting, SpeakerReviewCard card)
    {
        ClearMinutesEvidence();
        var request = _minutesEvidenceRevision;
        _speakerReviewPreview = card.UtteranceId;
        _minutesWeb?.SpeakerReviewPlayback(card.UtteranceId, "opening", null);
        try
        {
            var engine = _services.Engine;
            var document = await Task.Run(() => engine.GetTranscriptAsync(meeting));
            var line = document.Utterances.FirstOrDefault(line => line.Id == card.UtteranceId && PersonIdentitySuggestions.IsUnnamed(line));
            if (line is null || document.Recording.AudioRetiredAtUtc.HasValue)
                throw new InvalidOperationException("试听片段已变更，请重新打开认人卡。");
            var tracks = await AudioPreviewPlayer.ExcerptTracksAsync(engine, document, line, isolatedChannel: true);
            if (request != _minutesEvidenceRevision || !MinutesWebHost.IsVisible) return;
            _minutesPlayer.SpeedRatio = 1;
            _minutesPlayer.Play(tracks, engine.DecodePlaybackFileAsync, document.AudioSkips, card.StartMs, card.EndMs);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            if (request == _minutesEvidenceRevision && MinutesWebHost.IsVisible)
                _minutesWeb?.SpeakerReviewPlayback(card.UtteranceId, "failed", error.Message);
        }
    }

    private async Task<PersonAssignmentResult> ConfirmSpeakerReviewAsync(Guid meeting, SpeakerReviewCard card, JsonElement args)
    {
        var person = args.TryGetProperty("personId", out var property) && property.ValueKind == JsonValueKind.String
            && property.TryGetGuid(out var id) ? id : (Guid?)null;
        var name = args.TryGetProperty("newName", out var typed) && typed.ValueKind == JsonValueKind.String
            ? typed.GetString() : null;
        if (_speakerReviewPreview.HasValue) ClearMinutesEvidence();
        var result = await _services.Engine.ConfirmSpeakerReviewAsync(meeting, card.UtteranceId, person, name);
        if (Minutes.MeetingId == meeting && MinutesWebHost.IsVisible)
            await LoadSpeakerReviewAsync(meeting, _minutesRevision);
        return result;
    }

    private async Task<int> MarkSpeakerReviewNoiseAsync(Guid meeting, SpeakerReviewCard card)
    {
        if (_speakerReviewPreview.HasValue) ClearMinutesEvidence();
        var marked = await _services.Engine.MarkSpeakerReviewNoiseAsync(meeting, card.UtteranceId, card.NoiseScopeToken);
        if (Minutes.MeetingId == meeting && MinutesWebHost.IsVisible)
            await LoadSpeakerReviewAsync(meeting, _minutesRevision);
        return marked;
    }

    private void ClearSpeakerReviewPreview()
    {
        if (_speakerReviewPreview is not { } id) return;
        _speakerReviewPreview = null;
        if (MinutesWebHost.IsVisible) _minutesWeb?.SpeakerReviewPlayback(id, "stopped", null);
    }
}
