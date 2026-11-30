namespace MeetingAudioAgent.Core.Domain;

/// <summary>The local file and clock times supplied after the recorder closes its writer.</summary>
public sealed record CapturedAudio(Guid Id, string FilePath, string ArchiveRoot, string Title,
    DateTimeOffset StartedAt, DateTimeOffset EndedAt, TimeSpan Duration, bool Interrupted = false);

public sealed record CaptureMetadata(string ArchiveRoot, string Title, DateTimeOffset StartedAt, DateTimeOffset EndedAt,
    bool Interrupted)
{
    public string ResultsDirectory => Path.Combine(ArchiveRoot, "转写与纪要");
}
