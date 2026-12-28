using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Voice;

public sealed partial class LocalVoiceService
{
    private const int MinimumAutomaticMeetingVoiceMs = DingTalkSpeakerAlignment.MinimumPageVoiceDurationMs;
    private const int MaximumAutomaticSamples = 3;
    // Simulation is process-local. Never expose these vectors to Match or to the backup writer.
    private readonly List<(string Name, VoiceVector Vector)> previewSamples = [];
    private readonly List<MeetingLearningEvent> learningEvents = [];
    private readonly Dictionary<Guid, (string Name, Guid Recording)> previewConflicts = [];

    public Task<IReadOnlyList<MeetingLearningEvent>> LearningEventsAsync(CancellationToken ct = default) =>
        Run<IReadOnlyList<MeetingLearningEvent>>(() => learningEvents.AsEnumerable().Reverse().ToArray(), ct);

    public Task PauseLearningAsync(Guid personId, bool paused, CancellationToken ct = default) => Run(() =>
    {
        repository.PauseLearning(personId, paused);
        previewSamples.RemoveAll(s => s.Vector.PersonId == personId);
        previewConflicts.Remove(personId);
    }, ct);

    private static bool ValidSource(VoiceEnrollmentRequest request) =>
        !request.UserConfirmed && request.PersonId == Guid.Empty && request.FromAssignment &&
        request.RecordingId != Guid.Empty && request.ExpectedSourceSha256 is { Length: 64 } &&
        request.Components is [var part] && !part.FromOverlappingLine && part.SourceRecordingId == request.RecordingId &&
        part.ChunkOffsetMs >= 0 && request.Ranges is [var range] && !range.IsOverlapping &&
        range.StartMs == part.StartMs && range.EndMs == part.EndMs && part.StartMs >= part.OriginalStartMs &&
        part.EndMs <= part.OriginalEndMs && part.EndMs - part.StartMs >= MinimumAutomaticMeetingVoiceMs;

    private static bool IndependentTurns(VoiceEnrollmentRequest first, VoiceEnrollmentRequest second)
    {
        if (!ValidSource(second) || first.RecordingId != second.RecordingId) return false;
        var a = first.Components[0];
        var b = second.Components[0];
        if (a.UtteranceId == b.UtteranceId || a.ConfirmationBasis != b.ConfirmationBasis || a.Channel != b.Channel) return false;
        if ((first.ChunkId == second.ChunkId || string.Equals(first.ExpectedSourceSha256, second.ExpectedSourceSha256,
                StringComparison.OrdinalIgnoreCase)) && Overlaps(first.Ranges[0], second.Ranges[0])) return false;
        return checked(a.ChunkOffsetMs + a.EndMs <= b.ChunkOffsetMs + b.StartMs ||
            b.ChunkOffsetMs + b.EndMs <= a.ChunkOffsetMs + a.StartMs);
    }

    private sealed record Turn(SelectedVoice Audio, float[] Vector, string Hash, string ClipHash);

