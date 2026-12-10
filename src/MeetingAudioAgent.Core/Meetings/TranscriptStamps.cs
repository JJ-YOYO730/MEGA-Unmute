using System.Text.RegularExpressions;

namespace MeetingAudioAgent.Core.Meetings;

/// <summary>Small Pip stamps beside transcript sentences. They mark the original speech; minutes are not changed.</summary>
[Flags]
public enum TranscriptStamp { None = 0, Decision = 1, Question = 2, Number = 4, Laugh = 8 }

/// <summary>One transcript sentence as the stamp rules see it.</summary>
public sealed record StampLine(string Text, string? Speaker, long StartMs, long EndMs);

public static partial class TranscriptStamps
{
    /// <summary>Kinds in display order: the first one a sentence carries is the stamp shown.</summary>
    public static readonly TranscriptStamp[] Kinds = [TranscriptStamp.Decision, TranscriptStamp.Question, TranscriptStamp.Number, TranscriptStamp.Laugh];

    /// <summary>A question counts as unanswered when nobody else speaks within this long after it.</summary>
    public const long AnswerWindowMs = 8000;

    public static TranscriptStamp[] For(IReadOnlyList<StampLine> lines)
    {
        var stamps = new TranscriptStamp[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            var text = lines[i].Text;
            var stamp = TranscriptStamp.None;
            if (DecisionCue.IsMatch(text)) stamp |= TranscriptStamp.Decision;
            if (IsQuestion(text) && !Answered(lines, i)) stamp |= TranscriptStamp.Question;
            if (Number().IsMatch(text)) stamp |= TranscriptStamp.Number;
            if (Laugh().IsMatch(text)) stamp |= TranscriptStamp.Laugh;
            stamps[i] = stamp;
        }
        return stamps;
    }

    /// <summary>The stamp to draw: the first enabled kind in <see cref="Kinds"/> order.</summary>
    public static TranscriptStamp Primary(TranscriptStamp stamps, TranscriptStamp enabled) =>
        Kinds.FirstOrDefault(kind => (stamps & enabled).HasFlag(kind));

    public static string Label(TranscriptStamp kind) => kind switch
    {
        TranscriptStamp.Decision => "定",
        TranscriptStamp.Question => "问",
        TranscriptStamp.Number => "数",
        TranscriptStamp.Laugh => "笑",
        _ => ""
    };

    public static string Describe(TranscriptStamp kind) => kind switch
    {
        TranscriptStamp.Decision => "听起来像是当场拍板",
        TranscriptStamp.Question => "有人提问，之后没人接话",
        TranscriptStamp.Number => "提到了数字、金额、比例或日期",
        TranscriptStamp.Laugh => "这里有笑声",
        _ => ""
    };

    internal static bool IsQuestion(string text) => QuestionEnd().IsMatch(text);

    private static bool Answered(IReadOnlyList<StampLine> lines, int index)
    {
        var asked = lines[index];
        for (var next = index + 1; next < lines.Count; next++)
        {
            var reply = lines[next];
            if (reply.StartMs - asked.EndMs > AnswerWindowMs) return false;
            if (!string.Equals(reply.Speaker, asked.Speaker, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    [GeneratedRegex(@"(?:[？?]|[吗呢么嘛][。．.…]*)\s*$")]
    private static partial Regex QuestionEnd();

    [GeneratedRegex(@"\d+(?:\.\d+)?\s*(?:%|％|个百分点|万|亿|千|元|块|美元|号|日|月|年|点|天|周|小时|分钟|个|件|项|条|张|份|场|位|页|人|台|次|倍)|百分之|[￥¥$]\s*\d")]
    private static partial Regex Number();

    [GeneratedRegex(@"哈哈|呵呵|嘿嘿|嘻嘻|[（(\[【]\s*(?:笑|笑声|大笑)\s*[）)\]】]")]
    private static partial Regex Laugh();
}
