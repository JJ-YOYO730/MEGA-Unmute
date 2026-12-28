using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Media;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Storage;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App;

internal static class ProcessingActionsCheck
{
    private sealed record Check(string Name, bool Pass, object? Detail = null);
    private const string IssueTitle = "离线字幕核对（合成）";

    internal static async Task<bool> RunAsync(MainWindow window, string folder)
    {
        Directory.CreateDirectory(folder);
        var checks = new List<Check>();
        try
        {
            var vm = window.ViewModel;
            Require(!vm.IsReviewOnly && !vm.SettingsService.HasApiKey && !vm.SettingsService.HasTextApiKey
                && !vm.Settings.AutoGenerateMinutes && !vm.Settings.AutoProcessNewRecordings, "Processing check requires the offline fixture.");
            var repo = new SqliteRepository(vm.Paths);
            window.WindowState = WindowState.Normal;
            if (window.ShowActivated) window.Activate();
            window.Navigate(AppPage.Today);
            await WaitAsync(() => window.TodayWeb?.IsShown == true, "the overview surface");
            await WaitAsync(NoActionableIssues, "zero actionable issues");
            await WaitAsync(() => !window.StatusPanel.IsVisible, "the previous notification to expire");

            var kept = AddIssue(repo, vm.Paths.DataRoot, IssueTitle, chunkCount: 2);
            var first = kept.chunks[0];
            var last = kept.chunks[1];
            await vm.RefreshAsync();
            checks.Add(new("status-one-visible-issue", window.QueueSummary.Text == "1 项需要处理", new { title = IssueTitle, state = "转写结果不确定", recordingId = kept.recording }));
            window.QueueStatusToggle.IsChecked = true;
            await WaitAsync(() => window.ProcessingDetails.IsOpen && FindButton(window.QueueDetailsCard, "处理") is not null, "processing details and row actions");
            await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, "status-bar.png"), window.QueueDetailsCard);
            Invoke(FindButton(window.QueueDetailsCard, "处理")!);
            await WaitAsync(() => AtChunk(first), "the processing row to focus the exact transcript segment");
            checks.Add(new("status-process-button-focuses-chunk", !window.ProcessingDetails.IsOpen && window.Detail.ErrorRecovery.IsExpanded, first));

            window.Navigate(AppPage.Today);
            Invoke(window.QueueStatusButton);
            await WaitAsync(() => AtChunk(first), "the status summary to open the exact transcript segment");
            checks.Add(new("status-summary-opens-issue-directly", !window.ProcessingDetails.IsOpen, kept.recording));
            Require(window.Detail.KeepChunkButton.IsEnabled, "Keep existing transcript must be available for this segment.");
            Invoke(window.Detail.KeepChunkButton);
            await WaitAsync(() => IsKept(first) && !window.Detail.KeepChunkButton.IsEnabled,
                "the first chunk to be retained");
            checks.Add(new("status-keeps-count-while-another-segment-needs-review", window.QueueSummary.Text == "1 项需要处理"));
            Invoke(window.QueueStatusButton);
            await WaitAsync(() => AtChunk(last) && window.Detail.KeepChunkButton.IsEnabled, "the next unresolved segment");
            Invoke(window.Detail.KeepChunkButton);
            await WaitAsync(NoActionableIssues, "the processed issue to clear its count");
            checks.Add(new("status-processed-immediately-removes-count", window.QueueIssueItems.Items.Count == 0 && IsKept(last)));

            var ignored = AddIssue(repo, vm.Paths.DataRoot, "忽略提示验证（合成）");
            await vm.RefreshAsync();
            Require(window.QueueSummary.Text == "1 项需要处理", "Only the new issue should be counted.");
            window.QueueStatusToggle.IsChecked = true;
            await WaitAsync(() => window.ProcessingDetails.IsOpen && FindButton(window.QueueDetailsCard, "忽略") is not null, "the ignore control");
            Invoke(FindButton(window.QueueDetailsCard, "忽略")!);
            await WaitAsync(NoActionableIssues, "the ignored issue to clear its count");
            checks.Add(new("status-ignore-immediately-removes-count", window.QueueIssueItems.Items.Count == 0));
            window.QueueStatusToggle.IsChecked = false;
            await vm.RefreshAsync();
            using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(vm.Paths.DataRoot, "processing-dismissals.json")));
            var stored = saved.RootElement.TryGetProperty($"recording/{ignored.recording:N}", out _);
            checks.Add(new("status-ignore-persists-across-refresh", stored && NoActionableIssues()
                && repo.GetRecording(ignored.recording).State == RecordingState.Uncertain));

            var retry = repo.GetChunks(ignored.recording).Single() with { UserRetryRevision = 1 };
            repo.SaveChunk(retry);
            await vm.RefreshAsync();
            checks.Add(new("status-new-attempt-with-identical-error-reappears", window.QueueSummary.Text == "1 项需要处理"));

            bool AtChunk(Guid id) => window.Pages.SelectedIndex == (int)AppPage.Transcript
                && window.Detail.Chunks.SelectedItem is ChunkRow selected && selected.Model.Id == id;
            bool IsKept(Guid id) => repo.GetChunks(kept.recording).Any(chunk => chunk.Id == id && chunk.UncertainResultKept);
            bool NoActionableIssues() => window.QueueIssueItems.Items.Count == 0
                && !window.QueueSummary.Text.Any(char.IsDigit);
        }
        catch (Exception error) { checks.Add(new("processing-runner", false, error.ToString())); }

        var success = checks.Count > 0 && checks.All(check => check.Pass);
        await File.WriteAllTextAsync(Path.Combine(folder, "ui-actions-processing.json"), JsonSerializer.Serialize(new
        {
            success, fixture = "synthetic", externalModelRequests = 0, results = checks
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return success;
    }

    private static (Guid recording, Guid[] chunks) AddIssue(SqliteRepository repo, string root, string title, int chunkCount = 1)
    {
        var recording = Guid.NewGuid();
        const string error = "合成测试：请求结果不确定";
        repo.SaveRecording(new Recording(recording, title + ".wav", recording.ToString("N"), null,
            "processing-fixture", RecordingState.Uncertain, error, 3000 * chunkCount));
        var chunks = new Guid[chunkCount];
        for (var index = 0; index < chunkCount; index++)
        {
            var chunk = chunks[index] = Guid.NewGuid();
            repo.SaveChunk(new Chunk(chunk, recording, index, "processing-fixture", Path.Combine(root, "no-playback.wav"),
                24000 * index, 24000, 8000, chunk.ToString("N"), ChunkState.Uncertain, error));
        }
        return (recording, chunks);
    }

    private static Button? FindButton(DependencyObject visual, string label)
    {
        if (visual is Button { Content: string content } target && content == label && target.IsVisible) return target;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            if (FindButton(VisualTreeHelper.GetChild(visual, i), label) is { } child) return child;
        return null;
    }

    private static async Task WaitAsync(Func<bool> check, string target)
    {
        var started = Stopwatch.StartNew();
        while (!check())
        {
            if (started.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException($"Timed out waiting for {target}.");
            await Task.Delay(60);
        }
    }

    private static void Invoke(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        if (!button.IsEnabled || peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider provider)
            throw new InvalidOperationException("The processing button is unavailable.");
        provider.Invoke();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
