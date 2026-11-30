using System.IO;

namespace MeetingAudioAgent.App.Presentation;

/// <summary>Quiet milestones and the headset colors they unlock. Computed locally; nothing is scored or ranked.</summary>
internal static class Achievements
{
    internal sealed record Badge(string Key, string Title, string Detail);
    internal sealed record Outfit(string Key, string Name, string Color, bool Unlocked, string Hint);

    internal static Badge[] Earned(IReadOnlyList<long> durationsMs, int completedFollowUps)
    {
        var badges = new List<Badge>();
        var hours = durationsMs.Sum() / 3_600_000d;
        if (durationsMs.Any(ms => ms >= 30 * 60_000)) badges.Add(new("first-full", "完整记录", "记录了一场 30 分钟以上的会议"));
        if (durationsMs.Any(ms => ms >= 120 * 60_000)) badges.Add(new("marathon", "两小时马拉松", "完整记录了一场两小时的会议"));
        if (hours >= 10) badges.Add(new("ten-hours", "十小时", "累计记录超过 10 小时"));
        if (hours >= 100) badges.Add(new("hundred-hours", "百小时", "累计记录超过 100 小时"));
        if (completedFollowUps >= 10) badges.Add(new("follow-10", "说到做到", "完成了 10 件答应的事"));
        if (completedFollowUps >= 50) badges.Add(new("follow-50", "靠谱", "完成了 50 件答应的事"));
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

    internal static Outfit[] Outfits(Badge[] badges) =>
    [
        new("coral", "珊瑚", "#FF7A59", true, "默认"),
        new("mint", "薄荷", "#2FBF8F", badges.Any(b => b.Key == "follow-10"), "完成 10 件答应的事后解锁"),
        new("violet", "暮紫", "#7A6CFF", badges.Any(b => b.Key == "ten-hours"), "累计记录 10 小时后解锁"),
        new("gold", "琥珀金", "#F5A623", badges.Any(b => b.Key == "marathon"), "记录一场两小时会议后解锁"),
    ];

    private static string PathFor(string root) => Path.Combine(root, "pip-outfit.txt");
    internal static string Selected(string root) { try { var p = PathFor(root); return File.Exists(p) ? File.ReadAllText(p).Trim() : "coral"; } catch (IOException) { return "coral"; } }
    internal static void Select(string root, string key) => File.WriteAllText(PathFor(root), key);
}
