using System.Drawing;
using Forms = System.Windows.Forms;

namespace MeetingAudioAgent.App.Presentation;

internal enum TrayIconState { Normal, Recording, Attention }

/// <summary>Kinds of tray balloons whose click leads somewhere. While one is shown, no other
/// tracked balloon is sent, so a click always maps to the balloon the user actually saw.</summary>
internal enum TrayBalloonKind { Generic, FollowUp, Companion }

/// <summary>Owns the notification-area icon: its image, context menu and balloon state.
/// Decisions about when to notify stay with the window.</summary>
internal sealed class TrayIconController : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private Icon? _image;
    private (TrayIconState State, bool DarkTaskbar)? _imageKey;
    private TrayBalloonKind? _balloon;
    private string? _companionCardId;

    public TrayIconController(Forms.ContextMenuStrip menu, TrayIconState initialState, bool darkTaskbar)
    {
        _notifyIcon = new Forms.NotifyIcon();
        SetState(initialState, darkTaskbar);
        _notifyIcon.Visible = true;
        _notifyIcon.ContextMenuStrip = menu;
        _notifyIcon.DoubleClick += (_, _) => DoubleClicked?.Invoke();
        _notifyIcon.BalloonTipClicked += (_, _) => OnBalloonClicked();
        _notifyIcon.BalloonTipClosed += (_, _) =>
        {
            _balloon = null;
            _companionCardId = null;
            BalloonClosed?.Invoke();
        };
    }

    public event Action? DoubleClicked;
    /// <summary>A follow-up or companion balloon was clicked; the card id is set for companion balloons.</summary>
    public event Action<TrayBalloonKind, string?>? BalloonClicked;
    public event Action? BalloonClosed;

    public Forms.ContextMenuStrip? Menu => _notifyIcon.ContextMenuStrip;
    public bool BalloonAvailable => _notifyIcon.Visible && _balloon is null;

    public void ShowBalloon(TrayBalloonKind kind, int timeoutMs, string title, string text, Forms.ToolTipIcon icon, string? companionCardId = null)
    {
        _balloon = kind;
        _companionCardId = kind == TrayBalloonKind.Companion ? companionCardId : null;
        _notifyIcon.ShowBalloonTip(timeoutMs, title, text, icon);
    }

    /// <summary>A one-off warning or error that does not block other balloons and has no click target.</summary>
    public void ShowUntrackedBalloon(int timeoutMs, string title, string text, Forms.ToolTipIcon icon) =>
        _notifyIcon.ShowBalloonTip(timeoutMs, title, text, icon);

    public void SetState(TrayIconState state, bool darkTaskbar)
    {
        var key = (state, darkTaskbar);
        if (_imageKey == key) return;
        var (file, text) = state switch
        {
            TrayIconState.Recording => ("TrayRecording.ico", $"{App.ProductName} · 录音中"),
            TrayIconState.Attention => ("TrayAttention.ico", $"{App.ProductName} · 需要处理"),
            _ => ("TrayNormal.ico", App.ProductName)
        };
        var uri = new Uri("pack://application:,,,/Resources/" + (darkTaskbar ? file.Replace(".ico", "Dark.ico") : file));
        using var stream = System.Windows.Application.GetResourceStream(uri).Stream;
        var next = new Icon(stream, Forms.SystemInformation.SmallIconSize);
        _notifyIcon.Icon = next;
        _notifyIcon.Text = text;
        _image?.Dispose();
        _image = next;
        _imageKey = key;
    }

    private void OnBalloonClicked()
    {
        // A generic "still running" balloon has no target and stays tracked until it closes.
        if (_balloon is not (TrayBalloonKind.FollowUp or TrayBalloonKind.Companion) || _balloon is not { } kind) return;
        var cardId = _companionCardId;
        _balloon = null;
        _companionCardId = null;
        BalloonClicked?.Invoke(kind, cardId);
    }

    public void Dispose()
    {
        var menu = _notifyIcon.ContextMenuStrip;
        _notifyIcon.Dispose();
        menu?.Dispose();
        _image?.Dispose();
        _image = null;
        _imageKey = null;
    }
}