    private Turn? ReadTurn(VoiceEnrollmentRequest request, CancellationToken ct, out string reason)
    {
        using var stream = new FileStream(request.WavPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (!hash.Equals(request.ExpectedSourceSha256, StringComparison.OrdinalIgnoreCase))
        {
            reason = "的音频与转写时不一致";
            return null;
        }
        if (repository.SamplesFromSource(hash).Any(sample => sample.Ranges.Any(prior => Overlaps(prior, request.Ranges[0]))))
        {
            reason = "与已登记的声音样本区间重叠，不能重复使用";
            return null;
        }
        var pcm = VoiceQuality.ReadWave(request.WavPath);
        SelectedVoice selected;
        try { selected = VoiceQuality.Select(pcm, request.Ranges, MinimumAutomaticMeetingVoiceMs); }
        catch (VoiceQualityException)
        {
            reason = "未通过音频片段检查，请核对时间范围和录音质量";
            return null;
        }
        if (selected.EffectiveVoiceMs < MinimumAutomaticMeetingVoiceMs)
        {
            reason = Insufficient("有效人声共", selected.EffectiveVoiceMs);
            return null;
        }
        long longest = 0;
        foreach (var range in selected.UsedRanges)
        {
            longest = Math.Max(longest, LocalRecordingSpeechDetector.MeasureContinuousSpeech(pcm, range, ct));
            if (longest >= MinimumAutomaticMeetingVoiceMs) break;
        }
        if (longest < MinimumAutomaticMeetingVoiceMs)
        {
            reason = Insufficient("最长连续人声为", longest);
            return null;
        }
        ct.ThrowIfCancellationRequested();
        reason = "";
        var vector = VoiceMatcher.Normalize(extractor!.Extract(selected.Samples));
        return new(selected, vector, hash,
            Convert.ToHexStringLower(SHA256.HashData(MemoryMarshal.AsBytes(selected.Pcm.AsSpan()))));

        static string Insufficient(string metric, long measuredMs) => FormattableString.Invariant(
            $"的{metric} {measuredMs / 1000d:0.###} 秒，至少需要 {MinimumAutomaticMeetingVoiceMs / 1000d:0.###} 秒");
    }

    public Task<bool> EvaluateMeetingPageAsync(MeetingLearningRequest input, CancellationToken ct) =>
        Run(() => Evaluate(input, ct), ct);

    private bool Evaluate(MeetingLearningRequest input, CancellationToken ct)
    {
        var request = input.Primary;
        var name = input.Name.Trim().Normalize(NormalizationForm.FormKC);
        if (name.Length is 0 or > 96 || name.Any(char.IsControl) || !ValidSource(request) || input.Ended <= input.Started)
            return false;
        var basis = request.Components[0].ConfirmationBasis;
        var ocr = basis.EndsWith(DingTalkSpeakerAlignment.CorroboratedOcrSuffix, StringComparison.Ordinal);
        var platform = (ocr ? basis[..^DingTalkSpeakerAlignment.CorroboratedOcrSuffix.Length] : basis) switch
        {
            "meeting-page:WeCom" => "企业微信",
            "meeting-page:DingTalk" => "钉钉",
            "meeting-page:Feishu" => "飞书",
            _ => ""
        };
        if (platform.Length == 0) return false;
        if (input.StillEnabled?.Invoke() == false) return false;
        var preview = !input.WriteEnabled;
        if (!preview)
        {
            previewSamples.Clear();
            previewConflicts.Clear();
        }
        var recording = request.RecordingId;
        float? pair = null, score = null, gap = null;
        bool Report(string result, bool accepted = false)
        {
            learningEvents.Add(new(DateTimeOffset.UtcNow, recording, name, platform, result, preview, pair, score, gap));
            if (learningEvents.Count > 200) learningEvents.RemoveAt(0);
            return accepted && !preview;
        }
        if (input.Witness is not { } witness || !IndependentTurns(request, witness))
            return Report("缺少两段独立、连续至少 3 秒的发言");

        bool SameName(string text) => name.Equals(text.Trim().Normalize(NormalizationForm.FormKC), StringComparison.OrdinalIgnoreCase);
        var people = repository.Persons();
        var matches = people.Where(p => SameName(p.Name) || PersonAliases.Split(p.AliasText ?? "").Any(SameName)).ToArray();
        if (matches.Length > 1) return Report("姓名或别名对应多个人，已跳过");
        var existing = matches.SingleOrDefault();
        var trial = preview ? previewSamples : [];
        var simulated = trial.Where(p => SameName(p.Name)).Select(p => p.Vector.PersonId).Distinct().ToArray();
        if (simulated.Length > 1 || simulated.Any(id => existing != null && existing.Id != id))
            return Report("模拟记录与当前档案冲突");
        var target = existing?.Id ?? simulated.Cast<Guid?>().FirstOrDefault();
        if (existing?.PageLearningPaused == true) return Report("此人已暂停自动学习");
        if (preview && target is { } paused && previewConflicts.ContainsKey(paused))
            return Report("模拟因同名异声被阻止，请核对后重置此人的模拟记录");
        if (input.ExpectedPerson is { } expected && expected != target)
        {
            input.ReportConflict?.Invoke();
            return Report("页面姓名与本场人物归属冲突，需人工核对");
        }
        if (target != null && ocr) return Report("跨场验证与补样需要直接读取姓名");

        var shadowed = trial.Select(t => t.Vector.SampleId).ToHashSet();
        var all = repository.Vectors(includeCandidates: true).Where(v => !shadowed.Contains(v.SampleId))
            .Concat(trial.Select(t => t.Vector)).Where(v => v.ModelVersion == ModelManifest.Version &&
                v.PreprocessingVersion == PreprocessingVersion).ToArray();
        var own = all.Where(v => v.PersonId == target).ToArray();
        var roots = own.Where(v => v.AutomaticMeetingRecordingId == null).ToArray();
        if (roots.Length == 0) roots = own.Where(v => v.Learning is { IsSupplement: false }).ToArray();
        if (target != null && roots.Length == 0) return Report("没有可核验的参考样本，请先人工确认");
        var pending = roots.Length == 1 && roots[0].Candidate;
        if (roots.Any(v => v.Candidate) && !pending) return Report("存在多份待验证档案");
        if (own.Any(v => v.SourceRecordingId == recording || v.FromMeeting(recording) ||
            v.Learning is { } p && (Overlapping(p) || p.Verification is { } check && Overlapping(check))))
            return Report("同场会议不能重复学习或验证自己");
        bool Overlapping(MeetingLearningProof proof) => input.Started < proof.Ended && input.Ended > proof.Started;

        if (!Status(ct).Available) return Report("本地声纹模型不可用");
        if (ReadTurn(request, ct, out var reason) is not { } first)
            return Report("第 1 段（主样本）" + reason);
        if (ReadTurn(witness, ct, out reason) is not { } second)
            return Report("第 2 段（核验样本）" + reason);
        var hashes = new[] { first.Hash, second.Hash };
        var clips = new[] { first.ClipHash, second.ClipHash };
        bool Reused(MeetingLearningProof p) => p.SourceHashes.Intersect(hashes).Any() || p.ClipHashes.Intersect(clips).Any();
        if (first.ClipHash == second.ClipHash || all.Any(v => v.Learning is { } p && (p.ClipHashes.Intersect(clips).Any()
            || p.Verification?.ClipHashes.Intersect(clips).Any() == true)) ||
            own.Any(v => hashes.Contains(v.SourceHash) || v.Learning is { } p &&
                (Reused(p) || p.Verification is { } verification && Reused(verification))))
            return Report("相同音频不能重复验证");
        var threshold = Math.Max(.73f, settings.VoiceMatchThreshold);
        var margin = Math.Max(.10f, settings.VoiceMatchMargin);
        pair = VoiceMatcher.Cosine(first.Vector, second.Vector);
        if (pair < threshold) return Report("两段声音不够一致");

        // Both turns must independently beat the closest competing identity. A supplement
        // may veto an ambiguous match but it must never authorize the next addition.
        var competitors = all.Where(v => v.PersonId != target).GroupBy(v => v.PersonId)
            .Select(g => VoiceMatcher.Centroid(g.Select(v => v.Embedding).ToArray())).ToArray();
        var reference = roots.Length == 0 ? null : VoiceMatcher.Centroid(roots.Select(v => v.Embedding).ToArray());
        foreach (var turn in new[] { first, second })
        {
            var runner = competitors.Length == 0 ? (float?)null : competitors.Max(v => VoiceMatcher.Cosine(v, turn.Vector));
            if (reference is null)
            {
                if (runner >= Math.Min(settings.VoiceMatchThreshold, VoiceMatcher.AdvisoryThreshold))
                    return Report("声音接近其他档案，需核对姓名");
                continue;
            }
            var current = VoiceMatcher.Cosine(reference, turn.Vector);
            score = Math.Min(score ?? 1, current);
            if (runner.HasValue) gap = Math.Min(gap ?? 2, current - runner.Value);
        }
        ct.ThrowIfCancellationRequested();
        if (input.StillEnabled?.Invoke() == false) return false;
        if (target.HasValue && score < VoiceMatcher.AdvisoryThreshold)
        {
            if (preview) previewConflicts[target.Value] = (name, recording);
            else repository.PauseLearning(target.Value, true);
            input.ReportConflict?.Invoke();
            return Report(preview ? "同名声音冲突，模拟已阻止，请核对后重置此人的模拟记录" : "同名声音明显冲突，已暂停学习，请核对");
        }
        if (score < threshold || gap + 1e-7f < margin) return Report("参考相似度或与第二名的分差不足");
        var supplement = target.HasValue && !pending;
        if (supplement && own.Count(v => v.AutomaticMeetingRecordingId.HasValue) >= MaximumAutomaticSamples)
            return Report("自动样本已达 3 份上限");
        if (supplement && own.Any(v => VoiceMatcher.Cosine(VoiceMatcher.Normalize(v.Embedding), first.Vector) >= .98f))
            return Report("与已有样本过于相似，保留原样本");
        if (preview && previewSamples.Count >= 200) return Report("本次模拟已满，请在学习记录中重置模拟后继续");

        var proof = new MeetingLearningProof(platform + (ocr ? " · OCR 交叉核验" : " · 控件直读"),
            input.Started, input.Ended, hashes, clips, pair.Value, score, gap,
            supplement ? roots.Select(r => r.SampleId).ToArray() : [],
            supplement ? roots.SelectMany(r => new Guid?[] { r.SourceRecordingId, r.Learning?.VerifiedBy })
                .OfType<Guid>().Distinct().ToArray() : [], request.Components[0], witness.Components[0]);
        if (pending)
        {
            var seed = roots[0];
            var verified = seed.Learning! with { VerifiedBy = recording, Verification = proof };
            if (preview)
            {
                previewSamples.RemoveAll(s => s.Vector.SampleId == seed.SampleId);
                previewSamples.Add((name, seed with { Candidate = false, Learning = verified }));
            }
            else repository.VerifyCandidate(seed, verified);
            return Report("跨会议验证通过，启用首份样本", true);
        }

        var personId = target ?? Guid.NewGuid();
        var id = Guid.NewGuid();
        if (preview)
            previewSamples.Add((name, new(personId, ModelManifest.Version, PreprocessingVersion, first.Vector)
            {
                SampleId = id, SourceRecordingId = recording, SourceHash = first.Hash,
                AutomaticMeetingRecordingId = recording, Candidate = !supplement, Learning = proof
            }));
        else SaveLearningSample(id, personId, supplement ? null : name, first, request, proof);
        return Report(supplement ? "补充一份声音样本" : "建立候选，等待另一场会议验证", true);
    }

    private void SaveLearningSample(Guid id, Guid personId, string? newName, Turn first,
        VoiceEnrollmentRequest request, MeetingLearningProof proof)
    {
        var selected = first.Audio;
        var audioPath = Path.Combine(paths.VoiceSamplesDirectory, id.ToString("N") + ".wav");
        var temporary = audioPath + ".tmp";
        var sample = new VoiceSampleInfo(id, personId, request.RecordingId, audioPath, selected.UsedRanges,
            ModelManifest.Version, PreprocessingVersion, DateTimeOffset.UtcNow)
        {
            ChunkId = request.ChunkId, FromAssignment = true, FromAutomaticMeetingPage = true,
            LearningProof = proof, IsPaused = newName != null,
            ReviewReason = newName == null ? "" : VoiceSampleInfo.MeetingCandidateReason,
            Components = selected.UsedRanges.Select(range => request.Components[0] with
                { StartMs = range.StartMs!.Value, EndMs = range.EndMs!.Value }).ToArray()
        };
        try
        {
            VoiceQuality.WriteWave(temporary, selected.Pcm);
            File.Move(temporary,audioPath);
            repository.Add(sample, request.ChunkId, Path.GetFullPath(request.WavPath), first.Vector, selected, first.Hash, newName);
        }
        catch
        {
            if (File.Exists(audioPath)) File.Delete(audioPath);
            throw;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public Task ResetMeetingPagePreviewAsync(string? name, CancellationToken ct = default) => Run(() =>
    {
        bool Matches(string value) => name is null || string.Equals(value.Trim().Normalize(NormalizationForm.FormKC),
            name.Trim().Normalize(NormalizationForm.FormKC), StringComparison.OrdinalIgnoreCase);
        var people = previewSamples.Where(s => Matches(s.Name)).Select(s => s.Vector.PersonId)
            .Concat(previewConflicts.Where(pair => Matches(pair.Value.Name)).Select(pair => pair.Key)).ToHashSet();
        var names = previewSamples.Where(s => people.Contains(s.Vector.PersonId)).Select(s => s.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var id in people)
            if (previewConflicts.Remove(id, out var conflict)) names.Add(conflict.Name);
        previewSamples.RemoveAll(s => people.Contains(s.Vector.PersonId));
        learningEvents.RemoveAll(e => e.Preview && (Matches(e.Name) || names.Contains(e.Name)));
    }, ct);

    public Task<int> RevokeMeetingPageSamplesAsync(Guid recordingId, CancellationToken ct) =>
        RemoveMeetingEvidenceAsync(recordingId, purge: false, ct);

    public Task<int> PurgeMeetingPageSamplesAsync(Guid recordingId, CancellationToken ct) =>
        RemoveMeetingEvidenceAsync(recordingId, purge: true, ct);

    private Task<int> RemoveMeetingEvidenceAsync(Guid recordingId, bool purge, CancellationToken ct) => Run(() =>
    {
        var count = repository.RevokeMeetingPageSamples(recordingId, purge);
        var affected = previewSamples.Where(s => s.Vector.FromMeeting(recordingId)).Select(s => s.Vector).ToArray();
        var obsolete = affected.SelectMany(v => new Guid?[] { v.SourceRecordingId, v.Learning?.VerifiedBy })
            .OfType<Guid>().ToHashSet();
        foreach (var id in previewConflicts.Where(pair => pair.Value.Recording == recordingId ||
            affected.Any(s => s.PersonId == pair.Key)).Select(pair => pair.Key).ToArray())
            previewConflicts.Remove(id);
        previewSamples.RemoveAll(s => s.Vector.FromMeeting(recordingId));
        learningEvents.RemoveAll(e => e.RecordingId == recordingId || e.Preview && obsolete.Contains(e.RecordingId));
        return count;
    }, ct);
}
