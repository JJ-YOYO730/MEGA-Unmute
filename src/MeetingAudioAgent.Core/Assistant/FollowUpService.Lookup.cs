using System.Text;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Core.Assistant;

public sealed partial class FollowUpService
{
    private readonly SqliteRepository? lookupStore;
    private readonly Func<Dictionary<Guid, string>>? readImportedRevisions;

    // Normalize and segment the question once, not once per utterance.
    internal sealed class LookupMatcher
    {
        private readonly string query;
        private readonly string[] terms;
        private readonly int threshold;

        internal LookupMatcher(string normalized)
        {
            query = normalized;
            var runes = query.EnumerateRunes().ToArray();
            terms = runes.Zip(runes.Skip(1), (a, b) => a.ToString() + b.ToString())
                .Distinct(StringComparer.Ordinal).ToArray();
            threshold = Math.Max(2, (terms.Length + 2) / 3);
        }

        internal int Length => query.Length;
        internal int Maximum => query.Length * 4;

        internal int Score(string text)
        {
            if (query.Length < 2 || text.Length == 0) return 0;
            var normalized = FollowUpEvidenceAnalysis.Normalize(text);
            if (normalized.Contains(query, StringComparison.Ordinal)) return Maximum;
            var hits = 0;
            for (var i = 0; i < terms.Length; ++i)
            {
                if (hits + terms.Length - i < threshold) return 0;
                if (normalized.Contains(terms[i], StringComparison.Ordinal)) ++hits;
            }
            return hits >= threshold ? hits : 0;
        }
    }

    private sealed record QuoteMatch(FollowUpMeetingEvidence Source, MeetingLine Line, int Score, bool Corrected);

    private async Task<FollowUpAnswer> FindQuotesAsync(MeetingSummary[] scope, LookupMatcher matcher, bool reason, Dictionary<Guid, string> stamps, CancellationToken ct)
    {
        const int limit = 6;
        var best = new List<QuoteMatch>(limit);
        Dictionary<Guid, int>? bounds = null;
        for (var i = 0; i < scope.Length; ++i)
        {
            ct.ThrowIfCancellationRequested();
            // Newest first. Once six literal matches are found, older sources cannot outrank any of them.
            if (best.Count == limit && best[^1].Score == matcher.Maximum) break;
            // For a rare term, consult the covering text index before materializing older meeting documents.
            if (i == 3 && scope.Length > 6 && lookupStore is not null && readImportedRevisions is not null
                && File.Exists(lookupStore.Paths.DatabasePath))
            {
                bounds = lookupStore.ReadLookupBounds(scope.Skip(i).Select(item => item.Id),
                    readImportedRevisions(), matcher.Score, matcher.Maximum, ct);
            }
            var summary = scope[i];
            if (bounds is not null && bounds.TryGetValue(summary.Id, out var upper)
                && (upper == 0 || best.Count == limit && upper <= best[^1].Score)) continue;
            var source = (await LoadMeetingsAsync([summary], ct, stamps).ConfigureAwait(false)).FirstOrDefault();
            if (source is null) continue;
            foreach (var line in source.Source.Lines)
            {
                ct.ThrowIfCancellationRequested();
                var original = source.Original(line);
                var score = matcher.Score(original);
                var corrected = line.Text != original ? matcher.Score(line.Text) : 0;
                if (score == 0 && corrected == 0 || reason && !FollowUpEvidenceAnalysis.IsReason(original)
                    && !FollowUpEvidenceAnalysis.IsReason(line.Text)) continue;
                var rank = Math.Max(score, corrected);
                var index = 0;
                while (index < best.Count && best[index].Score >= rank) ++index;
                if (index == limit) continue;
                best.Insert(index, new(source, line, rank, corrected > 0));
                if (best.Count > limit) best.RemoveAt(limit);
                if (best.Count == limit && best[^1].Score == matcher.Maximum) break;
            }
        }

        var findings = best.Select(hit => new FollowUpInsight(hit.Corrected
            ? "修订稿命中 · " + hit.Line.Text : hit.Source.Original(hit.Line), [hit.Source.Cite(hit.Line, context: true)])
            { MatchedCorrection = hit.Line.Text != hit.Source.Original(hit.Line) }).ToArray();
        return findings.Length == 0 ? new("所选范围没有找到支持这道问题的原文。", [])
            : new("找到相关原话，附有出处和相邻发言。", findings);
    }
}
