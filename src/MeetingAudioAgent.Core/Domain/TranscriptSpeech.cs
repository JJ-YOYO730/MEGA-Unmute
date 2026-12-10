using System.Security.Cryptography;
using System.Text.Json;

namespace MeetingAudioAgent.Core.Domain;

public sealed record TranscriptSpeaker(string Key, string Name, int UtteranceCount, bool IsExcluded);
public readonly record struct AudioSkipRange(long StartMs, long EndMs);
public sealed record TranscriptPlaybackTrack(string Path, long TimelineOffsetMs, long? DurationMs)
{
    public bool CenterCaptureChannels { get; init; }
    public string? ComputerChannelPath { get; init; }
    public long MediaOffsetMs { get; init; }
}

internal sealed record SpeakerExclusion(Guid RecordingId, string Key, string Name, IReadOnlyList<Guid> UtteranceIds)
{
    internal const string MeetingNoisePrefix = "noise:";
    internal static bool IsMeetingNoiseKey(string key) => key.StartsWith(MeetingNoisePrefix, StringComparison.Ordinal);
    internal bool IsMeetingNoise => IsMeetingNoiseKey(Key);
}

internal sealed class TranscriptSpeechFilter(IReadOnlyList<SpeakerExclusion> exclusions)
{
    private readonly HashSet<string> keys = exclusions.Where(exclusion => !exclusion.IsMeetingNoise)
        .Select(exclusion => exclusion.Key).ToHashSet(StringComparer.Ordinal);
    private readonly HashSet<Guid> utteranceIds = exclusions.SelectMany(exclusion => exclusion.UtteranceIds).ToHashSet();

    public static string? Key(Utterance line) => line.PersonId is { } person ? "person:" + person.ToString("N")
        : line.MeetingSpeakerKey ?? ChunkSpeakerKey(line);

    public static string? ChunkSpeakerKey(Utterance line) => !string.IsNullOrWhiteSpace(line.RawSpeakerId)
        ? $"chunk:{line.ChunkId:N}:{line.RawSpeakerId}" : null;

    public static bool HasKey(Utterance line, string key) => Key(line) == key || ChunkSpeakerKey(line) == key;

    private bool IsExcluded(Utterance line) => utteranceIds.Contains(line.Id) || Key(line) is { } key && keys.Contains(key)
        || ChunkSpeakerKey(line) is { } local && keys.Contains(local);

    public IReadOnlyList<Utterance> Visible(IReadOnlyList<Utterance> lines) => exclusions.Count == 0
        ? lines : lines.Where(line => !IsExcluded(line)).ToArray();

    public string? Version => exclusions.Count == 0 ? null : Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        exclusions.OrderBy(exclusion => exclusion.Key, StringComparer.Ordinal)
            .Select(exclusion => new { exclusion.Key, Ids = exclusion.UtteranceIds.Order() }))));

    public static string SpeakerName(Utterance line, int chunkIndex, IReadOnlyDictionary<Guid, string> names) =>
        line.PersonId is { } person && names.TryGetValue(person, out var name) ? name
        : line.MeetingSpeakerNumber is { } speaker ? $"说话人 {speaker}"
        : $"片段 {chunkIndex + 1} · 说话人 {line.RawSpeakerId ?? "未知"}";

    public IReadOnlyList<TranscriptSpeaker> Speakers(IReadOnlyList<Utterance> raw, IReadOnlyList<Chunk> chunks,
        IReadOnlyDictionary<Guid, string> names)
    {
        var ordinal = chunks.ToDictionary(chunk => chunk.Id, chunk => chunk.Index);
        string Name(Utterance line) => SpeakerName(line, ordinal.GetValueOrDefault(line.ChunkId), names);
        var included = raw.Where(line => !IsExcluded(line)).GroupBy(Key)
            .Where(group => group.Key is not null)
            .Select(group => new TranscriptSpeaker(group.Key!, Name(group.First()), group.Count(), IsExcluded: false));
        var removed = exclusions.Select(exclusion =>
        {
            var ids = exclusion.UtteranceIds.ToHashSet();
            var matches = raw.Where(line => ids.Contains(line.Id) || !exclusion.IsMeetingNoise && HasKey(line, exclusion.Key)).ToArray();
            var named = exclusion.IsMeetingNoise ? null : matches.FirstOrDefault(line => HasKey(line, exclusion.Key));
            return new TranscriptSpeaker(exclusion.Key, named is null ? exclusion.Name : Name(named), matches.Length, IsExcluded: true);
        });
        return included.Concat(removed).OrderBy(speaker => speaker.IsExcluded).ThenBy(speaker => speaker.Name).ToArray();
    }

    public IReadOnlyList<AudioSkipRange> Skippable(IReadOnlyList<Utterance> lines, IReadOnlyList<Chunk> chunks)
    {
        if (exclusions.Count == 0) return [];
        var byId = chunks.ToDictionary(chunk => chunk.Id);
        var removed = new List<AudioSkipRange>();
        var protectedRanges = new List<AudioSkipRange>();
        foreach (var line in lines)
        {
            if (!byId.TryGetValue(line.ChunkId, out var chunk)) continue;
            var reliable = line.TimingWarning is null && line.StartMs is { } start && line.EndMs is { } end
                && start >= chunk.StartMs && end > start && end <= chunk.StartMs + chunk.DurationMs;
            if (IsExcluded(line) && !line.IsOverlapping)
            {
                if (reliable) removed.Add(new(line.StartMs!.Value, line.EndMs!.Value));
            }
            else
            {
                // An overlapping or untimed utterance may contain speech we cannot safely skip.
                protectedRanges.Add(reliable ? new(line.StartMs!.Value, line.EndMs!.Value)
                    : new(chunk.StartMs, chunk.StartMs + chunk.DurationMs));
            }
        }

        var protectedSpeech = Merge(protectedRanges);
        var skippable = new List<AudioSkipRange>();
        var protectedIndex = 0;
        foreach (var range in Merge(removed))
        {
            var position = range.StartMs;
            while (protectedIndex < protectedSpeech.Count)
            {
                var keep = protectedSpeech[protectedIndex];
                if (keep.StartMs >= range.EndMs) break;
                if (keep.EndMs > position)
                {
                    if (position < keep.StartMs) skippable.Add(new(position, keep.StartMs));
                    position = keep.EndMs;
                }
                if (position >= range.EndMs) break;
                protectedIndex++;
            }
            if (position < range.EndMs) skippable.Add(new(position, range.EndMs));
        }
        return skippable;
    }

    private static IReadOnlyList<AudioSkipRange> Merge(IEnumerable<AudioSkipRange> ranges)
    {
        var merged = new List<AudioSkipRange>();
        foreach (var range in ranges.OrderBy(item => item.StartMs))
        {
            if (merged.Count == 0 || merged[^1].EndMs < range.StartMs) merged.Add(range);
            else merged[^1] = merged[^1] with { EndMs = Math.Max(merged[^1].EndMs, range.EndMs) };
        }
        return merged;
    }
}
