using System.IO;
using System.Text.Json;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App.Presentation;

/// <summary>User watch words, stored on this computer; matched against finished transcripts only.</summary>
internal static class FocusKeywords
{
    private const int MaxWords = 20;
    private static string PathFor(string dataRoot) => System.IO.Path.Combine(dataRoot, "focus-keywords.json");

    internal static IReadOnlyList<string> Load(string dataRoot)
    {
        try
        {
            var path = PathFor(dataRoot);
            return File.Exists(path) ? Normalize(JsonSerializer.Deserialize<string[]>(File.ReadAllText(path)) ?? []) : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    internal static IReadOnlyList<string> Save(string dataRoot, IEnumerable<string> words)
    {
        var clean = Normalize(words);
        File.WriteAllText(PathFor(dataRoot), JsonSerializer.Serialize(clean));
        return clean;
    }

    internal static string[] Normalize(IEnumerable<string> words) => words
        .Select(word => word.Trim()).Where(word => word.Length is >= 1 and <= 20)
        .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxWords).ToArray();

    /// <summary>Lines with reliable timing that mention a watch word, in recording order.</summary>
    internal static IEnumerable<(MeetingLine Line, string Word)> Hits(IEnumerable<MeetingLine> lines, IReadOnlyList<string> words)
    {
        if (words.Count == 0) yield break;
        foreach (var line in lines)
        {
            if (line.StartMs is null || string.IsNullOrWhiteSpace(line.Text)) continue;
            var word = words.FirstOrDefault(item => line.Text.Contains(item, StringComparison.OrdinalIgnoreCase));
            if (word is not null) yield return (line, word);
        }
    }
}
