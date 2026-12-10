using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core;

/// <summary>One meeting in which an unnamed voice speaks. <see cref="UtteranceIds"/> are its unnamed, non-overlapping sentences.</summary>
public sealed record UnnamedVoiceAppearance(Guid RecordingId, string RecordingName, IReadOnlyList<Guid> UtteranceIds, long SpeechMs,
    Guid SampleUtteranceId, string SampleText);

/// <summary>A voice nobody has named yet that sounds the same in several meetings. Naming it names every appearance.</summary>
public sealed record UnnamedVoiceGroup(string Key, long SpeechMs, IReadOnlyList<UnnamedVoiceAppearance> Appearances)
{
    public int MeetingCount => Appearances.Count;
}

public sealed partial class AgentEngine
{
    /// <summary>Average similarity two meeting voices need before they count as one person.</summary>
    internal const float UnnamedVoiceThreshold = 0.70f;
    /// <summary>No member of a group may be less similar than this to any other member.</summary>
    internal const float UnnamedVoiceFloor = 0.55f;
    private const long UnnamedVoiceMinimumMs = 20_000;
    private const float SameAudioSimilarity = 0.995f;

    /// <summary>
    /// Groups voices that are still unnamed in two or more meetings. Uses only the cached speaker vectors, so it is cheap
    /// and changes nothing; a voice that already carries a name in a meeting is not offered from that meeting.
    /// </summary>
    public Task<IReadOnlyList<UnnamedVoiceGroup>> GetUnnamedVoiceGroupsAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        var voices = new List<MeetingVoice>();
        var seenContent = new HashSet<string>(StringComparer.Ordinal);
        foreach (var recording in store.GetLibraryRecordings())
        {
            ct.ThrowIfCancellationRequested();
            if (recording.CombinedRecordingId is not null
                || recording.ContentHash is { Length: > 0 } hash && !seenContent.Add(hash)) continue;
            voices.AddRange(UnnamedMeetingVoices(recording));
        }
        return (IReadOnlyList<UnnamedVoiceGroup>)GroupUnnamedVoices(voices, ct);
    }, ct);

    /// <summary>Names every appearance of a group. Sentences named since the group was read are left alone.</summary>
    public async Task<int> NameUnnamedVoiceGroupAsync(UnnamedVoiceGroup group, Guid personId, CancellationToken ct = default)
    {
        var named = 0;
        foreach (var appearance in group.Appearances)
        {
            ct.ThrowIfCancellationRequested();
            var wanted = appearance.UtteranceIds.ToHashSet();
            var still = store.GetUtterances(appearance.RecordingId)
                .Where(line => wanted.Contains(line.Id) && PersonIdentitySuggestions.IsUnnamed(line) && !line.IsOverlapping)
                .Select(line => line.Id).ToArray();
            if (still.Length == 0) continue;
            await ConfirmPersonAssignmentAsync(appearance.RecordingId, still, personId, isLocked: true, learnVoice: true, ct)
                .ConfigureAwait(false);
            named += still.Length;
        }
        return named;
    }

    internal sealed record MeetingVoice(Guid RecordingId, string RecordingName, string Key, float[] Vector,
        IReadOnlyList<Utterance> Lines, long SpeechMs);

    private IEnumerable<MeetingVoice> UnnamedMeetingVoices(Recording recording)
    {
        var (raw, exclusions) = store.ReadTranscriptSpeech(recording.Id);
        var visible = new TranscriptSpeechFilter(exclusions).Visible(raw).ToArray();
        if (visible.Length == 0) yield break;
        var vectors = (recording.SegmentRecordingIds ?? []).Append(recording.Id).Distinct()
            .SelectMany(store.GetSpeakerEmbeddings)
            .Where(entry => entry.Embedding is { Length: > 0 } && !entry.Speaker.Contains('/'))
            .GroupBy(entry => (entry.ChunkId, entry.Speaker)).ToDictionary(group => group.Key, group => group.First().Embedding!);
        foreach (var voice in visible.Where(line => !string.IsNullOrWhiteSpace(line.RawSpeakerId))
                     .GroupBy(line => line.MeetingSpeakerKey ?? TranscriptSpeechFilter.ChunkSpeakerKey(line), StringComparer.Ordinal))
        {
            if (voice.Key is null) continue;
            var spoken = voice.Where(line => !line.IsOverlapping && line.EndMs > line.StartMs).ToArray();
            var unnamed = spoken.Where(PersonIdentitySuggestions.IsUnnamed).ToArray();
            long Length(IEnumerable<Utterance> lines) => lines.Sum(line => line.EndMs!.Value - line.StartMs!.Value);
            var unnamedMs = Length(unnamed);
            // A voice that is mostly named already belongs to someone; the rest is the meeting's own business.
            if (unnamedMs < UnnamedVoiceMinimumMs || unnamedMs < Length(spoken) * 0.8) continue;
            var parts = voice.Select(line => (line.ChunkId, line.RawSpeakerId!)).Distinct()
                .Select(scope => vectors.GetValueOrDefault(scope)).OfType<float[]>().ToArray();
            if (parts.Length == 0 || parts.Any(part => part.Length != parts[0].Length)) continue;
            yield return new(recording.Id, recording.Name, voice.Key, Centroid(parts), unnamed, unnamedMs);
        }
    }

    /// <summary>
    /// Average-link grouping over meeting voices, strongest pairs first. Two voices from the same meeting are never joined,
    /// because the meeting already told them apart. Only groups that span two or more meetings are returned.
    /// </summary>
    internal static List<UnnamedVoiceGroup> GroupUnnamedVoices(IReadOnlyList<MeetingVoice> voices, CancellationToken ct = default)
    {
        var count = voices.Count;
        var similarity = new float[count, count];
        var pairs = new PriorityQueue<(int Left, int Right), float>();
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            for (var j = i + 1; j < count; j++)
            {
                if (voices[i].RecordingId == voices[j].RecordingId || voices[i].Vector.Length != voices[j].Vector.Length)
                {
                    similarity[i, j] = similarity[j, i] = float.NegativeInfinity;
                    continue;
                }
                var score = Dot(voices[i].Vector, voices[j].Vector);
                // Identical vectors mean the same audio imported twice, not the same person in another meeting.
                if (score >= SameAudioSimilarity) score = float.NegativeInfinity;
                similarity[i, j] = similarity[j, i] = score;
                if (score >= UnnamedVoiceThreshold) pairs.Enqueue((i, j), -score);
            }
        }
        var owner = Enumerable.Range(0, count).ToArray();
        var members = Enumerable.Range(0, count).Select(index => new List<int> { index }).ToArray();
        while (pairs.TryDequeue(out var pair, out _))
        {
            ct.ThrowIfCancellationRequested();
            int left = owner[pair.Left], right = owner[pair.Right];
            if (left == right) continue;
            double total = 0;
            var floor = float.PositiveInfinity;
            foreach (var a in members[left])
                foreach (var b in members[right])
                {
                    total += similarity[a, b];
                    floor = Math.Min(floor, similarity[a, b]);
                }
            if (floor < UnnamedVoiceFloor || total / (members[left].Count * members[right].Count) < UnnamedVoiceThreshold) continue;
            foreach (var moved in members[right]) owner[moved] = left;
            members[left].AddRange(members[right]);
            members[right].Clear();
        }

        return members.Where(group => group.Count >= 2)
            .Select(group => group.Select(index => voices[index]).OrderByDescending(voice => voice.SpeechMs).ToArray())
            .Select(group => new UnnamedVoiceGroup(
                string.Join('|', group.Select(voice => $"{voice.RecordingId:N}:{voice.Key}").Order(StringComparer.Ordinal).Take(3)),
                group.Sum(voice => voice.SpeechMs),
                group.Select(voice =>
                {
                    var sample = voice.Lines.OrderByDescending(line => line.EndMs - line.StartMs).ThenBy(line => line.Id).First();
                    return new UnnamedVoiceAppearance(voice.RecordingId, voice.RecordingName, voice.Lines.Select(line => line.Id).ToArray(),
                        voice.SpeechMs, sample.Id, sample.DisplayText);
                }).ToArray()))
            .OrderByDescending(group => group.SpeechMs).ThenBy(group => group.Key, StringComparer.Ordinal).ToList();
    }

    private static float[] Centroid(IReadOnlyList<float[]> vectors)
    {
        var mean = new double[vectors[0].Length];
        foreach (var vector in vectors)
        {
            var norm = Math.Sqrt(vector.Sum(value => (double)value * value));
            if (norm < 1e-12) continue;
            for (var i = 0; i < mean.Length; i++) mean[i] += vector[i] / norm;
        }
        var length = Math.Sqrt(mean.Sum(value => value * value));
        return mean.Select(value => (float)(length < 1e-12 ? 0 : value / length)).ToArray();
    }

    private static float Dot(float[] left, float[] right)
    {
        double sum = 0;
        for (var i = 0; i < left.Length; i++) sum += (double)left[i] * right[i];
        return (float)sum;
    }
}
