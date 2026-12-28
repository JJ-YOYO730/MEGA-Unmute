using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;

namespace MeetingAudioAgent.App.Views;

public partial class MeetingMinutesView : System.Windows.Controls.UserControl
{
    private AppServices? _services;
    private Func<Func<Task>, Task> _run = null!;
    private Func<Guid, Task> _transcript = null!;
    private MeetingDetail? _detail;
    internal MeetingArchiveFiles ReaderArchive { get; private set; } = new(null, null, null, null);

    private async Task<(MeetingDetail Detail, MeetingArchiveFiles Files)> ReadForDisplayAsync(Guid id)
    {
        var meetings = _services!.Meetings;
        var detail = await meetings.GetMeetingAsync(id).ConfigureAwait(false);
        return (detail, meetings.InspectArchiveFiles(detail.Meeting));
    }

    private MinutesVersion? _preview;
    private MinutesLeafEditor? _editor;
    private int _editRevision;
    private Guid _editVersionId;
    private bool _populating;
    private bool _metadataDirty;
    private long _metadataRevision;
    private DateTimeOffset? _displayedStartUtc;
    private DateTimeOffset? _displayedEndUtc;
    private bool _refreshing;
    private bool _refreshRequested;
    private long _navigation;
    private long _refreshRevision;
    private bool _saveInProgress;
    private bool _metadataSaving;
    private long _savedEditorRevision;
    private FlowDocument? _renderedDocument;
    private Guid? _renderedMeetingId;
    private Guid? _renderedVersionId;
    private string? _renderedDataJson;
    private MinutesHtmlReader? _htmlReader;
    private FlowDocument? _htmlSourceDocument;
    private readonly Dictionary<(Guid Meeting, Guid Version), double> _readingPositions = [];
    public Guid? MeetingId => _detail?.Meeting.Id;
    public string? CanonicalPlainText => _preview is null ? null : ApprovedMinutesTemplate.CurrentPlainText(_preview.Artifact);
    public bool HasUnsavedMinutesEdit => _editor is not null;
    public bool HasUnsavedChanges => _metadataDirty || _editor is not null && _editor.Revision != _savedEditorRevision;
    public MeetingMinutesView()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateHtmlReader();
        ReadingPane.IsVisibleChanged += (_, _) => { UpdateHtmlReader(); UpdatePersonalFocus(); };
        IsVisibleChanged += async (_, _) => await RefreshVisibleAsync();
        Unloaded += (_, _) => RememberReadingPosition();
    }
    public void Connect(AppServices services, Func<Func<Task>, Task> run, Func<Guid, Task> transcript)
    {
        _services = services; _run = run; _transcript = transcript;
        services.Meetings.Changed += (_, _) => Dispatcher.BeginInvoke(async () =>
        {
            if (_detail is null) return;
            _refreshRequested = true;
            await RefreshVisibleAsync();
        }, DispatcherPriority.Background);
    }

    private async Task RefreshVisibleAsync()
    {
        if (!ReaderIsVisible || !_refreshRequested || _refreshing || _detail is null) return;
        _refreshing = true;
        try
        {
            do { _refreshRequested = false; await RefreshCoreAsync(visibleOnly: true); } while (ReaderIsVisible && _refreshRequested);
        }
        catch (Exception ex) { UiFeedback.Show(MinutesNotice, "纪要状态刷新未完成：" + ex.Message, StatusTone.Error); }
        finally { _refreshing = false; }
    }
    public async Task LoadAsync(Guid meetingId)
    {
        if (_detail?.Meeting.Id == meetingId) { await RefreshAsync(); return; }
        if (_detail?.Meeting.Id != meetingId && HasUnsavedChanges && !await DangerConfirmationDialog.ConfirmAsync(this,
            "切换会议", "当前会议有尚未保存的修改。切换会议将放弃这些修改，是否继续？", "切换会议", danger: false)) return;
        RememberReadingPosition();
        var navigation = ++_navigation;
        var (detail, files) = await Task.Run(() => ReadForDisplayAsync(meetingId));
        if (navigation != _navigation) return;
        ReaderArchive = files;
        _detail = detail; _metadataDirty = false; _editor = null; EditPanel.Visibility = Visibility.Collapsed; _preview = detail.CurrentVersion;
        Metadata.Visibility = History.Visibility = Visibility.Collapsed;
        MinutesNotice.Text = "";
        Render(true); MinutesScroll.ScrollToTop();
    }
    public Task RefreshAsync() => RefreshCoreAsync(visibleOnly: false);

    private async Task RefreshCoreAsync(bool visibleOnly)
    {
        if (_detail is null) return;
        var id = _detail.Meeting.Id; var navigation = _navigation; var revision = ++_refreshRevision;
        var (detail, files) = await Task.Run(() => ReadForDisplayAsync(id));
        if (_detail?.Meeting.Id != id || navigation != _navigation || revision != _refreshRevision) return;
        if (visibleOnly && !ReaderIsVisible) { _refreshRequested = true; return; }
        var changedSpeakerScope = _detail.Source.SpeakerExclusionVersion != detail.Source.SpeakerExclusionVersion;
        var regenerated = _detail.CurrentVersion is { } previous && detail.CurrentVersion is { IsManualEdit: false } next
            && previous.Id != next.Id && _detail.Versions.All(version => version.Id != next.Id) ? previous.Id : (Guid?)null;
        ReaderArchive = files;
        _detail = detail;
        if (changedSpeakerScope)
        {
            History.Visibility = Visibility.Collapsed;
            if (_editor is not null)
                UiFeedback.Show(MinutesNotice, "发言范围已更新。结束本次编辑后，可按当前发言重新整理。", StatusTone.Warning);
        }
        Render(changedSpeakerScope);
        if (regenerated is { } priorVersion)
        {
            if (_editor is not null)
                UiFeedback.Show(MinutesNotice, "新纪要已生成。当前编辑基于历史版本，可复制草稿后结束编辑。", StatusTone.Warning);
            ReaderRegenerated?.Invoke(priorVersion);
        }
    }
    private void Render(bool reset)
    {
        if (_detail is null) return;
        var meeting = _detail.Meeting;
        MeetingTitle.Text = meeting.Title;
        MeetingSourceLabel.Text = meeting.SourceLabel ?? "";
        MeetingSourceTag.Visibility = meeting.SourceLabel is null ? Visibility.Collapsed : Visibility.Visible;
        UndoTitleBackfillMenu.Visibility = meeting.CanUndoTitleBackfill && _services?.IsReviewOnly == false
            ? Visibility.Visible : Visibility.Collapsed;
        var running = meeting.Status is MinutesJobState.Queued or MinutesJobState.Generating;
        var failed = meeting.Status is MinutesJobState.Failed or MinutesJobState.Uncertain;
        MeetingStatus.Text = TodayView.MinutesStateText(meeting)
            + (string.IsNullOrWhiteSpace(meeting.ProcessingStage) ? "" : " · " + meeting.ProcessingStage);
        MeetingStatus.Visibility = running || failed || meeting.IsProvisionalMinutes || meeting.IsPartialMinutes
            ? Visibility.Visible : Visibility.Collapsed;
        var start = MeetingTime.AtOffset(meeting.StartUtc, 0, _detail.Source.TimeZoneId);
        var metadata = new List<string>();
        if (start is { } time) metadata.Add("开始 " + time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        if (meeting.DurationMs is { } duration) metadata.Add("时长 " + MainViewModel.FormatTime(duration));
        if (!meeting.IsComplete && !string.IsNullOrWhiteSpace(meeting.CoverageMessage)) metadata.Add(meeting.CoverageMessage);
        MeetingCoverage.Text = string.Join(" · ", metadata);
        MeetingCoverage.Visibility = metadata.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ArchiveStatus.Text = ReaderArchive.Warning ?? "";
        ArchiveStatus.Visibility = ReaderArchive.Warning is null ? Visibility.Collapsed : Visibility.Visible;
        ArchiveStatus.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Warning.Foreground");
        LocateMinutes.Visibility = ReaderArchive.MinutesFile is null ? Visibility.Collapsed : Visibility.Visible;
        LocateTranscript.Visibility = ReaderArchive.TranscriptFile is null ? Visibility.Collapsed : Visibility.Visible;
        OpenArchive.Visibility = ReaderArchive.Folder is null ? Visibility.Collapsed : Visibility.Visible;
        RefreshArchive.Visibility = CanRefreshArchive ? Visibility.Visible : Visibility.Collapsed;
        ProcessingIndicator.Estimate = meeting.Progress;
        ErrorDetails.Visibility = string.IsNullOrWhiteSpace(meeting.Error) ? Visibility.Collapsed : Visibility.Visible;
        ErrorText.Text = meeting.Error ?? "";
        MetadataMenu.Header = meeting.StartUtc is null ? "会议信息（时间待确认）" : "会议信息";
        Generate.Visibility = _detail.CurrentVersion is null ? Visibility.Collapsed : Visibility.Visible;
        Generate.IsEnabled = _services?.IsReviewOnly != true && !running && _detail.Source.Lines.Count > 0 && meeting.Status is not (MinutesJobState.Failed or MinutesJobState.Uncertain);
        GenerateEmpty.IsEnabled = Generate.IsEnabled;
        GenerateEmpty.Visibility = !running && meeting.Status is not (MinutesJobState.Failed or MinutesJobState.Uncertain) ? Visibility.Visible : Visibility.Collapsed;
        Retry.IsEnabled = _services?.IsReviewOnly != true && meeting.Status is MinutesJobState.Failed or MinutesJobState.Uncertain;
        Retry.Visibility = meeting.Status is MinutesJobState.Failed or MinutesJobState.Uncertain ? Visibility.Visible : Visibility.Collapsed;
        Generate.ToolTip = GenerateEmpty.ToolTip = Retry.ToolTip = _services?.IsReviewOnly == true ? "离线验证副本不发送整理请求。" : null;
        Retry.SetResourceReference(StyleProperty, Retry.IsEnabled ? "Primary" : typeof(System.Windows.Controls.Button));
        OpenTranscript.IsEnabled = true;
        AllowPartial.Visibility = meeting.IsComplete ? Visibility.Collapsed : Visibility.Visible;
        if (reset || running || meeting.IsComplete) AllowPartial.IsChecked = false;
        if (!_metadataDirty) PopulateMetadata();
        var selectedId = !reset && History.Visibility == Visibility.Visible ? _preview?.Id ?? meeting.CurrentVersionId : meeting.CurrentVersionId;
        _populating = true;
        var options = _detail.Versions.Select(v => new VersionOption(v, v.CreatedAtUtc.ToLocalTime().ToString("MM-dd HH:mm:ss")
            + (v.Id == meeting.CurrentVersionId ? " · 当前" : " · 历史")
            + (v.IsManualEdit ? " · 人工修订" : "") + (v.IsPartial ? " · 部分" : "") + (v.Artifact.IsProvisional ? " · 分段稿" : ""))).ToArray();
        HistoryMenu.IsEnabled = options.Length > 0;
        if (!Versions.Items.Cast<VersionOption>().Select(v => (v.Version.Id, v.Label, v.Version.Artifact.DataJson))
            .SequenceEqual(options.Select(v => (v.Version.Id, v.Label, v.Version.Artifact.DataJson))))
            Versions.ItemsSource = options;
        Versions.SelectedItem = Versions.Items.Cast<VersionOption>().FirstOrDefault(v => v.Version.Id == selectedId) ?? Versions.Items.Cast<VersionOption>().FirstOrDefault(v => v.Version.Id == meeting.CurrentVersionId);
        _populating = false;
        if (_editor is null) RenderPreview();
        UpdateSaveState();
    }
    private void PopulateMetadata()
    {
        if (_detail is null) return;
        _populating = true;
        MeetingName.Text = _detail.Meeting.Title;
        var zone = MeetingTime.GetTimeZone(_services!.Settings.MeetingsTimeZoneId);
        var start = _detail.Meeting.StartUtc is { } first ? TimeZoneInfo.ConvertTime(first, zone) : (DateTimeOffset?)null;
        var end = _detail.Meeting.EndUtc is { } last ? TimeZoneInfo.ConvertTime(last, zone) : (DateTimeOffset?)null;
        _displayedStartUtc = _detail.Meeting.StartUtc; _displayedEndUtc = _detail.Meeting.EndUtc;
        StartDate.SelectedDate = start?.Date; StartTime.Text = start?.ToString("HH:mm:ss") ?? "";
        EndDate.SelectedDate = end?.Date; EndTime.Text = end?.ToString("HH:mm:ss") ?? "";
        TimeCandidate.Text = _detail.Meeting.StartTimeSource switch
        {
            MeetingStartTimeSource.Filename => "开始时间取自会议名称，可在此修正。",
            MeetingStartTimeSource.Capture => "开始时间取自内置录音，可在此修正。",
            MeetingStartTimeSource.Manual when start is not null => "开始时间由人工填写。",
            _ => _detail.Meeting.TimeCandidate ?? "可根据会议实际时间填写开始时间。"
        };
        UseCandidate.IsEnabled = start is null && _detail.Meeting.TimeCandidate is not null;
        UseCandidate.Visibility = UseCandidate.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        var zoneName = _services.Settings.MeetingsTimeZoneId is "China Standard Time" or "Asia/Shanghai" ? "北京时间" : _services.Settings.MeetingsTimeZoneId;
        MetadataHint.Text = zoneName + " · 时间格式 HH:mm 或 HH:mm:ss。";
        _populating = false;
    }
    private void RenderPreview()
    {
        _preview = (Versions.SelectedItem as VersionOption)?.Version;
        var has = _preview is not null;
        CopyMinutes.IsEnabled = ExportMenu.IsEnabled = has && _editor is null;
        EditMinutes.IsEnabled = _preview is { } current && _detail is { } detail && current.Id == detail.Meeting.CurrentVersionId
            && detail.Status is not (MinutesJobState.Queued or MinutesJobState.Generating);
        var matchingScope = has && _preview!.SourceSpeakerExclusionVersion == _detail?.Source.SpeakerExclusionVersion;
        Adopt.IsEnabled = matchingScope && _services?.IsReviewOnly == false && _preview!.Id != _detail?.Meeting.CurrentVersionId;
        MinutesEmpty.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        if (has && !_webReading)
        {
            var meetingId = _detail!.Meeting.Id; var versionId = _preview!.Id;
            var dataJson = _preview.Artifact.DataJson;
            if (_renderedMeetingId != meetingId || _renderedVersionId != versionId || _renderedDataJson != dataJson)
            {
                RememberReadingPosition();
                _htmlReader?.Clear();
                _renderedDocument = MinutesDocumentRenderer.Render(dataJson);
                _renderedMeetingId = meetingId; _renderedVersionId = versionId;
                _renderedDataJson = dataJson;
                MinutesReader.Document = _renderedDocument;
                var document = _renderedDocument;
                Dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(MinutesReader.Document, document)) ReaderScroll()?.ScrollToVerticalOffset(_readingPositions.GetValueOrDefault((meetingId, versionId)));
                }, DispatcherPriority.Loaded);
            }
        }
        else if (!has)
        {
            RememberReadingPosition(); _htmlReader?.Clear(); _htmlSourceDocument = null;
            _renderedDocument = null; _renderedMeetingId = _renderedVersionId = null;
            _renderedDataJson = null;
            MinutesReader.Document = null;
            var state = _detail?.Meeting.Status ?? MinutesJobState.NotRequested;
            MinutesEmptyTitle.Text = state switch { MinutesJobState.Queued => "会议等待整理", MinutesJobState.Generating => "正在整理会议", MinutesJobState.Failed => "纪要整理未完成", MinutesJobState.Uncertain => "整理结果不确定", _ when _detail?.Meeting.HasHiddenMinutes == true => "发言范围已更新", _ => "还没有会议纪要" };
            MinutesEmptyDescription.Text = state switch
            {
                MinutesJobState.Generating => _detail?.Meeting.ProcessingStage ?? "",
                MinutesJobState.Uncertain => "暂未确认服务是否完成处理。请先核对服务记录，再决定是否重试。",
                _ when _detail?.Meeting.PreviousService is not null => _detail.Meeting.Error ?? "",
                _ when _detail?.Meeting.HasHiddenMinutes == true => "旧版可在版本历史中查看。",
                _ when _detail?.Source.Lines.Count == 0 => "尚无可整理的转写。",
                _ => ""
            };
            MinutesEmptyDescription.Visibility = string.IsNullOrWhiteSpace(MinutesEmptyDescription.Text)
                ? Visibility.Collapsed : Visibility.Visible;
        }
        Versions.IsEnabled = _editor is null;
        UpdateSaveState();
        UpdateHtmlReader();
        UpdatePersonalFocus();
        ReaderChanged?.Invoke();
    }
    internal Microsoft.Web.WebView2.Core.CoreWebView2? EmbeddedReader => _htmlReader?.ReadyBrowser;
    internal string? EmbeddedReaderFailure => _htmlReader?.FailureReason;
    private void UpdateHtmlReader()
    {
        if (_webReading || !IsLoaded || !ReadingPane.IsVisible || _renderedDocument is not { } document
            || ReferenceEquals(document, _htmlSourceDocument) || _renderedDataJson is not { } json
            || _renderedMeetingId is not { } meeting || _renderedVersionId is not { } version || _services is null) return;
        if (_htmlReader is null)
        {
            if (Window.GetWindow(this) is not { } window) return;
            _htmlReader = new MinutesHtmlReader(HtmlReaderHost,
                System.IO.Path.Combine(_services.Paths.CacheDirectory, "minutes-reader"),
                useHtml => MinutesReader.Visibility = useHtml ? Visibility.Hidden : Visibility.Visible);
            window.Closed += (_, _) => _htmlReader.Dispose();
        }
        _htmlSourceDocument = document;
        _htmlReader.Show(json, _readingPositions.GetValueOrDefault((meeting, version)));
    }
    private void MinutesReader_MouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if ((System.Windows.Input.Keyboard.Modifiers & (System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift)) != 0
            || ReaderScroll() is not { } scroll) return;
        var target = Math.Clamp(scroll.VerticalOffset - e.Delta * (250d / 120d), 0, scroll.ScrollableHeight);
        if (target == scroll.VerticalOffset) return;
        scroll.ScrollToVerticalOffset(target);
        e.Handled = true;
    }
    private ScrollViewer? ReaderScroll()
    {
        static ScrollViewer? Find(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is ScrollViewer scroll) return scroll;
                if (Find(child) is { } nested) return nested;
            }
            return null;
        }
        return Find(MinutesReader);
    }
    private void RememberReadingPosition()
    {
        if (_renderedMeetingId is { } meeting && _renderedVersionId is { } version
            && (_htmlReader?.VerticalOffset ?? ReaderScroll()?.VerticalOffset) is { } offset)
            _readingPositions[(meeting, version)] = offset;
    }
    private void UpdateSaveState()
    {
        SaveState.Text = _saveInProgress || _metadataSaving ? "正在保存…" : HasUnsavedChanges ? "未保存" : "";
        SaveState.Visibility = SaveState.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        MoreMinutes.IsEnabled = _detail is not null && _editor is null;
        ReadingPane.Visibility = _editor is not null || Metadata.Visibility == Visibility.Visible ? Visibility.Hidden : Visibility.Visible;
        SaveEdit.IsEnabled = _editor is not null && _editVersionId == _detail?.Meeting.CurrentVersionId && !_saveInProgress && _editor.Revision != _savedEditorRevision;
        SaveEdit.Content = _saveInProgress ? "正在保存…" : "保存修改";
        CopyStaleDraft.Visibility = _editor is not null && _editVersionId != _detail?.Meeting.CurrentVersionId
            && _editor.Revision != _savedEditorRevision ? Visibility.Visible : Visibility.Collapsed;
        SaveMetadata.IsEnabled = _detail is not null && !_metadataSaving && _metadataDirty;
        CancelEdit.IsEnabled = !_saveInProgress;
        CancelEdit.Content = _editor is not null && _editor.Revision != _savedEditorRevision ? "放弃修改" : "结束编辑";
    }
    private void Versions_Changed(object sender, SelectionChangedEventArgs e) { if (!_populating && _editor is null) RenderPreview(); }
    private void Metadata_Changed(object sender, RoutedEventArgs e) { if (!_populating && _detail is not null) { _metadataDirty = true; _metadataRevision++; UpdateSaveState(); } }
    private void EditFields_Changed(object sender, TextChangedEventArgs e) { if (_editor is not null) Dispatcher.BeginInvoke(UpdateSaveState, DispatcherPriority.DataBind); }
    private DateTimeOffset? ReadTime(DatePicker date, System.Windows.Controls.TextBox time, string label, DateTimeOffset? original)
    {
        if (date.SelectedDate is null && string.IsNullOrWhiteSpace(time.Text)) return null;
        var zone = MeetingTime.GetTimeZone(_services!.Settings.MeetingsTimeZoneId);
        if (original is { } originalUtc)
        {
            var originalLocal = TimeZoneInfo.ConvertTime(originalUtc, zone);
            if (date.SelectedDate?.Date == originalLocal.Date && time.Text == originalLocal.ToString("HH:mm:ss")) return original;
        }
        if (date.SelectedDate is not { } day || !TimeOnly.TryParseExact(time.Text.Trim(), ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock)) throw new InvalidOperationException(label + "请同时填写日期和 HH:mm 或 HH:mm:ss 时间。");
        var local = DateTime.SpecifyKind(day.Date + clock.ToTimeSpan(), DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local)) throw new InvalidOperationException(label + "处于夏令时切换的无效或歧义时间，请选择可确定的时间。");
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone));
    }
    private async void SaveMetadata_Click(object sender, RoutedEventArgs e) => await _run(SaveMetadataAsync);
    private async Task SaveMetadataAsync()
    {
        if (_detail is null || _metadataSaving) return;
        var revision = _metadataRevision; var id = _detail.Meeting.Id; var navigation = _navigation;
        var originalStart = _detail.Meeting.StartUtc;
        _metadataSaving = true; UpdateSaveState();
        try
        {
            await _services!.Meetings.SetMeetingMetadataAsync(id, MeetingName.Text.Trim(), ReadTime(StartDate, StartTime, "开始时间", _displayedStartUtc), ReadTime(EndDate, EndTime, "结束时间", _displayedEndUtc));
            if (!_services.IsReviewOnly && (await _services.Meetings.GetMeetingAsync(id)).Meeting.StartUtc != originalStart)
                await _services.Engine.RefreshExportsAsync(id);
            if (_detail?.Meeting.Id != id || _navigation != navigation) return;
            if (_metadataRevision == revision) _metadataDirty = false;
            await RefreshAsync(); UiFeedback.Show(MinutesNotice, _metadataDirty ? "已保存提交的会议信息，后续修改尚未保存。" : "会议信息已保存。", StatusTone.Success);
            if (Metadata.Visibility != Visibility.Visible) ReaderWorkspaceClosed?.Invoke();
        }
        finally { _metadataSaving = false; UpdateSaveState(); }
    }
    public async Task SaveCurrentAsync()
    {
        if (_editor is not null && _editor.Revision != _savedEditorRevision) await SaveCurrentEditAsync();
        if (_metadataDirty) await SaveMetadataAsync();
    }
    private void Candidate_Click(object sender, RoutedEventArgs e)
    {
        var match = Regex.Match(_detail?.Meeting.TimeCandidate ?? "", @"20\d{2}-\d{2}-\d{2}");
        if (match.Success && DateTime.TryParseExact(match.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        { StartDate.SelectedDate = date; _metadataDirty = true; UiFeedback.Show(MinutesNotice, "已填入文件名日期候选，请核对并补充实际开始时间后保存。"); }
    }
    private async void Generate_Click(object sender, RoutedEventArgs e) => await _run(() => GenerateCurrentAsync(AllowPartial.IsChecked == true));
    private async Task GenerateCurrentAsync(bool allowPartial)
    {
        if (_detail is not { } detail || _editor is not null || _services?.IsReviewOnly == true) return;
        if (!detail.Meeting.IsComplete && !allowPartial)
            throw new InvalidOperationException("转写尚不完整，请先勾选整理已完成的部分转写。");
        AllowPartial.IsChecked = false;
        var regenerate = detail.CurrentVersion is not null;
        if (regenerate || detail.Meeting.RequiresGenerationConfirmation)
        {
            var message = detail.Meeting.PreviousService is { } previous
                ? $"{detail.Meeting.Error}\n\n当前服务为 {previous.Destination}。\n确认后将向该服务重新发送本场有效转写和必要的姓名信息，可能产生费用。不会重新转写音频。"
                : regenerate ? "重新整理会再次发送转写文字，可能产生费用。完成后自动使用新纪要，当前版保留在版本历史中。是否继续？"
                : "这场会议有旧版整理记录。继续会用新版流程重新发送文字请求，可能产生费用。是否继续？";
            if (!detail.Meeting.IsComplete) message += "\n本次仍仅有部分转写，生成内容可能遗漏。";
            if (!await DangerConfirmationDialog.ConfirmAsync(this, "重新整理会议", message, "重新整理", danger: false))
                return;
        }
        if (detail.Meeting.PreviousService is { } reviewed)
            await _services!.Meetings.QueueReviewedMeetingAsync(detail.Meeting.Id, reviewed.ReviewKey, allowPartial);
        else await _services!.Meetings.QueueMeetingAsync(detail.Meeting.Id, force: regenerate, allowPartial: allowPartial);
        await RefreshAsync();
    }
    private async void Retry_Click(object sender, RoutedEventArgs e) => await _run(() => RetryCurrentAsync(AllowPartial.IsChecked == true));
    private async Task RetryCurrentAsync(bool allowPartial)
    {
        if (_detail is not { } detail || _services?.IsReviewOnly == true) return;
        if (!detail.Meeting.IsComplete && !allowPartial)
            throw new InvalidOperationException("转写仍不完整，请重新勾选允许整理部分转写。");
        AllowPartial.IsChecked = false;
        if (detail.Status == MinutesJobState.Uncertain && !await DangerConfirmationDialog.ConfirmAsync(this, "重试结果不确定的整理",
            "前一次整理可能已被服务处理。再次发送可能产生重复费用。是否重试尚未保存结果的整理步骤？", "重试", danger: false)) return;
        await _services!.Meetings.RetryMeetingAsync(detail.Meeting.Id, allowPartial);
        await RefreshAsync();
    }
    private async void Adopt_Click(object sender, RoutedEventArgs e) => await _run(RestoreVersionAsync);
    private async Task RestoreVersionAsync()
    {
        if (_detail is null || _preview is null || _services?.IsReviewOnly != false) return;
        await _services.Meetings.UseMinutesVersionAsync(_detail.Meeting.Id, _preview.Id);
        await RefreshAsync();
        UiFeedback.Show(MinutesNotice, "已恢复所选纪要版本。", StatusTone.Success);
    }
    private void Edit_Click(object sender, RoutedEventArgs e) => OpenEditor();
    private void OpenEditor()
    {
        if (!EditMinutes.IsEnabled || _preview is null || _detail?.CurrentVersion?.Id != _preview.Id || _editor is not null) return;
        RememberReadingPosition();
        _editRevision = _preview.EditRevision; _editVersionId = _preview.Id; _editor = new MinutesLeafEditor(_preview.Artifact.DataJson, EditFields); EditPanel.Visibility = Visibility.Visible; Versions.IsEnabled = false;
        _savedEditorRevision = _editor.Revision;
        UpdatePersonalFocus();
        EditMinutes.IsEnabled = Adopt.IsEnabled = CopyMinutes.IsEnabled = ExportMenu.IsEnabled = false;
        Metadata.Visibility = History.Visibility = Visibility.Collapsed;
        UpdateSaveState();
        UiFeedback.Show(MinutesNotice, "正在编辑当前版本。保存后会保留原版本。");
    }
    public void SetEditedField(string path, string text) => (_editor ?? throw new InvalidOperationException("请先开始修订当前纪要。")).SetField(path, text);
    public string GetEditedField(string path) => (_editor ?? throw new InvalidOperationException("请先开始修订当前纪要。")).GetField(path);
    private async void SaveEdit_Click(object sender, RoutedEventArgs e) => await _run(SaveCurrentEditAsync);
    private async void CopyStaleDraft_Click(object sender, RoutedEventArgs e) => await _run(() =>
    {
        if (_editor is null || CopyStaleDraft.Visibility != Visibility.Visible) return Task.CompletedTask;
        var draft = _editor.GetRecoveryText();
        if (DiagnosticCopy is { } copy) copy(draft);
        else System.Windows.Clipboard.SetText(draft);
        UiFeedback.Show(MinutesNotice, "已复制草稿。", StatusTone.Success);
        return Task.CompletedTask;
    });
    public async Task SaveCurrentEditAsync()
    {
        if (_editor is null || _detail is null || _editVersionId != _detail.Meeting.CurrentVersionId || _saveInProgress || _editor.Revision == _savedEditorRevision) return;
        var id = _detail.Meeting.Id; var navigation = _navigation; var editor = _editor; var editRevision = editor.Revision; var submitted = editor.GetDataJson();
        _saveInProgress = true; UpdateSaveState();
        try
        {
            await _services!.Meetings.SaveMinutesEditAsync(id, submitted, _editRevision, expectedVersionId: _editVersionId);
            if (_detail?.Meeting.Id != id || navigation != _navigation) return;
            await RefreshAsync();
            if (_detail?.Meeting.Id != id || navigation != _navigation || _editor != editor) return;
            if (editor.Revision != editRevision)
            {
                if (_detail.CurrentVersion is { IsManualEdit: true } current && JsonNode.DeepEquals(ApprovedMinutesTemplate.ParseData(submitted), ApprovedMinutesTemplate.ParseData(current.Artifact.DataJson)))
                { _editVersionId = current.Id; _editRevision = current.EditRevision; _savedEditorRevision = editRevision; }
                UiFeedback.Show(MinutesNotice, "已保存提交时的修改；继续输入的内容尚未保存。", StatusTone.Success); return;
            }
            if (_renderedMeetingId is { } sourceMeeting && _renderedVersionId is { } sourceVersion && _detail.CurrentVersion is { } saved)
                _readingPositions[(sourceMeeting, saved.Id)] = _readingPositions.GetValueOrDefault((sourceMeeting, sourceVersion));
            _editor = null; EditPanel.Visibility = Visibility.Collapsed; _preview = _detail.CurrentVersion; Render(true);
            UiFeedback.Show(MinutesNotice, "修改已保存为当前版本，原版本仍保留。", StatusTone.Success);
            ReaderWorkspaceClosed?.Invoke();
        }
        finally { _saveInProgress = false; UpdateSaveState(); }
    }
    private void CancelEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_saveInProgress) return;
        if (_editor is not null && _editor.Revision != _savedEditorRevision && !DangerConfirmationDialog.Confirm(this,
            "放弃修改", "放弃本次尚未保存的纪要修改？已保存的版本不受影响。", "放弃修改")) return;
        _editor = null; EditPanel.Visibility = Visibility.Collapsed; Render(false); MinutesNotice.Text = "";
        ReaderWorkspaceClosed?.Invoke();
    }
    private async void Copy_Click(object sender, RoutedEventArgs e) => await _run(CopyCurrentAsync);
    private Task CopyCurrentAsync()
    {
        if (_preview is not null)
        {
            if (DiagnosticCopy is { } copy) copy(ApprovedMinutesTemplate.CurrentPlainText(_preview.Artifact));
            else System.Windows.Clipboard.SetText(ApprovedMinutesTemplate.CurrentPlainText(_preview.Artifact));
            UiFeedback.Show(MinutesNotice, "已复制纪要正文。", StatusTone.Success);
        }
        return Task.CompletedTask;
    }
    private void MoreMinutes_Click(object sender, RoutedEventArgs e)
    {
        UpdateDeleteMeetingMenu();
        MoreMinutes.ContextMenu.PlacementTarget = MoreMinutes;
        MoreMinutes.ContextMenu.Placement = PlacementMode.Bottom;
        MoreMinutes.ContextMenu.IsOpen = true;
    }
    private void MetadataMenu_Click(object sender, RoutedEventArgs e) => OpenMetadata();
    private async void UndoTitleBackfill_Click(object sender, RoutedEventArgs e) => await _run(async () =>
    {
        if (_detail?.Meeting is not { CanUndoTitleBackfill: true } meeting || _services?.IsReviewOnly != false) return;
        await _services.Meetings.UndoTitleBackfillAsync(meeting.Id);
        await RefreshAsync();
        UiFeedback.Show(MinutesNotice, "已恢复原标题。", StatusTone.Success);
    });
    private void OpenMetadata()
    {
        if (_detail is null || _editor is not null) return;
        History.Visibility = Visibility.Collapsed;
        SelectCurrentVersion();
        Metadata.Visibility = Visibility.Visible;
        EndTimeEditor.IsExpanded = EndDate.SelectedDate.HasValue || !string.IsNullOrWhiteSpace(EndTime.Text);
        UpdateSaveState();
        Dispatcher.BeginInvoke(() => MeetingName.Focus(), DispatcherPriority.Input);
    }
    private void CloseMetadata_Click(object sender, RoutedEventArgs e)
    {
        if (_metadataSaving) return;
        if (_metadataDirty && !DangerConfirmationDialog.Confirm(this, "放弃修改", "放弃未保存的会议信息修改？", "放弃修改")) return;
        _metadataDirty = false;
        Metadata.Visibility = Visibility.Collapsed;
        UpdateSaveState();
        MoreMinutes.Focus();
        ReaderWorkspaceClosed?.Invoke();
    }
    private void HistoryMenu_Click(object sender, RoutedEventArgs e) => OpenHistory();
    private void OpenHistory()
    {
        if (_detail is null || _editor is not null) return;
        Metadata.Visibility = Visibility.Collapsed;
        History.Visibility = Visibility.Visible;
        UpdateSaveState();
        Dispatcher.BeginInvoke(() => Versions.Focus(), DispatcherPriority.Input);
    }
    private void CloseHistory_Click(object sender, RoutedEventArgs e)
    {
        History.Visibility = Visibility.Collapsed;
        SelectCurrentVersion();
        MoreMinutes.Focus();
        ReaderWorkspaceClosed?.Invoke();
    }
    private void SelectCurrentVersion() => Versions.SelectedItem = Versions.Items.Cast<VersionOption>()
        .FirstOrDefault(v => v.Version.Id == _detail?.Meeting.CurrentVersionId);
    public async Task ExportMinutesToAsync(string path, bool html)
    { if (_preview is null) throw new InvalidOperationException("请先选择已有纪要版本。"); await File.WriteAllTextAsync(path, html ? _preview.Artifact.Html : ApprovedMinutesTemplate.CurrentPlainText(_preview.Artifact), new UTF8Encoding(false)); UiFeedback.Show(MinutesNotice, "已导出：" + path, StatusTone.Success); }
    private async Task ExportAsync(bool html)
    {
        if (_preview is null || _detail is null || _services is null) return;
        var ext = html ? ".html" : ".txt";
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = html ? "导出固定 HTML 纪要" : "导出纪要文字",
            FileName = _services.Meetings.GetMinutesExportFileStem(_detail, _preview) + ext, DefaultExt = ext,
            Filter = html ? "HTML 纪要 (*.html)|*.html" : "纪要文字 (*.txt)|*.txt",
            InitialDirectory = Directory.Exists(_services.Settings.OutputDirectory) ? _services.Settings.OutputDirectory : null
        };
        var accepted = Window.GetWindow(this) is { } owner ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        if (accepted == true) await ExportMinutesToAsync(dialog.FileName, html);
    }
    private async void ExportHtml_Click(object sender, RoutedEventArgs e) => await _run(() => ExportAsync(true));
    private async void ExportText_Click(object sender, RoutedEventArgs e) => await _run(() => ExportAsync(false));
    private async void OpenHtml_Click(object sender, RoutedEventArgs e) => await _run(OpenHtmlAsync);
    private async Task OpenHtmlAsync()
    {
        if (_preview is not null) OpenReaderPath(await _services!.Meetings.WriteBrowserPreviewAsync(_preview));
    }
    internal bool CanRefreshArchive => _services?.IsReviewOnly == false && _detail?.Source.CanRefreshArchive == true;
    private bool _refreshingArchive;
    private async void RefreshArchive_Click(object sender, RoutedEventArgs e) => await _run(RefreshArchiveAsync);

    private async Task RefreshArchiveAsync()
    {
        if (!CanRefreshArchive || _refreshingArchive || _detail is not { } detail) return;
        var id = detail.Meeting.Id;
        var navigation = _navigation;
        _refreshingArchive = true;
        try
        {
            var files = await Task.Run(() => _services!.Meetings.RefreshArchiveFilesAsync(id));
            if (navigation != _navigation || _detail?.Meeting.Id != id) return;
            await RefreshAsync();
            if (navigation != _navigation || _detail?.Meeting.Id != id) return;
            var issue = files.Warning ?? (files.TranscriptFile is null ? "未找到可用的转写稿，请核对归档位置。" : null);
            UiFeedback.Show(MinutesNotice, issue ?? "已刷新本场本地归档。", issue is null ? StatusTone.Success : StatusTone.Warning);
        }
        finally { _refreshingArchive = false; }
    }

    private async void OpenArchive_Click(object sender, RoutedEventArgs e) => await _run(() => OpenArchiveAsync("archive"));
    private async void LocateMinutes_Click(object sender, RoutedEventArgs e) => await _run(() => OpenArchiveAsync("locateMinutes"));
    private async void LocateTranscript_Click(object sender, RoutedEventArgs e) => await _run(() => OpenArchiveAsync("locateTranscript"));

    private async Task OpenArchiveAsync(string action)
    {
        if (_detail?.Meeting is not { } meeting) return;
        var navigation = _navigation;
        var latest = await Task.Run(() => ReadForDisplayAsync(meeting.Id));
        if (navigation != _navigation || _detail?.Meeting.Id != meeting.Id) return;
        ReaderArchive = latest.Files;
        var target = action switch
        {
            "locateMinutes" => ReaderArchive.MinutesFile,
            "locateTranscript" => ReaderArchive.TranscriptFile,
            "archive" => ReaderArchive.Folder,
            _ => null
        };
        if (target is null || !(action == "archive" ? Directory.Exists(target) : File.Exists(target)))
        {
            await RefreshAsync();
            UiFeedback.Show(MinutesNotice, ReaderArchive.Warning ?? "归档位置已变更，请重新选择。", StatusTone.Warning);
            return;
        }
        if (DiagnosticOpenPath is { } inspect) inspect(target);
        else if (action == "archive") OpenReaderPath(target);
        else Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true });
    }
    private async void Transcript_Click(object sender, RoutedEventArgs e) => await _run(async () => { if (_detail is not null) await _transcript(_detail.Meeting.Id); });
    private sealed record VersionOption(MinutesVersion Version, string Label);
}
