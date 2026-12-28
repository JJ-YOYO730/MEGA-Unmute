using System.Text.Json;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Tests;

public sealed partial class DingTalkSpeakerAlignmentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_correction_vetoes_conflicting_page_name_in_review_read_export_minutes_and_learning(bool clustered)
    {
        await using var h = new MergedFixture();
        var (recording, chunk, first, second) = TwoTurns(MeetingPageProvider.WeCom, MeetingNameEvidence.None, MeetingNameEvidence.None);
        var samples = recording.Capture!.DingTalkSpeakerSamples!.Select(s => s with { ReliableName = s.Name != null }).ToArray();
        recording = recording with { Capture = recording.Capture with { DingTalkSpeakerSamples = samples } };
        var id = recording.Id;
        var corrected = Guid.NewGuid();
        h.Voice.Profiles = [new(Guid.NewGuid(), DisplayName, 1, null), new(corrected, "人工核对乙", 0, null)];
        first = first with { MeetingSpeakerKey = clustered ? "voice-1" : null };
        second = second with
        {
            ManualPersonId = corrected, IsLocked = true, IdentitySource = IdentitySource.Manual,
            MeetingSpeakerKey = first.MeetingSpeakerKey
        };
        h.Store.SaveRecording(recording);
        h.Store.SaveChunk(chunk);
        h.Store.SaveUtterances([first, second]);
        var original = JsonSerializer.Serialize(h.Store.GetUtterances(id));
        var review = await h.Engine.GetReviewTranscriptAsync(id);
        Assert.Equal(SpeakerReviewKind.Conflict, review.SpeakerReview!.Kind(review.Utterances.Single(l => l.Id == first.Id)));
        Assert.False(review.SpeakerReview.Matches.ContainsKey(first.Id));
        Assert.Null(review.Utterances.Single(l => l.Id == first.Id).MeetingPageSpeakerName);

        var read = await h.Engine.GetTranscriptAsync(id);
        var minutes = Assert.Single(await h.Engine.GetMeetingSourceSnapshotsAsync()).Recording;
        var json = Path.Combine(h.Directory.FullName, "transcript.json");
        var text = Path.Combine(h.Directory.FullName, "transcript.txt");
        await h.Engine.ExportAsync(id, ExportFormat.Json, json);
        await h.Engine.ExportAsync(id, ExportFormat.Txt, text);
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(json));
        var exported = saved.RootElement.GetProperty("Utterances").EnumerateArray().ToDictionary(l => l.GetProperty("Id").GetGuid());
        h.Engine.SetMeetingPageSpeakerLearningEnabled(true, true);
        await h.Engine.TryEnrollMeetingPageVoicesAsync(id, default);
        var byPath = new Dictionary<string, string?>
        {
            ["read"] = read.Utterances.Single(l => l.Id == first.Id).MeetingPageSpeakerName,
            ["minutes"] = minutes.Utterances.Single(l => l.Id == first.Id).MeetingPageSpeakerName,
            ["JSON"] = exported[first.Id].GetProperty("MeetingPageSpeakerName").GetString(),
            ["TXT"] = (await File.ReadAllTextAsync(text)).Contains(DisplayName, StringComparison.Ordinal) ? DisplayName : null,
            ["learning"] = h.Voice.Pairs.Count == 0 ? null : DisplayName
        };
        var leaked = byPath.Where(p => p.Value != null).Select(p => p.Key).ToArray();
        Assert.Empty(leaked);
        Assert.Equal(corrected, exported[second.Id].GetProperty("PersonId").GetGuid());
        Assert.Equal(JsonValueKind.Null, exported[first.Id].GetProperty("MeetingPageSuggestion").ValueKind);
        Assert.Equal(JsonValueKind.Null, exported[first.Id].GetProperty("PersonId").ValueKind);
        Assert.Contains("人工核对乙", await File.ReadAllTextAsync(text));
        Assert.All(new[] { review.Utterances, read.Utterances, minutes.Utterances }, lines =>
        {
            Assert.Equal(corrected, lines.Single(l => l.Id == second.Id).ManualPersonId);
            Assert.Null(lines.Single(l => l.Id == first.Id).PersonId);
        });
        Assert.Equal(original, JsonSerializer.Serialize(h.Store.GetUtterances(id)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_or_different_voice_owner_cannot_authorize_learning_from_page_name(bool exists)
    {
        await using var h = new MergedFixture();
        var (recording, chunk, a, b) = TwoTurns(MeetingPageProvider.WeCom, MeetingNameEvidence.None, MeetingNameEvidence.None);
        var samples = recording.Capture!.DingTalkSpeakerSamples!.Select(s => s with { ReliableName = s.Name != null }).ToArray();
        var person = Guid.NewGuid();
        if (exists) h.Voice.Profiles = [new(person, "另一个人", 1, null)];
        h.Store.SaveRecording(recording with { Capture = recording.Capture with { DingTalkSpeakerSamples = samples } });
        h.Store.SaveChunk(chunk);
        h.Store.SaveUtterances([a with { SuggestedPersonId = person }, b with { SuggestedPersonId = person }]);
        h.Engine.SetMeetingPageSpeakerLearningEnabled(true, true);
        await h.Engine.TryEnrollMeetingPageVoicesAsync(recording.Id, default);
        Assert.Empty(h.Voice.Pairs);
    }

    [Fact]
    public void Cross_chunk_veto_requires_the_same_meeting_group_and_original_source()
    {
        var (_, chunk) = Fixture();
        var next = chunk with { Id = Guid.NewGuid(), Index = 1 };
        var a = MakeLine(chunk, 500, 3100) with { MeetingSpeakerKey = "voice" };
        var bob = Guid.NewGuid();
        var b = MakeLine(next, 400, 1500, "another-asr-index") with { MeetingSpeakerKey = "voice", ManualPersonId = bob };
        var names = new Dictionary<Guid, string> { [bob] = "乙" };
        var proof = new Dictionary<Guid, MeetingPageSpeakerLabel> { [a.Id] = new("甲", MeetingPageProvider.WeCom, true) };
        Assert.Empty(MeetingPageConflicts.Screen(proof, [chunk, next], [a, b], names));
        Assert.Single(MeetingPageConflicts.Screen(proof, [chunk, next with { SourceRecordingId = Guid.NewGuid() }], [a, b], names));
        Assert.Single(MeetingPageConflicts.Screen(proof, [chunk, next], [a, b with { MeetingSpeakerKey = "other" }], names));
    }

    [Fact]
    public void A_blocked_witness_cannot_keep_the_remaining_OCR_sample_at_high_confidence()
    {
        var (_, chunk) = Fixture();
        var a = MakeLine(chunk, 500, 3100);
        var b = MakeLine(chunk, 3300, 4500, "other") with { VerifiedMicrophonePersonId = Guid.NewGuid() };
        var proof = new Dictionary<Guid, MeetingPageSpeakerLabel>
        {
            [a.Id] = new("甲", MeetingPageProvider.WeCom, false) { CorroboratingLineId = b.Id },
            [b.Id] = new("甲", MeetingPageProvider.WeCom, false) { CorroboratingLineId = a.Id }
        };
        var kept = Assert.Single(MeetingPageConflicts.Screen(proof, [chunk], [a, b], new Dictionary<Guid, string>()));
        Assert.Equal(a.Id, kept.Key);
        Assert.Null(kept.Value.CorroboratingLineId);
        Assert.NotEqual(MeetingNameConfidence.High, kept.Value.Confidence);
    }
}

public sealed partial class ConfirmedPersonAssignmentTests
{
    [Fact]
    public async Task Single_correction_changes_only_the_local_review_hint_and_undo_restores_it_without_learning()
    {
        await using var f = new Fixture(isVoiceWorkIdle: () => false);
        var before = Guid.NewGuid();
        var after = Guid.NewGuid();
        f.Voice.PersonIds.Add(before);
        f.Voice.PersonIds.Add(after);
        var chunk = f.AddChunk(0);
        var anchor = f.Line(chunk, 0, 0, 3300) with
        {
            MeetingSpeakerKey = "one", IsLocked = true, IdentitySource = IdentitySource.Manual, ManualPersonId = before
        };
        var next = f.Line(chunk, 1, 3600, 6500) with { MeetingSpeakerKey = "one" };
        var other = f.Line(chunk, 2, 8000, 11000) with { MeetingSpeakerKey = "other" };
        f.Store.SaveUtterances([anchor, next, other]);
        async Task AssertHint(Guid expected)
        {
            var shown = await f.Engine.GetReviewTranscriptAsync(f.RecordingId);
            var hint = Assert.Single(shown.SpeakerReview!.Matches);
            Assert.Equal(next.Id, hint.Key);
            Assert.Equal(expected, hint.Value.PersonId);
            Assert.All(shown.Utterances.Where(l => l.Id != anchor.Id), line => Assert.Null(line.PersonId));
            Assert.All(f.Store.GetUtterances(f.RecordingId).Where(l => l.Id != anchor.Id), line => Assert.Null(line.PersonId));
            Assert.Empty(f.Voice.Enrollments);
        }
        await AssertHint(before);
        var ids = new HashSet<Guid> { anchor.Id };
        var saved = await f.Engine.ConfirmTranscriptReviewAsync(f.RecordingId, ids, TranscriptAssignmentScope.SelectedLines,
            ids, after, true, new HashSet<Guid>());
        Assert.Equal(1, saved.AssignedCount);
        await AssertHint(after);
        Assert.Null(await f.Engine.UndoTranscriptReviewAsync(f.RecordingId, saved.UndoToken!.Value));
        await AssertHint(before);
    }

    [Theory]
    [InlineData("echo")]
    [InlineData("short")]
    [InlineData("timing")]
    [InlineData("no-time")]
    [InlineData("noise")]
    public async Task Review_can_fix_the_speaker_without_enrolling_an_unusable_sample(string problem)
    {
        await using var f = new Fixture(isVoiceWorkIdle: () => false);
        var person = Guid.NewGuid();
        f.Voice.PersonIds.Add(person);
        var line = f.Line(f.AddChunk(0), 0, 1000, 4500);
        line = problem switch
        {
            "echo" => line with { PossibleStereoEchoOfUtteranceId = Guid.NewGuid() },
            "short" => line with { EndMs = 3499, LocalEndMs = 3499 },
            "timing" => line with { TimingWarning = "时间待核对" },
            "no-time" => line with { StartMs = null },
            _ => line with { RecognitionWarning = "杂音" }
        };
        f.Store.SaveUtterances([line]);
        var ids = new HashSet<Guid> { line.Id };
        var saved = await f.Engine.ConfirmTranscriptReviewAsync(f.RecordingId, ids, TranscriptAssignmentScope.SelectedLines,
            ids, person, true, ids);
        var marked = Assert.Single(f.Store.GetUtterances(f.RecordingId));
        Assert.Equal(person, marked.ManualPersonId);
        Assert.Empty(f.Voice.Enrollments);
        Assert.True(marked.VoiceEnrollmentSuppressed);
        Assert.Equal(1, saved.SkippedLearningCount);
        Assert.Null(await f.Engine.UndoTranscriptReviewAsync(f.RecordingId, saved.UndoToken!.Value));
        Assert.False(Assert.Single(f.Store.GetUtterances(f.RecordingId)).VoiceEnrollmentSuppressed);
    }
}
