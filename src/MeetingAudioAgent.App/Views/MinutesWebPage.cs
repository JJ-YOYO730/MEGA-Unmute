using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using MeetingAudioAgent.App.Presentation;
using Microsoft.Web.WebView2.Core;

namespace MeetingAudioAgent.App.Views;

/// <summary>Displays the bundled minutes reader and forwards requests to the main window.</summary>
internal sealed class MinutesWebPage : IDisposable
{
    private readonly Grid _host;
    private readonly WebSurface _surface;
    private object? _state;
    private bool _resetPending;
    private bool _focusFailurePending;

    public MinutesWebPage(Grid host, string profilePath, Func<string, JsonElement, Task<object?>> handle)
    {
        _host = host;
        _surface = new WebSurface(host, profilePath, "minutes.html", handle);
        _surface.PageReady += OnPageReady;
        _surface.Failed += OnFailed;
        _host.IsVisibleChanged += OnVisibilityChanged;
    }

    public event EventHandler? PageReady;
    public event EventHandler? Unavailable;

    public bool IsShown => _host.IsVisible && _surface.IsReady;
    internal bool IsSuspended => _surface.IsSuspended;
    public string? FailureReason => _surface.FailureReason;
    public Task StartAsync(CoreWebView2Environment? environment) => _surface.StartAsync(environment);
    public void Focus() => _surface.Focus();
    internal Task CaptureAsync(string path) => _surface.CaptureAsync(path);
    internal Task<string> EvalAsync(string script) => _surface.EvalAsync(script);
    internal Task PressControlKAsync() => _surface.PressControlKAsync();
    internal Task MovePointerAsync(double x, double y) => _surface.MovePointerAsync(x, y);
    internal Task PressTabAsync() => _surface.PressTabAsync();

    public void Present(object state)
    {
        _state = state;
        PushPending();
    }

    public void PlaybackState(string state, string? error = null) =>
        _surface.Push("minutes-playback", new { state, error });

    public void PresentProgress(string revision, int? progress, string? estimate, string? description)
    {
        if (IsShown) _surface.Push("minutes-progress", new { revision, progress, estimate, description });
    }

    public void SpeakerReviewPlayback(Guid lineId, string state, string? error) =>
        _surface.Push("speaker-review-playback", new { lineId, state, error });

    public void PresentSpeakerReview(string revision, object review) =>
        _surface.Push("speaker-review", new { revision, review });

    public void Notify(string text, string? tone = null) =>
        _surface.Push("toast", new { text, tone });

    public void NotifyUpdated(string revision) => _surface.Push("minutes-updated", new { revision });

    public void FocusFailure()
    {
        _focusFailurePending = true;
        PushPending();
    }

    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_host.IsVisible) PushPending();
        else
        {
            _resetPending = true;
            _focusFailurePending = false;
        }
    }

    private void OnPageReady(object? sender, EventArgs e)
    {
        PushPending();
        PageReady?.Invoke(this, EventArgs.Empty);
    }

    private void OnFailed(object? sender, EventArgs e) => Unavailable?.Invoke(this, EventArgs.Empty);

    private void PushPending()
    {
        if (!IsShown) return;
        if (_resetPending) PushReset();
        if (_state is not null) _surface.Push("minutes", _state);
        if (_focusFailurePending)
        {
            _focusFailurePending = false;
            _surface.Focus();
            _surface.Push("minutes-focus-failure", new { });
        }
    }

    private void PushReset()
    {
        _resetPending = false;
        _surface.Push("minutes-reset", new { });
    }

    public void Dispose()
    {
        _host.IsVisibleChanged -= OnVisibilityChanged;
        _surface.PageReady -= OnPageReady;
        _surface.Failed -= OnFailed;
        _surface.Dispose();
    }
}
