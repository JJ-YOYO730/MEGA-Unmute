using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Domain;
using Forms = System.Windows.Forms;
using Button = System.Windows.Controls.Button;
using Point = System.Windows.Point;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace MeetingAudioAgent.App.Views;

internal enum PipFloatState { Idle, Recording, Processing, Ready, Attention, Quiet }
internal enum PipCommand { Capture, Mark, Recent, Hide, Presentation, Main, Settings, CompletePromise, Letter }
/// <summary>What Pip's panel shows under the record buttons: the next promise, a waiting weekly letter, one small remark.</summary>
internal sealed record PipPanelNotes(string? PromiseTitle = null, string? PromiseDue = null, bool Letter = false, string? Remark = null);
internal readonly record struct PipCommandResult(string? Feedback, bool Marked = false);
internal sealed record PipDisplay(PipFloatState State, string Label, bool CanStart = false,
    DateTimeOffset? RecordingSince = null, ProcessingEstimate? Progress = null, string? Summary = null, bool HasRecent = false,
    bool Silent = false, RecordingLevel Level = default, Guid? BubbleVersion = null, bool Busy = false, bool ProcessingJob = false,
    bool Backlog = false);

public partial class PipFloatWindow : Window
{
    private readonly PipLocalData local;
    private readonly Func<PipCommand, Task<PipCommandResult>> run;
    private readonly DispatcherTimer tick = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer blink = new(DispatcherPriority.Background);
    private readonly DispatcherTimer celebration = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(760) };
    private PipDisplay display = new(PipFloatState.Idle, "空闲");
    private PipDock dock;
    private IntPtr handle;
    private bool hover, panel, dragging, busy, celebrating;
    private (Guid? Version, bool Allowed) bubbleReceipt;
    private Point? dragOrigin;

    internal PipFloatWindow(PipLocalData local, Func<PipCommand, Task<PipCommandResult>> run)
    {
        this.local = local;
        this.run = run;
        dock = local.ReadDock();
        InitializeComponent();
        tick.Tick += (_, _) => { UpdateBadge(); UpdateRecordingMood(); };
        blink.Tick += (_, _) => { blink.Stop(); RefreshMood(); if (CanBlink) Avatar.SetEyesClosed(!Avatar.EyesClosed); UpdateTimers(); };
        celebration.Tick += (_, _) => FinishCelebration();
        IsVisibleChanged += (_, _) => RefreshMotion();
        StateChanged += (_, _) => RefreshMotion();
        AppearanceResources.Changed += RefreshMotion;
        MouseEnter += (_, _) => { hover = true; Arrange(); };
        MouseLeave += (_, _) => { hover = false; Avatar.Look(null, CanAnimate && display.State != PipFloatState.Quiet); Arrange(); };
        MouseMove += (_, e) =>
        {
            if (CanAnimate && !dragging && display.State != PipFloatState.Quiet) Avatar.Look(e.GetPosition(Avatar.Body), true);
        };
        PipButton.PreviewMouseLeftButtonDown += PipButton_Down;
        PipButton.PreviewMouseLeftButtonUp += (_, _) => dragOrigin = null;
        PipButton.PreviewMouseMove += PipButton_Move;
        // A second click within the system double-click time is a "pat": undo the first toggle and play a small motion.
        _clickTimer.Interval = TimeSpan.FromMilliseconds(System.Windows.Forms.SystemInformation.DoubleClickTime);
        _clickTimer.Tick += (_, _) => { _clickTimer.Stop(); TogglePanel(); };
        PipButton.Click += (_, _) =>
        {
            // Closing an open panel is immediate; otherwise wait one double-click interval so a quick second click is a pat.
            if (panel) { _clickTimer.Stop(); TogglePanel(); return; }
            if (_clickTimer.IsEnabled) { _clickTimer.Stop(); Pat(); return; }
            _clickTimer.Start();
        };
        PreviewMouseRightButtonUp += (_, e) => { e.Handled = true; TogglePanel(menu: true); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; ClosePanel(); } };
        Deactivated += (_, _) => ClosePanel();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(Arrange));
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DisplaySettingsChanged;
        Closed += (_, _) =>
        {
            tick.Stop();
            blink.Stop();
            celebration.Stop();
            AppearanceResources.Changed -= RefreshMotion;
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplaySettingsChanged;
        };
    }

    internal PipFloatState CurrentState => display.State;
    internal FrameworkElement SnapshotVisual => Frame;
    internal TimeSpan? BlinkInterval => blink.IsEnabled ? blink.Interval : null;
    private bool OnScreen => IsVisible && WindowState != WindowState.Minimized;
    private bool CanAnimate => OnScreen && !display.Silent && TryFindResource("Motion.Enabled") is true && !AppearanceResources.IsHighContrastActive;
    private bool CanBlink => CanAnimate && display.State == PipFloatState.Idle && !panel && !celebrating && !dragging;

    private void DisplaySettingsChanged(object? sender, EventArgs e) => _ = Dispatcher.BeginInvoke(() =>
    {
        if (IsVisible) Arrange();
    });

    internal void Present(PipDisplay next)
    {
        // Anything above the lowest level, or a new recording, counts as "heard" for the listening pose.
        if (next.State == PipFloatState.Recording
            && (next.Level > RecordingLevel.Low || display.State != PipFloatState.Recording || next.RecordingSince != display.RecordingSince))
            lastHeard = DateTimeOffset.UtcNow;
        var changed = next != display;
        var newPose = next.State != display.State;
        var silenceChanged = next.Silent != display.Silent;
        var levelOnly = changed && IsVisible && (display with { Level = next.Level }) == next;
        display = next;
        if (!changed && IsVisible) return;
        if (levelOnly)
        {
            if (CanAnimate) Avatar.SetLevel(next.Level);
            UpdateRecordingMood();
            return;
        }
        if (newPose) { celebration.Stop(); celebrating = false; }
        if (next.Silent) { panel = hover = false; Avatar.Stop(); }
        if (next.State == PipFloatState.Quiet)
        {
            UpdateTimers();
            if (!IsVisible) return;
            if (!CanAnimate) { Conceal(); return; }
            panel = hover = false;
            Avatar.Pose(next.State, true, dock.Left);
            Render();
            Arrange();
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(120)) { BeginTime = TimeSpan.FromMilliseconds(300) };
            fade.Completed += (_, _) => { if (display.State == PipFloatState.Quiet) Conceal(); };
            Frame.BeginAnimation(OpacityProperty, fade);
            return;
        }
        var showing = !IsVisible;
        Frame.BeginAnimation(OpacityProperty, null);
        Render();
        if (showing)
        {
            handle = new WindowInteropHelper(this).EnsureHandle();
            Arrange();
            Show();
        }
        RefreshMood(animate: false);
        if (showing || newPose || silenceChanged)
            Avatar.Pose(next.State, CanAnimate && newPose, dock.Left, CanAnimate ? next.Level : default);
        else if (CanAnimate && next.State == PipFloatState.Recording) Avatar.SetLevel(next.Level);
        Arrange();
        UpdateTimers();
        UpdateRecordingMood();
        if (next is { State: PipFloatState.Idle, Silent: false } && OnScreen && !celebrating)
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            if (local.TryOnce("greet", today)) Avatar.Stretch(CanAnimate);
            else if (today.Day == 1 && local.TryOnce("page", today)) Avatar.FlipPage(CanAnimate);
        }
    }

    private DateTimeOffset lastHeard = DateTimeOffset.UtcNow;
    internal static readonly TimeSpan ListeningAfter = TimeSpan.FromSeconds(30);

    /// <summary>UI checks: pretend nothing has been heard for a minute.</summary>
    internal void SimulateSilenceForTesting() { lastHeard = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1); UpdateRecordingMood(); }

    /// <summary>During a recording: notebook lines and headset slip for long meetings, and the listening pose after 30 s of near silence.</summary>
    private void UpdateRecordingMood()
    {
        if (display.State != PipFloatState.Recording || display.Silent) return;
        var now = DateTimeOffset.UtcNow;
        var elapsed = display.RecordingSince is { } start ? now - start : TimeSpan.Zero;
        Avatar.SetMeetingLength(elapsed, CanAnimate);
        Avatar.SetListening(elapsed >= ListeningAfter && now - lastHeard >= ListeningAfter, CanAnimate);
    }

    /// <summary>One wave when the main window is closed in the evening (from 18:00), once a day.</summary>
    internal void Farewell()
    {
        if (OnScreen && !celebrating && display.State == PipFloatState.Idle && DateTime.Now.Hour >= 18
            && local.TryOnce("wave", DateOnly.FromDateTime(DateTime.Now)))
            Avatar.Wave(CanAnimate);
    }

    internal void Conceal()
    {
        panel = hover = false;
        if (IsVisible) Hide();
    }

    private DateOnly _lastPat;
    private bool _yawn;
    private readonly DispatcherTimer _clickTimer = new(DispatcherPriority.Input);

    /// <summary>Night drowsiness, the backlog look and the day's accessories; cheap enough for every blink.</summary>
    private void RefreshMood(bool animate = true)
    {
        var now = DateTime.Now;
        Avatar.SetAccessories(PipMilestones.AccessoriesOn(DateOnly.FromDateTime(now), birthday));
        Avatar.SetMood(PipCalendar.IsLateHour(TimeOnly.FromDateTime(now)), display.Backlog, display.State, animate && CanAnimate);
    }

    /// <summary>A single nod when the last due follow-up is cleared.</summary>
    internal void Acknowledge()
    {
        if (OnScreen && !celebrating && display.State is PipFloatState.Idle or PipFloatState.Attention) Avatar.NodOnce(CanAnimate);
    }

    private DateOnly? birthday;
    /// <summary>Set from the Me card; the party hat appears on that day.</summary>
    internal void SetBirthday(DateOnly? day) { birthday = day; RefreshMood(animate: false); }

    private bool _halo;
    private void SetRecordingHalo(bool on)
    {
        if (_halo == on) return;
        _halo = on;
        var effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = on ? System.Windows.Media.Color.FromRgb(0xE5, 0x48, 0x4D) : System.Windows.Media.Color.FromRgb(0x0B, 0x1A, 0x33),
            BlurRadius = on ? 18 : 10, ShadowDepth = on ? 0 : 3, Direction = 270, Opacity = on ? .7 : .32
        };
        Avatar.Effect = effect;
        RecordingRing.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        RecordingRing.BeginAnimation(OpacityProperty, null);
        if (on && CanAnimate)
        {
            var pulse = new DoubleAnimation(.35, .9, TimeSpan.FromMilliseconds(800)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
            effect.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, pulse);
            RecordingRing.BeginAnimation(OpacityProperty,
                new DoubleAnimation(1, .45, TimeSpan.FromMilliseconds(1100)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        }
    }

    private void Pat()
    {
        if (!OnScreen || dragging || display.Silent) return;
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (_lastPat != today && display.State is PipFloatState.Idle or PipFloatState.Attention)
        {
            _lastPat = today;
            Celebrate();
            return;
        }
        Avatar.Jot(CanAnimate);
    }

    internal void Celebrate()
    {
        if (!OnScreen || celebrating || display.State is not (PipFloatState.Idle or PipFloatState.Attention)) return;
        celebrating = true;
        Avatar.Celebrate(CanAnimate);
        Arrange();
        celebration.Start();
        UpdateTimers();
    }

    private void FinishCelebration()
    {
        celebration.Stop();
        celebrating = false;
        Avatar.ClearCompletion();
        Arrange();
        UpdateTimers();
    }

    private void RefreshMotion()
    {
        if (!CanAnimate)
        {
            Avatar.Stop();
            Frame.BeginAnimation(OpacityProperty, null);
            if (!OnScreen) { celebration.Stop(); celebrating = false; }
            else if (display.State == PipFloatState.Quiet) { Conceal(); return; }
            Avatar.Pose(display.State, false, dock.Left);
            if (celebrating) Avatar.Celebrate(false);
        }
        else if (display.State == PipFloatState.Recording) Avatar.SetLevel(display.Level);
        UpdateTimers();
    }

    private void UpdateTimers()
    {
        tick.IsEnabled = OnScreen && (display.State == PipFloatState.Recording ||
            display is { State: PipFloatState.Processing, Progress: { StartedAtUtc: not null, ExpectedSeconds: > 0 } });
        if (!CanBlink)
        {
            blink.Stop();
            if (display.State == PipFloatState.Idle && Avatar.EyesClosed) Avatar.SetEyesClosed(false);
        }
        else if (!blink.IsEnabled)
        {
            // Mood: on a packed day Pip now and then holds a slow, sleepy blink (a small yawn).
            if (!Avatar.EyesClosed) _yawn = display.Busy && Random.Shared.NextDouble() < 0.2;
            blink.Interval = TimeSpan.FromMilliseconds(Avatar.EyesClosed ? (_yawn ? 900 : 110) : Random.Shared.Next(8000, 15001));
            blink.Start();
        }
    }

    private void Render()
    {
        StateLabel.Text = display.Label;
        AutomationProperties.SetName(PipButton, "Pip · " + display.Label);
        Avatar.Visibility = display.Silent ? Visibility.Hidden : Visibility.Visible;
        // Quiet recording keeps its status visible while the character is hidden.
        var recordingStatus = display is { State: PipFloatState.Recording, Silent: true } ? Visibility.Visible : Visibility.Collapsed;
        RecordingDot.Visibility = recordingStatus;
        SetRecordingHalo(display is { State: PipFloatState.Recording, Silent: false });
        PanelWave.Visibility = display is { State: PipFloatState.Recording, Silent: false } ? Visibility.Visible : Visibility.Collapsed;
        var showProgress = display.State == PipFloatState.Processing && (display.ProcessingJob || display.Progress is not null);
        ProgressRing.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
        // The elapsed time stays visible for the whole recording, not only in silent mode.
        BadgeFrame.Visibility = showProgress || display.State == PipFloatState.Recording ? Visibility.Visible : Visibility.Collapsed;
        PipButton.ToolTip = display.Label + (panel ? "" : " · 单击展开");
        CaptureButton.Content = display.State == PipFloatState.Recording ? "停止录音" : "开始录音";
        CaptureButton.SetResourceReference(StyleProperty, display.State == PipFloatState.Recording ? "Danger" : "Primary");
        CaptureButton.IsEnabled = display.CanStart || display.State == PipFloatState.Recording;
        MarkButton.IsEnabled = display.State == PipFloatState.Recording;
        RecentButton.IsEnabled = display.HasRecent;
        BubbleTitle.Text = "纪要好了";
        BubbleSummary.Text = display.Summary ?? "打开最近纪要";
        HoverState.Text = display.Label;
        UpdateBadge();
    }

    private void UpdateBadge()
    {
        var percent = display.Progress?.PercentAt(DateTimeOffset.UtcNow);
        if (ProgressRing.Visibility == Visibility.Visible)
        {
            ProgressArc.Visibility = percent > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (percent is > 0)
            {
                var circumference = Math.PI * (ProgressRing.Width - ProgressArc.StrokeThickness) / ProgressArc.StrokeThickness;
                var arc = circumference * percent.Value / 100;
                ProgressArc.StrokeDashArray = [arc, circumference - arc];
            }
        }
        var time = display.RecordingSince is { } start ? DateTimeOffset.UtcNow - start : TimeSpan.Zero;
        Badge.Text = display.State switch
        {
            PipFloatState.Recording => $"{Math.Max(0, (int)time.TotalMinutes):00}:{Math.Max(0, time.Seconds):00}",
            PipFloatState.Processing => percent is { } done ? $"{done}%" : "处理中",
            PipFloatState.Attention => "待处理",
            PipFloatState.Ready => "已整理",
            _ when hover => "Pip",
            _ => ""
        };
        Badge.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, display.State switch
        {
            PipFloatState.Attention => "Brush.Warning.Foreground",
            PipFloatState.Recording => "Brush.Recording.Indicator",
            _ => "Brush.Text.Secondary"
        });
    }

    private void Arrange()
    {
        if (handle == IntPtr.Zero || dragging) return;
        var compact = display.State == PipFloatState.Idle && !hover && !panel && !celebrating;
        // No automatic bubbles or hover captions: Pip stays a pure character; text lives in the tooltip and panel.
        var bubble = false;
        var hint = false;
        var width = panel || bubble ? 258 : hint ? 215 : compact ? 32 : 64;
        Width = width;
        SizeToContent = panel ? SizeToContent.Height : SizeToContent.Manual;
        if (!panel) Height = 64;
        Panel.Visibility = panel ? Visibility.Visible : Visibility.Collapsed;
        if (panel)
        {
            Frame.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "Brush.Surface");
            Frame.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "Brush.Border.Subtle");
        }
        else
        {
            Frame.Background = System.Windows.Media.Brushes.Transparent;
            Frame.BorderBrush = System.Windows.Media.Brushes.Transparent;
        }
        var bubbleVisibility = bubble ? Visibility.Visible : Visibility.Collapsed;
        if (Bubble.Visibility != bubbleVisibility)
        {
            Bubble.Visibility = bubbleVisibility;
            Avatar.RevealBubble(Bubble, bubble && CanAnimate);
        }
        HoverHint.Visibility = hint ? Visibility.Visible : Visibility.Collapsed;
        PipButton.RenderTransform = new TranslateTransform(compact && dock.Left ? -30 : 0, 0);
        if (dock.Left || width <= 64)
        {
            Header.ColumnDefinitions[0].Width = new GridLength(62);
            Header.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            System.Windows.Controls.Grid.SetColumn(PipButton, 0);
            System.Windows.Controls.Grid.SetColumn(Bubble, 1);
            System.Windows.Controls.Grid.SetColumn(HoverHint, 1);
        }
        else
        {
            Header.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            Header.ColumnDefinitions[1].Width = new GridLength(62);
            System.Windows.Controls.Grid.SetColumn(PipButton, 1);
            System.Windows.Controls.Grid.SetColumn(Bubble, 0);
            System.Windows.Controls.Grid.SetColumn(HoverHint, 0);
        }
        UpdateBadge();
        UpdateLayout();
        var screen = Forms.Screen.AllScreens.FirstOrDefault(item => item.DeviceName == dock.Display) ?? Forms.Screen.PrimaryScreen;
        if (screen is null) return;
        var rect = screen.WorkingArea;
        var scale = GetDpiForWindow(handle) / 96.0;
        if (scale <= 0) scale = 1;
        var position = SnapPosition(rect, (int)Math.Ceiling(width * scale),
            (int)Math.Ceiling((panel ? Frame.DesiredSize.Height : 64) * scale), dock);
        SetWindowPos(handle, IntPtr.Zero, position.X, position.Y, 0, 0, 0x0015);
    }

    private bool AdmitBubble(Guid version)
    {
        if (bubbleReceipt.Version == version) return bubbleReceipt.Allowed;
        bubbleReceipt = (version, local.TryShowBubble(version, DateOnly.FromDateTime(DateTime.Now)));
        if (bubbleReceipt.Allowed) Avatar.Pose(PipFloatState.Ready, CanAnimate, dock.Left);
        return bubbleReceipt.Allowed;
    }

    internal static System.Drawing.Point SnapPosition(System.Drawing.Rectangle area, int width, int height, PipDock dock)
    {
        var fraction = double.IsFinite(dock.HeightFraction) ? Math.Clamp(dock.HeightFraction, 0, 1) : 0.64;
        var top = Math.Clamp(area.Top + (int)Math.Round(Math.Max(0, area.Height - 64) * fraction),
            area.Top, Math.Max(area.Top, area.Bottom - height));
        return new(dock.Left ? area.Left : Math.Max(area.Left, area.Right - width), top);
    }

    private void PipButton_Down(object sender, MouseButtonEventArgs e) =>
        dragOrigin = PointToScreen(e.GetPosition(this));

    private void PipButton_Move(object sender, MouseEventArgs e)
    {
        if (dragOrigin is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        var current = PointToScreen(e.GetPosition(this));
        if (Math.Abs(current.X - start.X) < 6 && Math.Abs(current.Y - start.Y) < 6) return;
        e.Handled = true;
        dragOrigin = null;
        ClosePanel();
        dragging = true;
        UpdateTimers();
        PipButton.ReleaseMouseCapture();
        try { DragMove(); }
        catch (InvalidOperationException) { return; }
        finally { dragging = false; UpdateTimers(); }
        var cursor = Forms.Cursor.Position;
        var screen = Forms.Screen.FromPoint(cursor);
        var rect = screen.WorkingArea;
        var edge = cursor.X < rect.Left + rect.Width / 2;
        dock = new(screen.DeviceName, edge, Math.Clamp((cursor.Y - rect.Top - 25d) / Math.Max(1, rect.Height - 64), 0, 1));
        try { local.SaveDock(dock); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        Arrange();
    }

    internal void SetNotes(PipPanelNotes notes)
    {
        PromiseRow.Visibility = notes.PromiseTitle is null ? Visibility.Collapsed : Visibility.Visible;
        PromiseTitle.Text = notes.PromiseTitle ?? "";
        PromiseTitle.ToolTip = notes.PromiseTitle;
        PromiseDue.Text = notes.PromiseDue is null ? "" : "我答应的 · " + notes.PromiseDue;
        LetterButton.Visibility = notes.Letter ? Visibility.Visible : Visibility.Collapsed;
        RemarkText.Text = notes.Remark ?? "";
        RemarkText.Visibility = notes.Remark is null ? Visibility.Collapsed : Visibility.Visible;
        Notes.Visibility = notes.PromiseTitle is null && !notes.Letter && notes.Remark is null ? Visibility.Collapsed : Visibility.Visible;
        if (panel) Arrange();
    }

    private void TogglePanel(bool menu = false)
    {
        if (display.Silent) return;
        panel = !panel || menu;
        PanelActions.Visibility = menu ? Visibility.Collapsed : Visibility.Visible;
        MenuActions.Visibility = menu ? Visibility.Visible : Visibility.Collapsed;
        Feedback.Visibility = Visibility.Collapsed;
        Avatar.ClearMark();
        Arrange();
        UpdateTimers();
        if (panel) Activate();
    }

    private void ClosePanel()
    {
        if (!panel) return;
        panel = false;
        Avatar.ClearMark();
        Arrange();
        UpdateTimers();
    }

    private async void Bubble_Click(object sender, RoutedEventArgs e) => await ExecuteAsync(PipCommand.Recent);

    private async void Command_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<PipCommand>(tag, out var command))
            await ExecuteAsync(command);
    }

    private async Task ExecuteAsync(PipCommand command)
    {
        if (busy) return;
        busy = true;
        try
        {
            if (command is PipCommand.Recent or PipCommand.Main or PipCommand.Settings or PipCommand.Letter) ClosePanel();
            var result = await run(command);
            if (result.Marked && OnScreen && display.State == PipFloatState.Recording) Avatar.Jot(CanAnimate);
            if (result.Feedback is null || !panel || !IsVisible) return;
            Feedback.Text = result.Feedback;
            Feedback.Visibility = Visibility.Visible;
            Arrange();
        }
        finally { busy = false; }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int width, int height, uint flags);
}
