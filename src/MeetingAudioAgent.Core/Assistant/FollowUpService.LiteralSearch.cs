namespace MeetingAudioAgent.Core.Assistant;

public sealed partial class FollowUpService
{
    internal sealed record QuotePreview(Guid Meeting, string Title, string LineId, string Speaker, string Text, long? StartMs);

    // The palette uses literal substrings of the visible, corrected transcript. A match
    // in raw provider text is never enough to disclose a removed or superseded turn.
    internal Task<IReadOnlyList<QuotePreview>> FindVisibleQuotesAsync(string query, int limit, CancellationToken ct) =>
        Task.Run<IReadOnlyList<QuotePreview>>(async () =>
        {
            if (string.IsNullOrWhiteSpace(query) || limit < 1) return [];
            bool Match(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
            for (var retry = 0; retry < 2; ++retry)
            {
                var before = await PrepareSourcesAsync(ct).ConfigureAwait(false);
                if (before is null) continue;
                var revision = Volatile.Read(ref sourceCacheRevision);
                var summaries = (await getSummaries(ct).ConfigureAwait(false)).OrderByDescending(m => m.StartUtc).ToArray();
                var hits = new List<QuotePreview>();
                Dictionary<Guid, int>? possible = null;
                for (var i = 0; i < summaries.Length && hits.Count < limit; ++i)
                {
                    ct.ThrowIfCancellationRequested();
                    if (i == 2 && summaries.Length > 5 && lookupStore is not null && readImportedRevisions is not null)
                        possible = lookupStore.ReadLookupBounds(summaries.Skip(i).Select(m => m.Id),
                            readImportedRevisions(), text => Match(text) ? 1 : 0, 1, ct);
                    var summary = summaries[i];
                    if (possible?.GetValueOrDefault(summary.Id, -1) == 0) continue;
                    var source = (await LoadMeetingsAsync([summary], ct, before).ConfigureAwait(false)).FirstOrDefault();
                    if (source is null) continue;
                    foreach (var line in source.Source.Lines)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!Match(line.Text)) continue;
                        hits.Add(new(summary.Id, source.Meeting.Title, line.UtteranceId.ToString("N"), line.Speaker, line.Text, line.StartMs));
                        if (hits.Count == limit) break;
                    }
                }
                if (IsEvidenceCurrent(before, revision, hits.Select(h => h.Meeting).Distinct().ToArray())) return hits;
            }
            throw new InvalidOperationException(UpdatingAnswer.Answer);
        }, ct);

    private static bool SameRevisions(IReadOnlyDictionary<Guid, string> before, IReadOnlyDictionary<Guid, string> after) =>
        before.Count == after.Count && before.All(pair => after.TryGetValue(pair.Key, out var value) && pair.Value == value);

    private bool IsEvidenceCurrent(Dictionary<Guid, string> before, long revision, Guid[] ids)
    {
        // Also check uncited rows. A concurrent edit can turn an empty result into a hit
        // or displace a lower-ranked quote.
        if (!SameRevisions(before, LiveSourceRevisions())) return false;
        if (ids.Length > 0 && ids.Any(deletedMeetings().Contains)) return false;
        return revision == Volatile.Read(ref sourceCacheRevision);
    }
}
