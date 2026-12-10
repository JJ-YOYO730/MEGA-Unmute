using System.Text.RegularExpressions;

namespace MeetingAudioAgent.Core.Meetings;

/// <summary>
/// Spots the spoken moment a meeting settles something ("就这么定""拍板了"), so the transcript can
/// carry a small Pip stamp there. It marks the original sentence only; minutes are not changed.
/// </summary>
public static partial class DecisionCue
{
    public static bool IsMatch(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (Match match in Cue().Matches(text))
        {
            // "还没定下来""先别拍板""不就这么办" are the opposite of a decision.
            var before = text[Math.Max(0, match.Index - 2)..match.Index];
            if (!Negation().IsMatch(before)) return true;
        }
        return false;
    }

    [GeneratedRegex(@"拍板|敲定|定下来|确定下来|就这么(?:定|办|做|来)|就按(?:这个|这样|刚才)(?:来|办|做|走|定)?|那就定了|就定(?:这个|这样|了)|决定了|说定了|一言为定")]
    private static partial Regex Cue();

    [GeneratedRegex(@"[没未不别]")]
    private static partial Regex Negation();
}
