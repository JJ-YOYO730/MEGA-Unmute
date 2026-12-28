namespace MeetingAudioAgent.App.Capture;

/// <summary>One app launch. Manual readiness, automatic monitoring and registration have different start points.</summary>
internal sealed class CaptureStartup(RecordingCaptureController capture, Action<string> mark)
{
    private readonly TaskCompletionSource<bool> _library = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _warmup;
    private volatile bool _aborted;

    // Called on the startup dispatcher before creating the window. No automatic
    // monitoring, screening or registration is allowed during this preparation.
    internal void WarmUp()
    {
        if (_aborted || _warmup is not null) return;
        capture.RegistrationReady = _library.Task;
        _warmup = StartOnWorker(startMonitoring: false);
    }

    internal async Task<bool> BindLibraryAsync(Task<bool> initialization)
    {
        capture.RegistrationReady = _library.Task;
        var ready = false;
        try
        {
            ready = await initialization.ConfigureAwait(false);
            return ready;
        }
        finally
        {
            // A failed or canceled load still propagates to the window. The journal
            // worker sees false and keeps each file pending for a subsequent launch.
            _library.TrySetResult(ready);
        }
    }

    internal async Task ActivateAsync()
    {
        if (_aborted) return;
        if (_warmup is null)
        {
            await StartOnWorker(startMonitoring: true).ConfigureAwait(false);
            return;
        }
        // Resume on the window dispatcher so an exit already requested there wins.
        await _warmup;
        if (!_aborted) await capture.InitializeAsync().ConfigureAwait(false);
    }

    private Task StartOnWorker(bool startMonitoring) => Task.Run(async () =>
    {
        if (_aborted) return;
        await capture.InitializeAsync(startMonitoring).ConfigureAwait(false);
        if (!_aborted && capture.Current is { CanStart: true } or { IsRecording: true })
            mark("recorder-ready");
    });

    // Only called once exit is confirmed (or startup has failed). DisposeAsync sets
    // the closing flag and cancels monitoring synchronously, then returns the same
    // sealing task to the session-ending, normal exit and service disposal paths.
    internal Task Abort()
    {
        _aborted = true;
        var closing = capture.DisposeAsync().AsTask();
        _library.TrySetResult(false);
        return closing;
    }

    internal async Task DrainAsync()
    {
        var closing = Abort();
        if (_warmup is not null)
        {
            // The window might never have been constructed to observe a warmup failure.
            try { await _warmup.ConfigureAwait(false); }
            catch (Exception error) { System.Diagnostics.Debug.WriteLine(error); }
        }
        await closing.ConfigureAwait(false);
    }
}
