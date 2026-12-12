using System.Diagnostics;
using System.Text.Json;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Core.Asr;

internal enum AsrRejectionKind { None, Rate, Concurrency, Unavailable, Uncertain }

internal sealed class AsrRequestPacer : IDisposable
{
    internal const int InitialRequestsPerSecond = 6;
    private readonly AppSettings settings;
    private readonly SemaphoreSlim submissionOrder = new(1, 1);
    private readonly object gate = new();
    private TaskCompletionSource capacityChanged = NewNotification();
    private int rate = InitialRequestsPerSecond;
    private int requestedConcurrency = AppSettings.AsrDefaultInFlightLimit;
    private int inFlight;
    private long? lastDispatch;

    internal AsrRequestPacer(AppSettings settings)
    {
        this.settings = settings;
        settings.AsrInFlightLimitChanged += SettingChanged;
    }

    private int InFlightLimit => Math.Min(requestedConcurrency, settings.AsrInFlightLimit);

    internal int PreparationWindow
    {
        get { lock (gate) return InFlightLimit + 2; }
    }

    /// <summary>Serializes starts, not responses. The callback writes its checkpoint and starts the prepared request synchronously.</summary>
    internal async Task<AsrResponse?> SendAsync(Func<Task<AsrResponse>?> start, CancellationToken cancellationToken)
    {
        await submissionOrder.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task<AsrResponse>? request;
        var rateAtDispatch = 0;
        var concurrencyAtDispatch = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Task wait;
                lock (gate)
                {
                    // Even a rolling one-second window receives at most six sends. Avoid
                    // accumulating credits after sleep, idle time or an in-flight limit.
                    var spacing = TimeSpan.FromTicks((TimeSpan.TicksPerSecond + rate - 1) / rate);
                    var delay = lastDispatch is { } at ? spacing - Stopwatch.GetElapsedTime(at) : TimeSpan.Zero;
                    if (inFlight >= InFlightLimit) wait = capacityChanged.Task;
                    else if (delay > TimeSpan.Zero) wait = Task.Delay((int)Math.Ceiling(delay.TotalMilliseconds), cancellationToken);
                    else
                    {
                        request = start();
                        if (request is not null)
                        {
                            // Record the time after SendAsync was invoked. File checks, ledger
                            // writes and request serialization therefore cannot compress starts.
                            lastDispatch = Stopwatch.GetTimestamp();
                            rateAtDispatch = rate;
                            concurrencyAtDispatch = InFlightLimit;
                            inFlight++;
                        }
                        break;
                    }
                }
                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally { submissionOrder.Release(); }

        if (request is null) return null;
        AsrResponse? response = null;
        try { return response = await request.ConfigureAwait(false); }
        finally
        {
            lock (gate)
            {
                if (response is not null)
                {
                    var rejection = Classify(response);
                    // Concurrent replies from the same congestion episode are observations
                    // of the same cap, so they do not repeatedly shrink the new cap.
                    if (rejection == AsrRejectionKind.Rate) rate = Math.Min(rate, Math.Max(1, rateAtDispatch - 1));
                    else if (rejection == AsrRejectionKind.Concurrency)
                        requestedConcurrency = Math.Min(requestedConcurrency, Math.Max(1, concurrencyAtDispatch * 3 / 4));
                }
                inFlight--;
                NotifyCapacity();
            }
        }
    }

    internal static AsrRejectionKind Classify(AsrResponse response)
    {
        if (response.StatusCode < 400) return AsrRejectionKind.None;
        string? code = null;
        try
        {
            using var json = JsonDocument.Parse(response.RawJson);
            var value = json.RootElement;
            if (response.StatusCode == 429 && Net.ServiceQuota.IsExhausted(value)) return AsrRejectionKind.None;
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var nested)
                && nested.ValueKind == JsonValueKind.String)
                code = nested.GetString();
            else if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("code", out var direct)
                && direct.ValueKind == JsonValueKind.String)
                code = direct.GetString();
        }
        catch (JsonException) { }
        return code switch
        {
            "Throttling.Concurrency" => AsrRejectionKind.Concurrency,
            "Throttling.RateQuota" or "Throttling.BurstRate" => AsrRejectionKind.Rate,
            "Throttling.ServiceOverloaded" or "Throttling.ResourceExhausted" => AsrRejectionKind.Unavailable,
            "ServiceUnavailable" when response.StatusCode is 500 or 503 => AsrRejectionKind.Unavailable,
            "ModelUnavailable" when response.StatusCode == 503 => AsrRejectionKind.Unavailable,
            "RequestTimeOut" or "ResponseTimeout" or "InternalError.Timeout" => AsrRejectionKind.Uncertain,
            "Throttling.AllocationQuota" or "insufficient_quota" or "BudgetLimitExceeded" or "ServiceQuotaExhausted"
                or "QUOTA_EXCEEDED" or "CommodityNotPurchased" or "PrepaidBillOverdue" or "PostpaidBillOverdue" => AsrRejectionKind.None,
            _ => response.StatusCode switch
            {
                429 => AsrRejectionKind.Rate,
                408 or 502 or 504 => AsrRejectionKind.Uncertain,
                _ => AsrRejectionKind.None
            }
        };
    }

    private static TaskCompletionSource NewNotification() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void SettingChanged(object? sender, EventArgs args)
    {
        lock (gate) NotifyCapacity();
    }

    private void NotifyCapacity()
    {
        var previous = capacityChanged;
        capacityChanged = NewNotification();
        previous.TrySetResult();
    }

    public void Dispose()
    {
        settings.AsrInFlightLimitChanged -= SettingChanged;
        submissionOrder.Dispose();
    }
}
