using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.App.Presentation;

/// <summary>Learns proper nouns from transcript corrections and adds them to the speech hotword list.</summary>
internal static partial class HotwordLearning
{
    private const int MaxHotwords = 300;

    /// <summary>Candidate terms that appear in the corrected text but not in the previous text.</summary>
    internal static IReadOnlyList<string> Candidates(string? before, string? after)
    {
        if (string.IsNullOrWhiteSpace(after) || before == after) return [];
        before ??= "";
        var found = new List<string>();
        // Codes and Latin names.
        foreach (Match match in Term().Matches(after))
            if (before.IndexOf(match.Value, StringComparison.OrdinalIgnoreCase) < 0) found.Add(match.Value);
        // The changed middle of a Chinese correction.
        int start = 0, endBefore = before.Length, endAfter = after.Length;
        while (start < endBefore && start < endAfter && before[start] == after[start]) start++;
        while (endBefore > start && endAfter > start && before[endBefore - 1] == after[endAfter - 1]) { endBefore--; endAfter--; }
        var middle = after[start..endAfter].Trim();
        if (middle.Length is >= 2 and <= 8 && Han().IsMatch(middle)) found.Add(middle);
        return found.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Adds new terms to saved settings; returns how many were added.</summary>
    internal static int Learn(SettingsService service, AppSettings live, IEnumerable<(string? Before, string? After)> edits)
    {
        var groups = edits.Select(edit => Candidates(edit.Before, edit.After)).Where(terms => terms.Count > 0).ToArray();
        if (groups.Length == 0) return 0;
        var saved = service.Load();
        var list = (saved.AsrHotwords ?? []).ToList();
        var previousCount = list.Count;
        foreach (var terms in groups)
        {
            var additions = terms.Where(term => !list.Contains(term, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (list.Count + additions.Length <= MaxHotwords) list.AddRange(additions);
        }
        if (list.Count == previousCount) return 0;
        saved.AsrHotwords = [.. list];
        service.Save(saved);
        live.AsrHotwords = saved.AsrHotwords;
        return list.Count - previousCount;
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:[A-Za-z][A-Za-z0-9\-]{1,29}|\d{3,}[A-Za-z0-9\-]*)(?![A-Za-z0-9])")]
    private static partial Regex Term();
    [GeneratedRegex(@"^[\p{IsCJKUnifiedIdeographs}A-Za-z0-9]+$")]
    private static partial Regex Han();
}
