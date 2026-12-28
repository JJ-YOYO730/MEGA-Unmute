using System.Globalization;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core.Meetings;

internal static partial class MinutesProgress
{
    internal static ProcessingEstimate? For(MinutesJob? job)
    {
        if (job is not { State: MinutesJobState.Generating }) return null;
        var stage = job.Stage ?? (job.Kind == MinutesJobKind.Day ? "整理当日重点" : "准备整理纪要");
        ProcessingEstimate Estimate(double floor, double ceiling, double seconds) =>
            new(stage, floor, ceiling, job.StageStartedAtUtc, seconds);

        if (job.Kind == MinutesJobKind.Day)
        {
            if (stage.StartsWith("合并", StringComparison.Ordinal))
            {
                var floor = 78 + (Layer(stage) - 1) * 4;
                return Estimate(floor, floor + 4, 60);
            }
            return Estimate(4, 78, 60);
        }

        if (stage == MinutesGenerator.WholeMeetingStage) return Estimate(4, 95, 175);
        if (stage == MinutesGenerator.TaskRetryStage) return Estimate(85, 95, 175);
        if (stage == MinutesGenerator.LongMergeStage) return Estimate(58, 95, 175);
        var wave = ExtractionWave().Match(stage);
        if (wave.Success && int.TryParse(wave.Groups[1].Value, CultureInfo.InvariantCulture, out var first)
            && int.TryParse(wave.Groups[3].Value, CultureInfo.InvariantCulture, out var total) && total > 0)
        {
            var last = int.TryParse(wave.Groups[2].Value, CultureInfo.InvariantCulture, out var value) ? value : first;
            return Estimate(4 + 54d * Math.Clamp(first - 1, 0, total) / total,
                4 + 54d * Math.Clamp(last, 0, total) / total, 175);
        }
        if (stage.Contains("本地排版", StringComparison.Ordinal)) return Estimate(95, 98, 3);
        if (stage.Contains("模板排版", StringComparison.Ordinal)) return Estimate(76, 95, 75);
        if (stage.StartsWith("合并", StringComparison.Ordinal))
        {
            var floor = 58 + (Layer(stage) - 1) * 3;
            return Estimate(floor, floor + 3, 85);
        }
        if (stage.Contains("提取完成", StringComparison.Ordinal)) return Estimate(58, 58, 0);
        if (stage.Contains("分段要点", StringComparison.Ordinal)) return Estimate(76, 76, 0);
        return Estimate(2, 40, 60);
    }

    private static int Layer(string stage) =>
        int.TryParse(MergeLayer().Match(stage).Groups[1].Value, CultureInfo.InvariantCulture, out var layer) ? Math.Clamp(layer, 1, 5) : 1;

    [GeneratedRegex(@"提取\s+(\d+)(?:[–—-](\d+))?/(\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ExtractionWave();

    [GeneratedRegex(@"第\s*(\d+)\s*层", RegexOptions.CultureInvariant)]
    private static partial Regex MergeLayer();
}
