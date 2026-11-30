using System.Text;

namespace MeetingAudioAgent.Core.Contracts;

public static class PersonAliases
{
    public static IReadOnlyList<string> ForProfile(PersonProfile person, Guid? selfPersonId)
    {
        if (person.AliasText is { } saved) return Split(saved);
        if (person.Id != selfPersonId) return [];

        var name = person.Name.Trim();
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length > 1) return [name, parts[0]];
        if (name.Length is >= 2 and <= 4 && name.All(IsHan))
        {
            var surnameLength = CompoundSurnames.Contains(name[..2]) ? 2 : 1;
            if (surnameLength < name.Length) return [name, name[surnameLength..]];
        }
        return [name];
    }

    public static string Format(IReadOnlyList<string> aliases)
    {
        ArgumentNullException.ThrowIfNull(aliases);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var values = new List<string>();
        foreach (var alias in aliases)
        {
            var value = alias.Trim();
            if (value.Length == 0) continue;
            if (value.Length > 100 || value.Any(char.IsControl))
                throw new ArgumentException("每个别名最多 100 个字符，且须写在同一行。", nameof(aliases));
            if (seen.Add(value.Normalize(NormalizationForm.FormKC))) values.Add(value);
        }
        return string.Join('\n', values);
    }

    public static IReadOnlyList<string> Split(string stored) =>
        stored.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static bool IsHan(char value) => value is >= '\u3400' and <= '\u9FFF';

    private static readonly HashSet<string> CompoundSurnames = new(StringComparer.Ordinal)
    {
        "欧阳", "司马", "上官", "诸葛", "东方", "皇甫", "尉迟", "公孙", "令狐", "慕容", "司徒", "夏侯", "长孙", "宇文"
    };
}

/// <summary>A replacement span in a displayed string. Raw spellings remain available for review.</summary>
public sealed record PersonNameLink(int Start, int Length, string Original, string Name, Guid PersonId)
{
    internal static string Display(string original, IReadOnlyList<PersonNameLink>? links)
    {
        if (links is not { Count: > 0 }) return original;
        var text = new StringBuilder(original.Length);
        var originalEnd = 0;
        var delta = 0;
        foreach (var link in links)
        {
            var start = link.Start + delta;
            text.Append(original.AsSpan(originalEnd, start - originalEnd)).Append(link.Name);
            originalEnd = start + link.Original.Length;
            delta += link.Original.Length - link.Length;
        }
        return text.Append(original.AsSpan(originalEnd)).ToString();
    }
}

public sealed record MeetingPersonName(Guid PersonId, string Name, IReadOnlyList<string> Aliases);
