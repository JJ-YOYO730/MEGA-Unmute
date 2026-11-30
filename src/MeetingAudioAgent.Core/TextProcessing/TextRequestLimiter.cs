using System.Diagnostics;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Core.TextProcessing;

internal sealed class TextRequestLimiter : IDisposable
{
    private readonly AppSettings settings;
    private readonly object sync = new();
    private readonly Dictionary<string, ComparableRun> comparableRuns = new(StringComparer.Ordinal);
    private readonly long origin = Stopwatch.GetTimestamp();
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long revision;
    private long deferredForCapacity;
    private TimeSpan spacing;
    private TimeSpan nextStart;
    private TimeSpan? lastThrottle;
    private int successfulSinceThrottle;
    private int limit;
    private int active;
    private bool disposed;

    public TextRequestLimiter(AppSettings settings)
    {
        this.settings = settings;
        limit = settings.TextConcurrency;
        settings.TextConcurrencyChanged += ConcurrencyChanged;
    }

    private TimeSpan Now => Stopwatch.GetElapsedTime(origin);

    public async Task<IDisposable> AcquireAsync(CancellationToken ct)
    {
        var countedCapacityWait = false;
        while (true)
        {
            Task? wait = null;
            TimeSpan delay = default;
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (ct.IsCancellationRequested) throw new TextRequestNotSentException(ct);
                if (active < limit)
                {
                    var now = Now;
                    delay = nextStart - now;
                    if (delay <= TimeSpan.Zero)
                    {
                        nextStart = now + spacing;
                        active++;
                        return new Lease(this);
                    }
                }
                else
                {
                    if (!countedCapacityWait) { deferredForCapacity++; countedCapacityWait = true; }
                    wait = changed.Task;
                }
            }
            try
            {
                if (wait is null) await Task.Delay(delay, ct).ConfigureAwait(false);
                else await wait.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw new TextRequestNotSentException(ct); }
        }
    }

    public void OnThrottle(TextThrottle throttle)
    {
        lock (sync)
        {
            if (throttle == TextThrottle.QuotaExhausted) return;
            revision++;
            comparableRuns.Clear();
            successfulSinceThrottle = 0;
            var now = Now;
            lastThrottle = now;
            if (throttle == TextThrottle.Concurrency)
            {
                limit = Math.Max(1, Math.Min(limit - 1, (int)Math.Ceiling(limit * .75)));
            }
            else
            {
                spacing = TimeSpan.FromMilliseconds(Math.Clamp(spacing.TotalMilliseconds * 2, 100, 2000));
                nextStart = now + spacing;
            }
            SignalChange();
        }
    }

    public void OnSuccess()
    {
        lock (sync)
        {
            if (spacing == TimeSpan.Zero || ++successfulSinceThrottle < 24
                || lastThrottle is { } last && Now - last < TimeSpan.FromSeconds(15)) return;
            spacing = spacing <= TimeSpan.FromMilliseconds(100) ? TimeSpan.Zero : spacing / 2;
            successfulSinceThrottle = 0;
            revision++;
            comparableRuns.Clear();
        }
    }

    public TextWorkloadSample StartWorkload()
    {
        lock (sync) return new(revision, limit, deferredForCapacity);
    }

    public void CompleteWorkload(string group, int extractionCount, TimeSpan elapsed, TextWorkloadSample start)
    {
        lock (sync)
        {
            var ceiling = settings.TextConcurrency < AppSettings.DefaultTextConcurrency
                ? settings.TextConcurrency : AppSettings.MaxTextConcurrency;
            if (disposed || start.Revision != revision || start.Concurrency != limit
                || extractionCount < limit || start.CapacityWaits == deferredForCapacity && extractionCount == limit
                || elapsed <= TimeSpan.Zero || elapsed > TimeSpan.FromHours(6)
                || lastThrottle is { } last && Now - last < TimeSpan.FromSeconds(30)) return;
            var previous = comparableRuns.GetValueOrDefault(group);
            if (previous is { BeforeIncrease: true })
            {
                if (elapsed > previous.Elapsed * 1.2)
                {
                    limit = previous.Concurrency;
                    comparableRuns.Remove(group);
                    revision++;
                    SignalChange();
                    return;
                }
                comparableRuns[group] = new(limit, elapsed, false);
                return;
            }
            // Probe only after two end-to-end observations agree at this concurrency.
            if (limit < ceiling && previous is not null && previous.Concurrency == limit
                && elapsed <= previous.Elapsed * 1.25 && previous.Elapsed <= elapsed * 1.25)
            {
                var baseline = (previous.Elapsed + elapsed) / 2;
                comparableRuns.Clear();
                comparableRuns[group] = new(limit, baseline, true);
                limit = Math.Min(ceiling, limit + 2);
                revision++;
                SignalChange();
                return;
            }
            if (comparableRuns.Count >= 64) comparableRuns.Clear();
            comparableRuns[group] = new(limit, elapsed, false);
        }
    }

    private void ConcurrencyChanged(object? sender, EventArgs args)
    {
        lock (sync)
        {
            limit = settings.TextConcurrency;
            comparableRuns.Clear();
            spacing = TimeSpan.Zero;
            nextStart = TimeSpan.Zero;
            lastThrottle = null;
            successfulSinceThrottle = 0;
            revision++;
            SignalChange();
        }
    }

    private void Release()
    {
        lock (sync)
        {
            active--;
            SignalChange();
        }
    }

    private void SignalChange()
    {
        var old = changed;
        changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        old.TrySetResult();
    }

    public void Dispose()
    {
        settings.TextConcurrencyChanged -= ConcurrencyChanged;
        lock (sync)
        {
            disposed = true;
            SignalChange();
        }
    }

    private sealed class Lease(TextRequestLimiter limiter) : IDisposable
    {
        private TextRequestLimiter? owner = limiter;
        public void Dispose() => Interlocked.Exchange(ref owner, null)?.Release();
    }

    private sealed record ComparableRun(int Concurrency, TimeSpan Elapsed, bool BeforeIncrease);
}

internal enum TextThrottle { Frequency, Concurrency, QuotaExhausted }
internal readonly record struct TextWorkloadSample(long Revision, int Concurrency, long CapacityWaits);

internal sealed class TextRequestNotSentException(CancellationToken ct)
    : OperationCanceledException("文字请求在发送前已取消", ct);
