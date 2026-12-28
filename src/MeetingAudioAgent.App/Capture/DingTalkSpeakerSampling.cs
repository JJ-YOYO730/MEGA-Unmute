using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Capture;

internal sealed class DingTalkSpeakerSampling
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private const long HeartbeatMs = 400;
    private const int MaximumSamples = 96_000;
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly long _start;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private readonly List<DingTalkSpeakerSample> _samples = [];
    private int _processId;
    private int _targetVersion;
    private nint _view;
    private bool _closed;
    private PageSamplingIssue _missing = PageSamplingIssue.NoObservation;

    internal MeetingPageProvider Provider { get; }

    internal DingTalkSpeakerSampling(TimeProvider clock, long start, int processId,
        Func<int, CancellationToken, Task<DingTalkWindowReading>> read,
        MeetingPageProvider provider = MeetingPageProvider.DingTalk)
    {
        _clock = clock;
        _start = start;
        _processId = processId;
        Provider = provider;
        _worker = Task.Run(() => ReadAsync(read, _stop.Token));
    }

    internal void SetProcessId(int processId)
    {
        lock (_gate)
        {
            if (_closed || _processId == processId) return;
            _processId = processId;
            _targetVersion++;
            _view = nint.Zero;
            MarkGap(AtMs(_clock.GetTimestamp()));
        }
    }

    internal IReadOnlyList<DingTalkSpeakerSample>? Stop(out PageSamplingIssue issue)
    {
        IReadOnlyList<DingTalkSpeakerSample>? result;
        lock (_gate)
        {
            issue = _missing;
            if (_closed) return null;
            MarkGap(AtMs(_clock.GetTimestamp()));
            _closed = true;
            result = _samples.Any(sample => sample.Name is not null) ? _samples.ToArray() : null;
            if (result is not null) issue = PageSamplingIssue.Unknown;
        }
        _ = StopReaderAsync();
        return result;
    }

    private async Task ReadAsync(Func<int, CancellationToken, Task<DingTalkWindowReading>> read, CancellationToken ct)
    {
        var signals = Provider == MeetingPageProvider.WeCom ? (read.Target as MeetingPageSpeakerObserver)?.WeComSignals : null;
        using var timer = signals is null ? new PeriodicTimer(PollInterval, _clock) : null;
        try
        {
            do
            {
                int processId, targetVersion;
                lock (_gate)
                {
                    if (_closed || _samples.Count >= MaximumSamples) return;
                    processId = _processId;
                    targetVersion = _targetVersion;
                }
                if (processId == 0) { signals?.Reset(); continue; }
                var started = _clock.GetTimestamp();
                var frame = await ObserveAsync(read, processId, ct).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_closed) return;
                    if (targetVersion != _targetVersion) continue;
                    if (frame.Available && !string.IsNullOrWhiteSpace(frame.Name))
                        _missing = PageSamplingIssue.Filtered;
                    else if (frame.Available && _missing != PageSamplingIssue.Filtered)
                        _missing = PageSamplingIssue.NoName;
                    else if (_missing == PageSamplingIssue.NoObservation)
                        _missing = PageSamplingIssue.WindowUnavailable;
                    var at = AtMs(frame.FrameTimestamp ?? started);
                    var previousView = _view;
                    _view = frame.ViewHandle;
                    if (!frame.Available || previousView != nint.Zero && previousView != _view)
                    {
                        MarkGap(at);
                        continue;
                    }
                    var name = string.IsNullOrWhiteSpace(frame.Name) ? null : frame.Name.Trim();
                    Append(new(at, true, name)
                    {
                        Provider = Provider,
                        ReliableName = name is not null && frame.ReliableName,
                        NameEvidence = name is null ? MeetingNameEvidence.None : frame.NameEvidence,
                        LaneHint = name is null ? null : frame.LaneHint
                    });
                }
            } while (signals is not null
                ? await signals.WaitAsync(ct).ConfigureAwait(false)
                : await timer!.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { signals?.Reset(); }
    }

    private static async Task<DingTalkWindowReading> ObserveAsync(
        Func<int, CancellationToken, Task<DingTalkWindowReading>> read, int processId, CancellationToken ct)
    {
        try { return await read(processId, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            System.Diagnostics.Debug.WriteLine($"会议发言提示读取失败（{ex.GetType().Name}）。");
            return default;
        }
    }

    private void Append(DingTalkSpeakerSample next)
    {
        if (_samples.Count >= MaximumSamples) return;
        if (_samples.Count > 0)
        {
            var previous = _samples[^1];
            if (next.AtMs < previous.AtMs) return;
            if (next.AtMs == previous.AtMs)
            {
                _samples[^1] = next;
                return;
            }
            if (next.AtMs - previous.AtMs < HeartbeatMs && (next with { AtMs = previous.AtMs }) == previous) return;
        }
        _samples.Add(next);
    }

    private long AtMs(long timestamp) => Math.Max(0, _clock.GetElapsedTime(_start, timestamp).Ticks / TimeSpan.TicksPerMillisecond);

    private void MarkGap(long at) => Append(new(at, false, null) { Provider = Provider });

    private async Task StopReaderAsync()
    {
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await _worker.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"结束会议发言提示采样失败（{ex.GetType().Name}）。");
        }
        finally { _stop.Dispose(); }
    }
}
