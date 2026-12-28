using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MeetingAudioAgent.App.Presentation;

/// <summary>
/// Hosts one bundled web page (embedded resources under <c>web/</c>) in a window-based WebView2.
/// The page calls C# through <c>bridge.call(method, args)</c>; C# pushes state with <see cref="Push"/>.
/// No network access: every request outside the bundled assets is refused.
/// </summary>
internal sealed class WebSurface : IDisposable
{
    internal const string Origin = "https://app.invalid/";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private const string Policy = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    private readonly Grid _host;
    private readonly string _profilePath;
    private readonly string _page;
    private readonly Func<string, JsonElement, Task<object?>> _handle;
    private WebView2? _view;
    private bool _deferredStart;
    private bool _memoryTargetSupported = true;
    private Window? _owner;
    private bool _recovering;
    private readonly Queue<DateTimeOffset> _reloads = new();
    private bool _ready;
    private bool _disposed;
    private readonly Queue<string> _pending = new();

    /// <summary>Raised when the page reports it has loaded and wired its bridge.</summary>
    public event EventHandler? PageReady;
    // The parent view can become visible before the host grid or the browser.
    // A reused page does not send "ready" a second time.
    public event EventHandler? PageEntered;

    internal void ShowContent(bool visible)
    {
        if (!_disposed && _view is { } view)
            view.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
    }

    /// <summary>Set when the page cannot be loaded or the browser process exits.</summary>
    public string? FailureReason { get; private set; }
    public event EventHandler? Failed;

    public WebSurface(Grid host, string profilePath, string page, Func<string, JsonElement, Task<object?>> handle)
    {
        _host = host; _profilePath = profilePath; _page = page; _handle = handle;
        // Let the WPF control apply its visibility to the WebView2 controller before suspending it.
        host.IsVisibleChanged += OnVisibilityChanged;
    }

    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => QueueVisibilityUpdate();

    private void OnOwnerStateChanged(object? sender, EventArgs e) => QueueVisibilityUpdate();

