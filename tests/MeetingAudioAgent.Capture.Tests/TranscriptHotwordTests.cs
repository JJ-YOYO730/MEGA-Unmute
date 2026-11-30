using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Settings;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public class TranscriptHotwordTests
{
    [Fact]
    public void Batch_preserves_per_sentence_capacity_and_skips_duplicate_terms()
    {
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), "unmute-hotwords-" + Guid.NewGuid().ToString("N")));
        try
        {
            var service = new SettingsService(paths);
            var settings = new AppSettings { AsrHotwords = [.. Enumerable.Range(1, 298).Select(i => $"term{i}")] };
            service.Save(settings);
            var added = HotwordLearning.Learn(service, settings,
                [(null, "Ford Honda Mazda"), (null, "Volvo"), (null, "VOLVO"), (null, "Lexus")]);
            Assert.Equal(2, added);
            Assert.Equal(new[] { "Volvo", "Lexus" }, settings.AsrHotwords.TakeLast(2));
            Assert.Equal(settings.AsrHotwords, service.Load().AsrHotwords);
        }
        finally { if (Directory.Exists(paths.DataRoot)) Directory.Delete(paths.DataRoot, true); }
    }
}
