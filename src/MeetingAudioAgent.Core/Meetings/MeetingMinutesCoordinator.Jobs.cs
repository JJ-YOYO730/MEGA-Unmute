using System.Collections.Concurrent;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Core.Meetings;

public sealed partial class MeetingMinutesCoordinator
{
    private readonly ConcurrentDictionary<(Guid Meeting, string Config), TextWorkloadSample> workloads = new();

    private int RunnerWidth => generator is MinutesGenerator && settings.TextConcurrency >= AppSettings.DefaultTextConcurrency
        ? AppSettings.MaxTextConcurrency : settings.TextConcurrency;

    private DateTimeOffset? EstimatedCaptureEnd(StoredMeeting meeting, RecordingTranscriptSnapshot raw)
    {
        if (!raw.Recording.AutoEligible) return null;
        var ended = meeting.EndUtc ?? raw.Sources.Select(source => (DateTimeOffset?)source.LastWriteUtc).Max();
        var now = clock.GetUtcNow();
        return ended is { } value && value <= now && now - value <= TimeSpan.FromHours(6) ? value : null;
    }

    private void TrackWorkload(MinutesJob job, MeetingTranscript source, MinutesGenerator concrete)
    {
        var key = (source.MeetingId, job.ConfigurationVersion);
        if (job.RecordingEndedAtUtc is not null && !workloads.ContainsKey(key) && concrete.StartWorkload() is { } sample)
            workloads.TryAdd(key, sample);
    }

    private async Task CheckSourceAsync(MeetingTranscript source, CancellationToken ct)
    {
        if (engine.GetRecordingVisibility(source.MeetingId) != RecordingVisibility.Library
            || source.SpeakerExclusionVersion != await engine.GetSpeakerExclusionVersionAsync(source.MeetingId, ct))
            throw new ObsoleteMeetingSourceException();
    }

    private DurableGenerationCheckpoint CreateCheckpoint(MinutesJob job, MeetingTranscript? source, Func<CancellationToken, Task>? beforeRequest = null)
    {
        Func<CancellationToken, Task>? guard = source is null ? beforeRequest : token => CheckSourceAsync(source, token);
        var context = new TextUsageContext(job.Id, job.Target) { BeforeSend = guard };
        return new(repository, job.Id, context, beforeRequest: guard);
    }
}