    private void QueueVisibilityUpdate()
    {
        if (_disposed || _host.Dispatcher.HasShutdownStarted) return;
        _host.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_disposed) return;
            if (_deferredStart && _host.IsVisible) _ = StartAsync();
            else _ = UpdateSuspensionAsync();
        }));
    }

    public bool IsReady => _ready;
    internal CoreWebView2Environment? BrowserEnvironment => _view?.CoreWebView2?.Environment;
    internal bool IsSuspended => _view?.CoreWebView2?.IsSuspended == true;

    public async Task StartAsync(CoreWebView2Environment? environment = null)
    {
        if (_view is not null || _disposed || FailureReason is not null) return;
        // Avoid creating a hidden browser during startup. The list and follow-up
        // pages both publish current state in PageReady, including a pending focus.
        if (environment is null && !_host.IsVisible && _page is "recordings.html" or "followups.html")
        {
            _deferredStart = true;
            return;
        }
        _deferredStart = false;
        try
        {
            _view = new WebView2
            {
                DefaultBackgroundColor = AppearanceResources.WebBackground,
                CreationProperties = new CoreWebView2CreationProperties { UserDataFolder = _profilePath, AdditionalBrowserArguments = "--disable-background-networking" }
            };
            AutomationProperties.SetName(_view, $"{App.ProductName} 页面");
            _host.Children.Add(_view);
            await _view.EnsureCoreWebView2Async(environment);
            if (_disposed) return;
            var browser = _view.CoreWebView2;
            _owner = Window.GetWindow(_host);
            if (_owner is not null) _owner.StateChanged += OnOwnerStateChanged;
            AppearanceResources.Changed += ApplyAppearance;
            ApplyAppearance();
            var settings = browser.Settings;
            settings.AreHostObjectsAllowed = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDefaultScriptDialogsEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.IsBuiltInErrorPageEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            if (_page == "settings.html")
            {
                settings.IsPasswordAutosaveEnabled = false;
                settings.IsGeneralAutofillEnabled = false;
            }
#if !DEBUG
            settings.AreDevToolsEnabled = false;
#endif
            browser.NavigationStarting += (_, args) => args.Cancel = !args.Uri.StartsWith(Origin, StringComparison.Ordinal);
            browser.NewWindowRequested += (_, args) => args.Handled = true;
            browser.DownloadStarting += (_, args) => { args.Cancel = true; args.Handled = true; };
            browser.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            browser.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            browser.WebResourceRequested += Serve;
            browser.WebMessageReceived += Receive;
            browser.ProcessFailed += (_, args) =>
            {
                if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                    _ = RecoverAsync(browser, args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive);
                else if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
                    _host.Dispatcher.BeginInvoke(() => Fail(args.ProcessFailedKind.ToString()));
            };
            browser.Navigate(Origin + _page);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Fail(error.Message);
        }
    }

    private async Task RecoverAsync(CoreWebView2 browser, bool unresponsive)
    {
        if (_recovering || _disposed) return;
        _recovering = true;
        try
        {
            if (unresponsive)
            {
                var probe = browser.ExecuteScriptAsync("1");
                if (await Task.WhenAny(probe, Task.Delay(5000)) == probe) { await probe; return; }
                _ = probe.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            if (_disposed) return;
            var now = DateTimeOffset.UtcNow;
            while (_reloads.TryPeek(out var time) && now - time >= TimeSpan.FromSeconds(60)) _reloads.Dequeue();
            if (_reloads.Count >= 2) { Fail("页面无响应，可重新打开"); return; }
            _reloads.Enqueue(now); _ready = false; browser.Reload();
        }
        catch (Exception error) { if (!_disposed) Fail(error.Message); }
        finally { _recovering = false; }
    }

    private void Fail(string reason)
    {
        if (_disposed || FailureReason is not null) return;
        FailureReason = reason;
        Log("surface failed: " + reason);
        AppLog.RecordSupportEvent(Diagnostics.SupportEventSource.WebSurface);
        Debug.WriteLine("Web surface unavailable: " + reason);
        Release();
        Failed?.Invoke(this, EventArgs.Empty);
    }

    private void Serve(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        var environment = _view!.CoreWebView2.Environment;
        var uri = args.Request.Uri;
        if (args.Request.Method != "GET" || !uri.StartsWith(Origin, StringComparison.Ordinal))
        {
            args.Response = environment.CreateWebResourceResponse(null, 403, "Blocked", "");
            return;
        }
        var name = uri[Origin.Length..].Split('?', '#')[0];
        var stream = name.Length == 0 || name.Contains("..", StringComparison.Ordinal) ? null : OpenAsset(name);
        if (stream is null)
        {
            args.Response = environment.CreateWebResourceResponse(null, 404, "Not Found", "");
            return;
        }
        var type = Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".png" => "image/png",
            ".svg" => "image/svg+xml",
            ".woff2" => "font/woff2",
            ".ttf" => "font/ttf",
            _ => "application/octet-stream"
        };
        args.Response = environment.CreateWebResourceResponse(stream, 200, "OK",
            $"Content-Type: {type}\r\nContent-Security-Policy: {Policy}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff");
    }

    internal static Stream? OpenAsset(string name) => name is "NotoSansSC-Regular.ttf" or "NotoSansSC-SemiBold.ttf" or "AppIconAbout.png" or "AppIconBig.png" or "AppIconSmall.png"
        ? System.Windows.Application.GetResourceStream(new Uri($"pack://application:,,,/Resources/{name}"))?.Stream
        : typeof(WebSurface).Assembly.GetManifestResourceStream("web/" + name);

    private async void Receive(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_disposed || !args.Source.StartsWith(Origin, StringComparison.Ordinal)) return;
        string? id = null;
        try
        {
            using var message = JsonDocument.Parse(args.WebMessageAsJson);
            var root = message.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("method", out var methodElement)) return;
            id = root.TryGetProperty("id", out var idElement) ? idElement.ToString() : null;
            var method = methodElement.GetString() ?? "";
            var parameters = root.TryGetProperty("args", out var a) ? a.Clone() : default;
            if (method == "log")
            {
                Log("page: " + (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("text", out var t) ? t.GetString() : ""));
                return;
            }
            if (method == "ready")
            {
                _ready = true;
                while (_pending.TryDequeue(out var queued)) _view?.CoreWebView2.PostWebMessageAsJson(queued);
                Reply(id, true, null, null);
                PageReady?.Invoke(this, EventArgs.Empty);
                if (!_host.IsVisible || _owner?.WindowState == WindowState.Minimized) QueueVisibilityUpdate();
                return;
            }
            if (method == "shell-command-palette")
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (!_disposed && _host.IsVisible && Window.GetWindow(_host) is MainWindow window)
                    window.OpenCommandPalette(() => { if (_host.IsVisible) Focus(); });
                return;
            }
            if (method == "shell-toast")
            {
                var decision = parameters.GetProperty("undo").GetBoolean()
                    ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
                if (_host.IsVisible && Window.GetWindow(_host) is MainWindow owner)
                {
                    var tone = parameters.GetProperty("tone").GetString() switch
                    {
                        "error" => StatusTone.Error, "warn" or "warning" => StatusTone.Warning,
                        "success" => StatusTone.Success, _ => StatusTone.Info
                    };
                    owner.SetStatus(parameters.GetProperty("text").GetString() ?? "", tone, webDecision: decision);
                    Reply(id, true, decision is not null && await decision.Task, null);
                }
                else Reply(id, true, false, null);
                return;
            }
            var result = await _handle(method, parameters);
            Reply(id, true, result, null);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log("call failed: " + error);
            AppLog.RecordSupportEvent(Diagnostics.SupportEventSource.WebRequest, error);
            Reply(id, false, null, error.Message);
        }
    }

    private void Reply(string? id, bool ok, object? result, string? error)
    {
        if (id is null || _view?.CoreWebView2 is not { } browser || _disposed) return;
        browser.PostWebMessageAsJson(JsonSerializer.Serialize(new { id, ok, result, error }, Json));
    }

    internal void Log(string text)
    {
        AppLog.Enqueue(Path.Combine(_profilePath, "..", "web-ui.log"), text);
    }

    /// <summary>Send an event to the page; queued until the page is ready.</summary>
    public void Push(string name, object data)
    {
        if (_disposed) return;
        var json = JsonSerializer.Serialize(new { @event = name, data }, Json);
        if (!_ready || _view?.CoreWebView2 is null) { if (_pending.Count < 16) _pending.Enqueue(json); return; }
        _view.CoreWebView2.PostWebMessageAsJson(json);
    }

    private void ApplyAppearance()
    {
        if (_disposed || _view?.CoreWebView2 is not { } browser) return;
        try
        {
            _view.DefaultBackgroundColor = AppearanceResources.WebBackground;
            var scheme = AppearanceResources.DarkCaption
                ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
            // This profile is private to Unmute. Use the host palette, including when the OS
            // changes appearance while a page is hidden. CSS forced-colors remains independent.
            if (browser.Profile.PreferredColorScheme != scheme)
                browser.Profile.PreferredColorScheme = scheme;
        }
        catch (Exception error) when (error is NotImplementedException or NotSupportedException
            or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Debug.WriteLine("Web surface uses its default theme: " + error.Message);
        }
    }

    private async Task UpdateSuspensionAsync()
    {
        // Hidden pages stop rendering and timers; WebView2 resumes on its own when made visible again.
        if (_disposed || _view?.CoreWebView2 is not { } browser) return;
        var inactive = !_host.IsVisible || _owner?.WindowState == WindowState.Minimized;
        if (_memoryTargetSupported)
        {
            try
            {
                browser.MemoryUsageTargetLevel = inactive
                    ? CoreWebView2MemoryUsageTargetLevel.Low : CoreWebView2MemoryUsageTargetLevel.Normal;
            }
            catch (Exception error) when (error is NotImplementedException or NotSupportedException
                or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                // Older runtimes can still suspend and resume without the memory hint.
                _memoryTargetSupported = false;
            }
        }
        try
        {
            if (!_host.IsVisible)
            {
                if (!_ready || browser.IsSuspended) return;
                await browser.TrySuspendAsync();
                if (_disposed || _view?.CoreWebView2 != browser) return;
                // The page may have been shown again while suspending; never leave a visible page frozen.
                if (_host.IsVisible && browser.IsSuspended) browser.Resume();
            }
            else if (!inactive)
            {
                if (browser.IsSuspended) browser.Resume();
                if (_ready && _host.IsVisible)
                {
                    Push("page-enter", new { });
                    PageEntered?.Invoke(this, EventArgs.Empty);
                }
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Debug.WriteLine("Web surface suspension skipped: " + error.Message);
        }
    }

    public void Focus() => _view?.Focus();

    /// <summary>Diagnostics: run a script in the page and return its JSON result.</summary>
    internal Task<string> EvalAsync(string script)
    {
        if (_view?.CoreWebView2 is not { } browser) return Task.FromResult("null");
        if (browser.IsSuspended && _host.IsVisible) browser.Resume();
        return browser.ExecuteScriptAsync(script);
    }

    /// <summary>Diagnostics: move the WebView pointer without moving the desktop pointer.</summary>
    internal Task MovePointerAsync(double x, double y) =>
        DispatchBrowserInputAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y });

