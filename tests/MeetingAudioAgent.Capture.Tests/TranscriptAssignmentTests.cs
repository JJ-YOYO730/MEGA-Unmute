using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Domain;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class TranscriptAssignmentTests
{
    private static readonly Utterance Line = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0,
        "test", null, null, 100, 600, 100, 600);

    [Fact]
    public void Person_and_raw_speaker_are_required_for_group_scope()
    {
        Assert.NotNull(TranscriptAssignment.Validate(Line, false, false, true, "", "", out _));
        Assert.NotNull(TranscriptAssignment.Validate(Line, true, true, true, "", "", out _));
        Assert.Null(TranscriptAssignment.Validate(Line, true, false, true, "", "", out _));
        Assert.Null(TranscriptAssignment.Validate(Line with { RawSpeakerId = "1" }, true, true, false, "", "", out _));
    }

    [Theory]
    [InlineData(false, "10", "50")]
    [InlineData(true, "", "50")]
    [InlineData(true, "-1", "50")]
    [InlineData(true, "50", "50")]
    [InlineData(true, "10", "501")]
    public void Overlap_clip_requires_one_target_and_valid_bounds(bool single, string start, string end)
    {
        var overlap = Line with { IsOverlapping = true };
        Assert.NotNull(TranscriptAssignment.Validate(overlap, true, false, single, start, end, out var clip));
        Assert.Null(clip);
    }

    [Fact]
    public void Valid_overlap_clip_uses_chunk_local_offsets()
    {
        var overlap = Line with { IsOverlapping = true };
        Assert.Null(TranscriptAssignment.Validate(overlap, true, false, true, "10", "500", out var clip));
        Assert.Equal(110L, clip!.StartMs);
        Assert.Equal(600L, clip.EndMs);
        Assert.NotNull(TranscriptAssignment.Validate(overlap with { TimingWarning = "test" }, true, false, true, "10", "500", out _));
    }

    [Fact]
    public void Suggestion_is_cleared_when_scope_person_or_selection_changes()
    {
        var person = Guid.NewGuid();
        var suggestion = (Line.RecordingId, Line.Id, person);
        Assert.Equal(suggestion, TranscriptAssignment.RetainSuggestion(suggestion, Line, person, 0, 1));
        var cleared = TranscriptAssignment.RetainSuggestion(suggestion, Line, person, 1, 1);
        Assert.Null(cleared);
        Assert.Null(TranscriptAssignment.RetainSuggestion(cleared, Line, person, 0, 1));
        Assert.Null(TranscriptAssignment.RetainSuggestion(suggestion, Line, person, 0, 2));
        Assert.Null(TranscriptAssignment.RetainSuggestion(suggestion, Line, Guid.NewGuid(), 0, 1));
        Assert.Null(TranscriptAssignment.RetainSuggestion(suggestion, Line with { Id = Guid.NewGuid() }, person, 0, 1));
    }
}
