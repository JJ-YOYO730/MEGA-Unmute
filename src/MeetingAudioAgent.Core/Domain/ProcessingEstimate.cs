namespace MeetingAudioAgent.Core.Domain;

/// <summary>Estimated work between two observed processing milestones.</summary>
public sealed record ProcessingEstimate(string Stage, double CompletedPercent, double NextPercent,
    DateTimeOffset? StartedAtUtc = null, double ExpectedSeconds = 0)
{
    public int PercentAt(DateTimeOffset now)
    {
        var completed = Math.Clamp(CompletedPercent, 0, 99);
        var next = Math.Clamp(NextPercent, completed, 99);
        if (StartedAtUtc is not { } started || ExpectedSeconds <= 0 || next == completed)
            return (int)completed;

        var elapsed = Math.Max(0, (now - started).TotalSeconds);
        // Wait time can refine the estimate, but cannot advance to the next milestone.
        var elapsedShare = elapsed / (elapsed + ExpectedSeconds / 4);
        return (int)(completed + (next - completed) * elapsedShare);
    }
}
