using System.IO;

namespace MeetingAudioAgent.App.Presentation;

/// <summary>Quiet milestones and the headset colors they unlock. Computed locally; nothing is scored or ranked.</summary>
internal static class Achievements
{
    internal sealed record Badge(string Key, string Title, string Detail);
    /// <summary>A headset color. <paramref name="Source"/> says how it was earned, shown once it is unlocked.</summary>
    internal sealed record Outfit(string Key, string Name, string Color, bool Unlocked, string Hint, string Source = "");

    internal static Badge[] Earned(IReadOnlyList<long> durationsMs, int completedFollowUps,
        IEnumerable<DateOnly>? minutesDays = null, int knownPeople = 0)
    {
        var badges = new List<Badge>();
        var hours = durationsMs.Sum() / 3_600_000d;
        if (durationsMs.Any(ms => ms >= 30 * 60_000)) badges.Add(new("first-full", "完整记录", "记录了一场 30 分钟以上的会议"));
        if (durationsMs.Any(ms => ms >= 120 * 60_000)) badges.Add(new("marathon", "两小时马拉松", "完整记录了一场两小时的会议"));
        if (hours >= 10) badges.Add(new("ten-hours", "十小时", "累计记录超过 10 小时"));
        if (hours >= 100) badges.Add(new("hundred-hours", "百小时", "累计记录超过 100 小时"));
        if (completedFollowUps >= 10) badges.Add(new("follow-10", "说到做到", "完成了 10 件答应的事"));
        if (completedFollowUps >= 50) badges.Add(new("follow-50", "靠谱", "完成了 50 件答应的事"));
        if (minutesDays is not null && MeetingAudioAgent.Core.Assistant.PipCalendar.LongestWorkdayStreak(minutesDays) >= 5)
            badges.Add(new("streak-5", "一周不落", "连续 5 个工作日都有会议纪要"));
        if (knownPeople >= 5) badges.Add(new("people-5", "认得人", "在人物里认识了 5 位同事"));
        return badges.ToArray();
    }

    // SHA-256 of the administrator passcode; the passcode itself is not stored.
    private const string AdminHash = "3d8823c851dc470162a75cbbad5970cd9ab14fdb253567387c3ce6e98e1c7619";
    private static string UnlockPath(string root) => Path.Combine(root, "unlock-all");
    internal static bool AllUnlocked(string root) => File.Exists(UnlockPath(root));
    internal static bool TryUnlock(string root, string code)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code.Trim()))).ToLowerInvariant();
        if (hash != AdminHash) return false;
        File.WriteAllText(UnlockPath(root), DateTimeOffset.Now.ToString("O"));
        return true;
    }

    internal static Outfit[] Outfits(Badge[] badges, bool all) =>
        Outfits(badges).Select(outfit => all ? outfit with { Unlocked = true } : outfit).ToArray();

    internal static Outfit[] Outfits(Badge[] badges)
    {
        Outfit Unlock(string key, string name, string color, string badge, string hint)
        {
            var source = badges.FirstOrDefault(b => b.Key == badge);
            return new(key, name, color, source is not null, hint, source?.Detail ?? "");
        }
        return
        [
            new("coral", "珊瑚", "#FF7A59", true, "默认", "Pip 的原色"),
            Unlock("mint", "薄荷", "#2FBF8F", "follow-10", "完成 10 件答应的事后解锁"),
            Unlock("violet", "暮紫", "#7A6CFF", "ten-hours", "累计记录 10 小时后解锁"),
            Unlock("gold", "琥珀金", "#F5A623", "marathon", "记录一场两小时会议后解锁"),
            Unlock("graphite", "石墨", "#4E5969", "streak-5", "连续 5 个工作日都有会议纪要后解锁"),
            Unlock("rose", "樱粉", "#F07AA8", "people-5", "在人物里认识 5 位同事后解锁"),
        ];
    }

    /// <summary>The headset color for a saved key; unknown keys fall back to coral.</summary>
    internal static string ColorOf(string key) =>
        Outfits([]).FirstOrDefault(outfit => outfit.Key == key)?.Color ?? "#FF7A59";

    /// <summary>Notebook covers, unlocked by the number of meetings with minutes.</summary>
    internal static Outfit[] Covers(int minutesCount, bool all) =>
    [
        new("plain", "素面", "#3A4556", true, "默认", "Pip 原来的笔记本"),
        new("grid", "格纹", "#4A5568", all || minutesCount >= 50, "累计 50 份纪要后解锁", "累计满 50 份纪要"),
        new("leather", "皮面", "#7A4E2D", all || minutesCount >= 100, "累计 100 份纪要后解锁", "累计满 100 份纪要"),
    ];

    private static string CoverPath(string root) => Path.Combine(root, "pip-cover.txt");
    internal static string SelectedCover(string root) { try { var p = CoverPath(root); return File.Exists(p) ? File.ReadAllText(p).Trim() : "plain"; } catch (IOException) { return "plain"; } }
    internal static void SelectCover(string root, string key) => File.WriteAllText(CoverPath(root), key);

    private static string PathFor(string root) => Path.Combine(root, "pip-outfit.txt");
    internal static string Selected(string root) { try { var p = PathFor(root); return File.Exists(p) ? File.ReadAllText(p).Trim() : "coral"; } catch (IOException) { return "coral"; } }
    internal static void Select(string root, string key) => File.WriteAllText(PathFor(root), key);
}
