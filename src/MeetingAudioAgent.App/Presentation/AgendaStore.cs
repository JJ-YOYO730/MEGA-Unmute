using System.IO;
using System.Text.Json;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App.Presentation;

/// <summary>Read agenda items previously saved with a recording for historical minutes.</summary>
internal static class AgendaStore
{
    internal sealed record Item(string Text, bool Checked = false);
    internal sealed record Session(DateTimeOffset StartedAt, Item[] Items);
    private sealed record State(Session[] Sessions);

    private static string PathFor(string root) => System.IO.Path.Combine(root, "agenda.json");

    private static Session[] ReadSessions(string root)
    {
        try
        {
            var path = PathFor(root);
            if (File.Exists(path) && JsonSerializer.Deserialize<State>(File.ReadAllText(path)) is { } state)
                return state.Sessions ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return [];
    }

    /// <summary>The agenda for a meeting that started near <paramref name="meetingStart"/>, with discussed flags.</summary>
    internal static object[]? ForMeeting(string root, DateTimeOffset? meetingStart, IReadOnlyList<MeetingLine> lines)
    {
        if (meetingStart is not { } start) return null;
        var items = ReadSessions(root).Where(s => Math.Abs((s.StartedAt - start).TotalMinutes) < 5)
            .OrderBy(s => Math.Abs((s.StartedAt - start).TotalMinutes)).FirstOrDefault()?.Items;
        if (items is not { Length: > 0 }) return null;
        var transcript = Bigrams(string.Concat(lines.Select(line => line.Text)));
        return items.Select(item =>
        {
            var grams = Bigrams(item.Text);
            var discussed = item.Checked || grams.Count > 0 && grams.Count(transcript.Contains) >= Math.Ceiling(grams.Count * 0.6);
            return (object)new { text = item.Text, discussed };
        }).ToArray();
    }

    private static HashSet<string> Bigrams(string text)
    {
        var chars = text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < chars.Length; i++) set.Add(new string(chars, i, 2));
        return set;
    }
}