#if UI_TESTS
    internal bool ContentIsInteractive => _view is
        { IsVisible: true, IsEnabled: true, IsHitTestVisible: true, ActualWidth: > 0, ActualHeight: > 0 };

    internal async Task DragPointerAsync(double start, double target, double y)
    {
        await MovePointerAsync(start, y);
        await DispatchBrowserInputAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x = start, y, button = "left", buttons = 1, clickCount = 1 });
        for (var i = 1; i <= 12; i++)
        {
            var x = start + (target - start) * i / 12;
            await DispatchBrowserInputAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y, button = "left", buttons = 1 });
            await Task.Delay(16);
        }
        await DispatchBrowserInputAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x = target, y, button = "left", clickCount = 1 });
    }

    internal async Task ClickPointerAsync(double x, double y)
    {
        await MovePointerAsync(x, y);
        await DispatchBrowserInputAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", clickCount = 1 });
        await DispatchBrowserInputAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", clickCount = 1 });
    }
#endif

    internal async Task PressTabAsync()
    {
        await DispatchBrowserInputAsync("Input.dispatchKeyEvent", new { type = "keyDown", key = "Tab", code = "Tab", windowsVirtualKeyCode = 9 });
        await DispatchBrowserInputAsync("Input.dispatchKeyEvent", new { type = "keyUp", key = "Tab", code = "Tab", windowsVirtualKeyCode = 9 });
    }

    internal async Task PressControlKAsync()
    {
        await DispatchBrowserInputAsync("Input.dispatchKeyEvent", new { type = "rawKeyDown", key = "k", code = "KeyK", windowsVirtualKeyCode = 75, modifiers = 2 });
        await DispatchBrowserInputAsync("Input.dispatchKeyEvent", new { type = "keyUp", key = "k", code = "KeyK", windowsVirtualKeyCode = 75, modifiers = 2 });
    }

    private Task DispatchBrowserInputAsync(string method, object parameters) =>
        (_view?.CoreWebView2 ?? throw new InvalidOperationException("WebView2 is not ready."))
            .CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(parameters, Json));

    /// <summary>Diagnostics: save what the page currently shows.</summary>
    internal async Task CaptureAsync(string path)
    {
        // A hidden (suspended) page never finishes a capture; skip it instead of waiting forever.
        if (_view?.CoreWebView2 is not { } browser || !_host.IsVisible) return;
        if (browser.IsSuspended) browser.Resume();
        using var buffer = new MemoryStream();
        var capture = browser.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, buffer);
        if (await Task.WhenAny(capture, Task.Delay(10000)) != capture) return;
        await capture;
        await File.WriteAllBytesAsync(path, buffer.ToArray());
    }

    private void Release()
    {
        AppearanceResources.Changed -= ApplyAppearance;
        if (_owner is not null) _owner.StateChanged -= OnOwnerStateChanged;
        _owner = null;
        _pending.Clear();
        if (_view is not { } view) return;
        _view = null; _ready = false;
        _host.Children.Remove(view);
        view.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.IsVisibleChanged -= OnVisibilityChanged;
        Release();
    }
}
