using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Tests;

public sealed class AsrRequestPacerTests
{
    [Fact]
    public void Legacy_queue_settings_keep_service_configuration_and_use_the_new_caps()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(
            """{"ApiBaseUrl":"https://asr.invalid","Workspace":"fixture","Model":"fixture-model","Concurrency":1,"MaxRateLimitRetries":10}""")!;
        Assert.Equal("https://asr.invalid", settings.ApiBaseUrl);
        Assert.Equal("fixture", settings.Workspace);
        Assert.Equal("fixture-model", settings.Model);
        Assert.Equal(16, settings.AsrInFlightLimit);
        Assert.Equal(3, settings.MaxRateLimitRetries);
    }

    [Fact]
    public async Task Initial_capped_traffic_is_paced_and_concurrency_throttle_frees_slots_at_the_lower_cap()
    {
        using var pacer = new AsrRequestPacer(new AppSettings());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var sent = new ConcurrentQueue<long>();
        var responses = Enumerable.Range(0, 18).Select(_ => new TaskCompletionSource<AsrResponse>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var requests = responses.Select(completion => pacer.SendAsync(() =>
        {
            sent.Enqueue(Stopwatch.GetTimestamp());
            return completion.Task.WaitAsync(timeout.Token);
        }, timeout.Token)).ToArray();
        try
        {
            await WaitForStartsAsync(16);
            await Task.Delay(250, timeout.Token);
            Assert.Equal(16, sent.Count);

            for (var i = 0; i < 2; i++) responses[i].SetResult(new AsrResponse(429, """{"code":"Throttling.Concurrency"}"""));
            await Task.WhenAll(requests.Take(2)).WaitAsync(timeout.Token);
            for (var i = 2; i < 4; i++) responses[i].SetResult(new AsrResponse(200, "{}"));
            await Task.WhenAll(requests.Skip(2).Take(2)).WaitAsync(timeout.Token);
            await Task.Delay(250, timeout.Token);
            Assert.Equal(16, sent.Count); // 12 still in flight, equal to the newly reduced cap.

            responses[4].SetResult(new AsrResponse(200, "{}"));
            await WaitForStartsAsync(17);
            foreach (var completion in responses) completion.TrySetResult(new AsrResponse(200, "{}"));
            await Task.WhenAll(requests).WaitAsync(timeout.Token);

            var starts = sent.ToArray();
            Assert.Equal(18, starts.Length);
            for (var i = 6; i < starts.Length; i++)
                Assert.True(Stopwatch.GetElapsedTime(starts[i - 6], starts[i]) >= TimeSpan.FromSeconds(1), "More than six starts in a rolling second.");
        }
        finally
        {
            timeout.Cancel();
            try { await Task.WhenAll(requests); } catch (OperationCanceledException) { }
        }

        async Task WaitForStartsAsync(int expected)
        {
            while (sent.Count < expected) await Task.Delay(20, timeout.Token);
        }
    }

    [Fact]
    public async Task Frequency_throttle_increases_request_spacing_without_consuming_a_slot()
    {
        using var pacer = new AsrRequestPacer(new AppSettings());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        long first = 0, second = 0;
        var rejection = await pacer.SendAsync(() =>
        {
            first = Stopwatch.GetTimestamp();
            return Task.FromResult(new AsrResponse(429, """{"code":"Throttling.RateQuota"}"""));
        }, timeout.Token);
        await pacer.SendAsync(() =>
        {
            second = Stopwatch.GetTimestamp();
            return Task.FromResult(new AsrResponse(200, "{}"));
        }, timeout.Token);

        Assert.Equal(429, rejection?.StatusCode);
        Assert.True(Stopwatch.GetElapsedTime(first, second) >= TimeSpan.FromMilliseconds(200));
        Assert.Equal(18, pacer.PreparationWindow);
    }
}
