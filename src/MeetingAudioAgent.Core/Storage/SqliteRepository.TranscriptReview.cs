using System.Text.Json;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Storage;

// Only the most recent editor action lives in memory. Do not store a second copy of
// the transcript, voice audio or embedding vectors on disk to implement undo.
internal sealed class TranscriptReviewCommit(Guid recordingId, IReadOnlyList<Utterance> selected, IReadOnlySet<Guid> learn)
{
    public Guid Token { get; } = Guid.NewGuid();
    public Guid RecordingId { get; } = recordingId;
    public IReadOnlySet<Guid> Learn { get; } = learn;
    public IReadOnlyDictionary<Guid, Utterance> Before { get; } = selected.ToDictionary(line => line.Id);
    public Dictionary<Guid, (Utterance After, Guid AuditId, string? CorrectionAt)> Changes { get; } = [];
    public List<VoiceSampleInfo> Added { get; } = [];
    public HashSet<Guid> Learned { get; } = [];
    public bool PriorSamplesAffected { get; set; }

    public void Record(Utterance previous, Utterance next, Guid auditId, string? correctionAt)
    {
        var snapshot = Before[previous.Id];
        if (previous.MeetingSpeakerKey != snapshot.MeetingSpeakerKey || !SameIdentity(previous, snapshot)) throw Changed();
        Changes.Add(previous.Id, (next, auditId, correctionAt));
    }

    public void RecordEnrollment(IReadOnlyList<VoiceSampleComponent> components, VoiceRegistration registration)
    {
        var sample = registration.Sample;
        if (registration.Added && !sample.IsPaused) Added.Add(sample);
        var activeRanges = sample.IsPaused ? registration.ReusedRanges : registration.ReusedRanges.Concat(sample.Ranges).ToArray();
        foreach (var part in components)
            if (Learn.Contains(part.UtteranceId) && activeRanges.Any(range => part.StartMs < range.EndMs && range.StartMs < part.EndMs))
                Learned.Add(part.UtteranceId);
    }

    internal static InvalidOperationException Changed() =>
        AgentEngine.PersonAssignmentValidationError("发言或人物归属已变化，请刷新原文后重新核对。");

    // Restore only the fields changed by ApplyPersonAssignment. In particular, text edits,
    // microphone filtering and later speaker group calculations are independent of identity.
    internal static Utterance WithIdentity(Utterance current, Utterance prior) => current with
    {
        VoiceEnrollmentSuppressed = prior.VoiceEnrollmentSuppressed,
        VoiceEnrollmentStartMs = prior.VoiceEnrollmentStartMs,
        VoiceEnrollmentEndMs = prior.VoiceEnrollmentEndMs,
        VoiceConfirmationBasis = prior.VoiceConfirmationBasis,
        VoiceRecheckPending = prior.VoiceRecheckPending,
        PrincipalSpeakerRanges = prior.PrincipalSpeakerRanges,
        ManualPersonId = prior.ManualPersonId,
        GroupInheritedPersonId = prior.GroupInheritedPersonId,
        SuggestedPersonId = prior.SuggestedPersonId,
        AdvisoryPersonId = prior.AdvisoryPersonId,
        VoiceAdvisedAtUnixMs = prior.VoiceAdvisedAtUnixMs,
        ExplicitlyClearedIdentity = prior.ExplicitlyClearedIdentity,
        VerifiedMicrophonePersonId = prior.VerifiedMicrophonePersonId,
        MicrophoneSelfScore = prior.MicrophoneSelfScore,
        IdentitySource = prior.IdentitySource,
        IsLocked = prior.IsLocked
    };

    internal static bool SameIdentity(Utterance current, Utterance expected) =>
        current.RecordingId == expected.RecordingId && current.ChunkId == expected.ChunkId &&
        current.Index == expected.Index && current.OriginalText == expected.OriginalText && current.VoiceEvidence == expected.VoiceEvidence &&
        current.StartMs == expected.StartMs && current.EndMs == expected.EndMs &&
        current.LocalStartMs == expected.LocalStartMs && current.LocalEndMs == expected.LocalEndMs &&
        current.RawSpeakerId == expected.RawSpeakerId && current.IsOverlapping == expected.IsOverlapping &&
        current.TimingWarning == expected.TimingWarning && current.RecognitionWarning == expected.RecognitionWarning &&
        (current.PrincipalSpeakerRanges ?? []).SequenceEqual(expected.PrincipalSpeakerRanges ?? []) &&
        (current.RejectedVoicePersonIds ?? []).SequenceEqual(expected.RejectedVoicePersonIds ?? []) &&
        WithIdentity(current, expected) with { PrincipalSpeakerRanges = current.PrincipalSpeakerRanges } == current;
}

public sealed partial class SqliteRepository
{
    internal void UndoTranscriptReview(TranscriptReviewCommit action)
    {
        var ids = action.Changes.Keys.ToHashSet();
        bool checkedRevisions = false;
        MutateUtterances(ids, current =>
        {
            if (!TranscriptReviewCommit.SameIdentity(current, action.Changes[current.Id].After))
                throw TranscriptReviewCommit.Changed();
            return TranscriptReviewCommit.WithIdentity(current, action.Before[current.Id]);
        }, (db, tx, previous, next) =>
        {
            if (!checkedRevisions)
            {
                // BEGIN IMMEDIATE covers this guard and the complete batch, including audit rows.
                // Even a later assignment of the very same person supersedes the old undo token.
                using var check = db.CreateCommand();
                check.Transaction = tx;
                check.CommandText = """
                    SELECT id FROM identity_changes
                    WHERE rowid IN (SELECT max(rowid) FROM identity_changes
                         WHERE utterance_id IN (SELECT value FROM json_each($ids)) GROUP BY utterance_id)
                    """;
                check.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
                var revisions = new HashSet<Guid>();
                using var reader = check.ExecuteReader();
                while (reader.Read()) revisions.Add(Guid.Parse(reader.GetString(0)));
                if (!revisions.SetEquals(action.Changes.Values.Select(change => change.AuditId)))
                    throw TranscriptReviewCommit.Changed();
                checkedRevisions = true;
            }
            // Only retract evidence that this action actually inserted, not prior deduplicated evidence.
            if (action.Changes[previous.Id].CorrectionAt is { } at)
            {
                using var correction = db.CreateCommand();
                correction.Transaction = tx;
                correction.CommandText = "DELETE FROM voice_corrections WHERE utterance_id=$line AND corrected_at=$at";
                correction.Parameters.AddWithValue("$line", previous.Id.ToString());
                correction.Parameters.AddWithValue("$at", at);
                correction.ExecuteNonQuery();
            }
            InsertIdentityChange(db, tx, previous, next, "撤销人工归属");
        }, refreshGroupNames: true, requireAll: true);
    }
}
