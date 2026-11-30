using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MeetingAudioAgent.App.Presentation;

internal sealed class MinutesHtmlReader(Grid host, string profilePath, Action<bool> updateVisibility) : IDisposable
{
    private WebView2CompositionControl? _view;
    private Task? _initialization;
    private Page? _page;
    private long _revision;
    private bool _unavailable;
    private bool _disposed;
    private bool _ready;
    private double _offset;

    public double? VerticalOffset => _ready ? _offset : null;
    internal CoreWebView2? ReadyBrowser => _ready ? _view?.CoreWebView2 : null;
    internal string? FailureReason { get; private set; }

    public void Show(string dataJson, double offset)
    {
        Clear();
        if (_unavailable || _disposed) return;
        var revision = ++_revision;
        var (html, policy) = MinutesReaderHtml.Render(dataJson, revision, offset);
        var address = FormattableString.Invariant($"https://minutes-reader.invalid/document/{revision}");
        _page = new Page(revision, address, Encoding.UTF8.GetBytes(html), policy);
        _ = NavigateAsync(_page);
    }

    public void Clear()
    {
        _page = null;
        SetReady(false);
    }

    private async Task NavigateAsync(Page page)
    {
        try
        {
            await (_initialization ??= InitializeAsync());
            if (_disposed || _unavailable || !ReferenceEquals(_page, page)) return;
            _view!.CoreWebView2.Navigate(page.Address);
        }
        catch (Exception error)
        {
            if (!_disposed) UseFallback(error.ToString());
        }
    }

    private async Task InitializeAsync()
    {
        host.Opacity = 0;
        host.IsHitTestVisible = false;
        _view = new WebView2CompositionControl
        {
            Focusable = false,
            CreationProperties = new CoreWebView2CreationProperties
            {
                UserDataFolder = profilePath,
                AdditionalBrowserArguments = "--disable-background-networking"
            }
        };
        AutomationProperties.SetName(_view, "会议纪要 HTML 正文");
        host.Children.Add(_view);
        await _view.EnsureCoreWebView2Async();
        if (_disposed) return;

        var browser = _view.CoreWebView2;
        var settings = browser.Settings;
        settings.AreHostObjectsAllowed = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsWebMessageEnabled = true;
        browser.NavigationStarting += (_, args) => args.Cancel = _page?.Address != args.Uri;
        browser.FrameNavigationStarting += (_, args) => args.Cancel = true;
        browser.NewWindowRequested += (_, args) => args.Handled = true;
        browser.DownloadStarting += (_, args) => { args.Cancel = true; args.Handled = true; };
        browser.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        browser.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        browser.WebResourceRequested += (_, args) =>
        {
            var environment = browser.Environment;
            args.Response = _page is { } page && page.Address == args.Request.Uri
                && args.ResourceContext == CoreWebView2WebResourceContext.Document && args.Request.Method == "GET"
                ? environment.CreateWebResourceResponse(new MemoryStream(page.Bytes, writable: false), 200, "OK",
                    $"Content-Type: text/html; charset=utf-8\r\nContent-Security-Policy: {page.Policy}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff")
                : environment.CreateWebResourceResponse(null, 403, "Blocked", "");
        };
        browser.WebMessageReceived += ReadPosition;
        browser.ProcessFailed += (_, args) =>
        {
            if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
                host.Dispatcher.BeginInvoke(() => UseFallback(args.ProcessFailedKind.ToString()), DispatcherPriority.Normal);
        };
    }

    private void ReadPosition(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        // Accept only the current local document's scroll state.
        if (_disposed || _unavailable || _page is not { } page || page.Address != args.Source) return;
        using var message = JsonDocument.Parse(args.WebMessageAsJson);
        var value = message.RootElement;
        if (value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("revision", out var revision) || revision.ValueKind != JsonValueKind.Number || !revision.TryGetInt64(out var version) || version != page.Revision
            || !value.TryGetProperty("y", out var y) || y.ValueKind != JsonValueKind.Number || !y.TryGetDouble(out var offset) || !double.IsFinite(offset) || offset < 0
            || !value.TryGetProperty("ready", out var ready) || ready.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return;
        _offset = offset;
        if (ready.GetBoolean()) SetReady(true);
    }

    private void SetReady(bool ready)
    {
        if (ready == _ready) return;
        _ready = ready;
        host.Opacity = ready ? 1 : 0;
        host.IsHitTestVisible = ready;
        if (_view is { } view) view.Focusable = ready;
        updateVisibility(ready);
    }

    private void UseFallback(string reason)
    {
        if (_disposed || _unavailable) return;
        _unavailable = true;
        FailureReason = reason;
        Debug.WriteLine($"Meeting minutes HTML reader unavailable: {reason}");
        Clear();
        ReleaseView();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _page = null;
        ReleaseView();
    }

    private void ReleaseView()
    {
        if (_view is not { } view) return;
        _view = null;
        view.Dispose();
        host.Children.Remove(view);
    }

    private sealed record Page(long Revision, string Address, byte[] Bytes, string Policy);
}
