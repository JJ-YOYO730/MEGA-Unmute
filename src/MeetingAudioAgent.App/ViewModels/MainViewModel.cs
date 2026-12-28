using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App.ViewModels;

// Share only a pending read. A notification that arrives during a read may refer to
// a newer commit and must wait for the following snapshot, even after a failed read.
internal sealed class RecordingRefreshQueue(Func<Task> read)
{
    private readonly object _gate = new();
    private TaskCompletionSource? _pending;
    private bool _running;

    public Task RequestAsync()
    {
        TaskCompletionSource batch;
        lock (_gate)
        {
            if (_pending is not null) return _pending.Task;
            batch = _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_running) return batch.Task;
            _running = true;
        }
        _ = DrainAsync();
        return batch.Task;
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            await Task.Yield();
            TaskCompletionSource batch;
            lock (_gate)
            {
                batch = _pending!;
                _pending = null;
            }
            try { await read(); batch.SetResult(); }
            catch (OperationCanceledException ex) { batch.SetCanceled(ex.CancellationToken); }
            catch (Exception ex) { batch.SetException(ex); }
            lock (_gate)
            {
                if (_pending is not null) continue;
                _running = false;
                return;
            }
        }
    }
}

public sealed class MainViewModel : INotifyPropertyChanged
{
    public AgentEngine Engine { get; }
    public IVoiceService Voice { get; }
    public AppSettings Settings { get; }
    public SettingsService SettingsService { get; }
    public AppPaths Paths { get; }
    public bool IsReviewOnly { get; }
    public ObservableCollection<RecordingRow> Recordings { get; } = [];
    public ObservableCollection<PersonProfile> Persons { get; } = [];
    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? Refreshed;
    public event EventHandler? RefreshStarting;
    public event EventHandler<string>? Message;
    private readonly Dispatcher _dispatcher;
    private readonly MeetingMinutesCoordinator? _meetings;
    private readonly RecordingRefreshQueue _refreshQueue;
    private Task? _observedRefresh;
    private Dictionary<Guid, MicrophoneFilter> _filters = [];
    public MainViewModel(AgentEngine engine, IVoiceService voice, AppSettings settings, SettingsService settingsService, AppPaths paths, Dispatcher dispatcher, MeetingMinutesCoordinator? meetings = null, bool reviewOnly = false)
    {
        Engine = engine; Voice = voice; Settings = settings; SettingsService = settingsService; Paths = paths; _dispatcher = dispatcher; _meetings = meetings;
        IsReviewOnly = reviewOnly;
        _refreshQueue = new(RefreshCoreAsync);
        Engine.StateChanged += Engine_StateChanged;
        if (_meetings is not null) _meetings.Changed += (_, _) => QueueRefresh();
    }
    private void Engine_StateChanged(object? sender, AgentStateChangedEventArgs e)
    {
        QueueRefresh(e.Message);
    }
    private void QueueRefresh(string? message = null)
    {
        _dispatcher.BeginInvoke(async () =>
        {
            if (!string.IsNullOrWhiteSpace(message)) Message?.Invoke(this, message);
            var refresh = RefreshAsync();
            if (ReferenceEquals(_observedRefresh, refresh)) return;
            _observedRefresh = refresh;
            try { await refresh; }
            catch (Exception ex) { Message?.Invoke(this, "刷新任务状态失败：" + ex.Message); }
            finally { if (ReferenceEquals(_observedRefresh, refresh)) _observedRefresh = null; }
        });
    }
    public Task RefreshAsync() => _refreshQueue.RequestAsync();

    private async Task RefreshCoreAsync()
    {
        var (rows, persons) = await Task.Run(async () =>
        {
            var recordings = await Engine.GetRecordingsAsync();
            _filters = await MicrophoneFilter.ReadAsync(Engine, Paths, recordings, IsReviewOnly, _filters);
            var profiles = await Voice.GetPersonsAsync();
            var zoneId = Settings.MeetingsTimeZoneId;
            var zone = MeetingTime.GetTimeZone(zoneId);
            var meetings = new Dictionary<Guid, MeetingSummary>();
            if (_meetings is not null)
            {
                try { meetings = (await _meetings.GetMeetingSummariesAsync()).ToDictionary(meeting => meeting.Id,
                    meeting => Presentation.MeetingDisplayTitles.Show(meeting, zone, Paths)); }
                catch (InvalidOperationException) { /* Test startup may refresh before the coordinator is initialized. */ }
            }
            var nextRows = recordings.Select(recording =>
            {
                var meeting = meetings.GetValueOrDefault(recording.Id);
                var start = meeting is null ? MeetingTime.FilenameStartUtc(recording.Name, zoneId) : meeting.StartUtc;
                var time = start ?? recording.SourceModifiedUtc;
                return new RecordingRow(recording, meeting) { Filter = _filters.GetValueOrDefault(recording.Id),
                    LocalRecordingTime = time is { } utc ? TimeZoneInfo.ConvertTime(utc, zone) : null };
            }).OrderByDescending(row => row.LocalRecordingTime).ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(row => row.Id).ToArray();
            return (nextRows, profiles);
        });
        await _dispatcher.InvokeAsync(() =>
        {
            RefreshStarting?.Invoke(this, EventArgs.Empty);
            // Keep unchanged items alive so a background update does not reset scrolling or keyboard focus.
            Synchronize(Recordings, rows, x => x.Id);
            Synchronize(Persons, persons, x => x.Id);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Recordings)));
            Refreshed?.Invoke(this, EventArgs.Empty);
        });
    }

    private static void Synchronize<T, TKey>(ObservableCollection<T> target, IReadOnlyList<T> source, Func<T, TKey> key) where TKey : notnull
    {
        var keys = source.Select(key).ToHashSet();
        for (var index = target.Count - 1; index >= 0; index--) if (!keys.Contains(key(target[index]))) target.RemoveAt(index);
        for (var index = 0; index < source.Count; index++)
        {
            if (index < target.Count && EqualityComparer<TKey>.Default.Equals(key(target[index]), key(source[index])))
            { if (!EqualityComparer<T>.Default.Equals(target[index], source[index])) target[index] = source[index]; continue; }
            var existing = -1;
            for (var candidate = index + 1; candidate < target.Count; candidate++) if (EqualityComparer<TKey>.Default.Equals(key(target[candidate]), key(source[index]))) { existing = candidate; break; }
            if (existing >= 0) { target.Move(existing, index); if (!EqualityComparer<T>.Default.Equals(target[index], source[index])) target[index] = source[index]; }
            else target.Insert(index, source[index]);
        }
    }
    public Task<VoiceStatus> GetVoiceStatusAsync() => Voice.GetStatusAsync();
    public static string FormatTime(long? ms)
    {
        if (!ms.HasValue) return "时间未知";
        var duration = TimeSpan.FromMilliseconds(Math.Max(0, ms.Value));
        var clock = $"{duration.Minutes:00}:{duration.Seconds:00}";
        return duration.TotalHours >= 1 ? $"{(long)duration.TotalHours:00}:{clock}" : clock;
    }
    public static string StateText(RecordingState state) => state switch
    {
        RecordingState.Discovered => "已发现", RecordingState.WaitingStable => "等待录制结束", RecordingState.WaitingConfirmation => "待完成确认",
        RecordingState.Ready => "可开始", RecordingState.Queued => "排队中", RecordingState.Preprocessing => "准备音频", RecordingState.Transcribing => "转写中",
        RecordingState.Matching => "识别人名", RecordingState.Completed => "已完成", RecordingState.Partial => "部分完成", RecordingState.Failed => "失败",
        RecordingState.Uncertain => "结果不确定", RecordingState.SourceChanged => "源文件已变更", _ => state.ToString()
    };
    public static string StateText(ChunkState state) => state switch
    {
        ChunkState.Pending => "待处理", ChunkState.Requesting => "请求中", ChunkState.ResponseSaved => "已收到结果", ChunkState.Completed => "完成", ChunkState.Failed => "失败",
        ChunkState.ConfigurationError => "请检查设置", ChunkState.Uncertain => "结果不确定", ChunkState.SourceChanged => "源文件已变更", _ => state.ToString()
    };
}
public sealed record RecordingRow(RecordingSummary Model, MeetingSummary? Meeting = null)
{
    internal MicrophoneFilter? Filter { get; init; }
    public Guid Id => Model.Id;
    public DateTimeOffset? LocalRecordingTime { get; init; }
    public DateTimeOffset? LocalExclusionTime { get; init; }
    public string CalendarDay => LocalRecordingTime?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "日期未知";
    public string RecordingTimeText => LocalRecordingTime?.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "—";
    public string Name => Model.Name;
    public string DisplayTitle => Meeting?.Title ?? Model.Name;
    public string? SourceLabel => Meeting?.SourceLabel;
    public string SearchText => DisplayTitle + " " + SourceLabel + " " + Model.Name + " " + Model.SourcePath;
    public bool HasProblem => Model.State is RecordingState.Failed or RecordingState.Partial or RecordingState.Uncertain or RecordingState.SourceChanged
        || Meeting?.Status is MinutesJobState.Failed or MinutesJobState.Uncertain || Meeting?.IsProvisionalMinutes == true
        || Meeting?.PreviousService is not null;
    public bool IsComplete => Model.State == RecordingState.Completed &&
        (Meeting is null || Meeting.HasMinutes && !Meeting.IsProvisionalMinutes && Meeting.Status == MinutesJobState.Completed);
    public string StateLabel => Model.Visibility == RecordingVisibility.Filtered ? "已过滤"
        : Model.Visibility == RecordingVisibility.RecentlyDeleted ? "最近删除"
        : Model.State == RecordingState.Ready && Model.CombinedRecordingId.HasValue ? "已包含在合并会议"
        : Model.State != RecordingState.Completed || Meeting is null ? AudioStateLabel : Meeting.Status switch
    {
        MinutesJobState.Queued => "纪要排队中",
        MinutesJobState.Generating => "正在整理纪要",
        MinutesJobState.Failed => "纪要失败",
        MinutesJobState.Uncertain => "纪要待核对",
        _ when Meeting.PreviousService is not null => "原配置 · 待核对",
        _ when !Meeting.HasMinutes => "转写完成 · 待整理",
        _ when Meeting.IsProvisionalMinutes => "分段稿 · 待核对",
        _ => "已完成"
    };
    private string AudioStateLabel => MainViewModel.StateText(Model.State) + (Meeting?.Status switch
    {
        MinutesJobState.Generating => " · 提取要点",
        MinutesJobState.Failed => " · 整理失败",
        MinutesJobState.Uncertain => " · 整理待核对",
        _ => ""
    });
    public string Duration => Model.DurationMs is { } milliseconds ? MainViewModel.FormatTime(milliseconds) : "—";
    public string Progress => Meeting?.RecordingToMinutesElapsed is { } elapsed
        ? $"{(Meeting.IsProvisionalMinutes ? "分段稿" : "耗时")} {MainViewModel.FormatTime((long)elapsed.TotalMilliseconds)}"
        : Model.TotalChunks == 0 ? "—" : $"{Model.CompletedChunks} / {Model.TotalChunks}";
    public string ProgressTooltip => Meeting?.RecordingToMinutesElapsed is not null
        ? Meeting.IsProvisionalMinutes ? "从录音结束到分段稿可用的耗时" : "从录音结束到完整纪要可用的耗时"
        : "已完成 / 总分片数";
    public ProcessingEstimate? EstimatedProgress => Model.Progress ?? Meeting?.Progress;
    public string Detail => Model.Visibility == RecordingVisibility.Library ? Model.Error ?? Meeting?.Error ?? (Model.CombinedRecordingId.HasValue
        ? "已包含在合并会议 · " + Model.SourcePath : Model.SourcePath)
        ?? (Model.SegmentCount > 0 ? $"由 {Model.SegmentCount} 段录音合并" : "来源暂不可用")
        : string.Join(" · ", new[]
        {
            Model.Visibility == RecordingVisibility.Filtered ? Model.FilterReason : null,
            LocalExclusionTime?.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
            Model.AudioWasRecycled ? "音频已移到 Windows 回收站" : null
        }.OfType<string>());
}
public sealed record UtteranceRow(Utterance Model, string PersonName, string? ClockTime = null, string? VoiceCandidateName = null,
    MicrophoneReviewState MicrophoneState = MicrophoneReviewState.None, bool HasFoldedMicrophoneEcho = false)
{
    public string Time => ClockTime ?? MainViewModel.FormatTime(Model.StartMs);
    public string Text => Model.DisplayText;
    /// <summary>Every Pip stamp kind this sentence carries (decision, unanswered question, number, laugh).</summary>
    public TranscriptStamp Stamps { get; init; }
    /// <summary>The one stamp drawn beside the sentence: the first kind the user has left switched on.</summary>
    public TranscriptStamp ShownStamp { get; init; }
    public bool HasStamp => ShownStamp != TranscriptStamp.None;
    public string StampLabel => TranscriptStamps.Label(ShownStamp);
    public string StampTip => "Pip 印章：" + string.Join("；", TranscriptStamps.Kinds.Where(kind => Stamps.HasFlag(kind)).Select(TranscriptStamps.Describe));
    public System.Windows.Media.Brush StampBrush => StampBrushes.For(ShownStamp);
    public string ReadingText => (Model.RecognitionWarning is not null && Model.EditedText is null ? "【听辨疑点】" : "") + Text
        + (Model.ExcludesGroupInheritedAudio ? MicrophoneState == MicrophoneReviewState.None ? "　〔重叠〕" : "　〔重叠·同组继承〕" : "")
        + (HasFoldedMicrophoneEcho ? "　〔麦克风回声已折叠〕" : "")
        + (Model.PossibleStereoEchoOfUtteranceId.HasValue && !Model.ManualEchoOfUtteranceId.HasValue ? "　〔疑似麦克风回声〕" : "");
    public string ReadingTip
    {
        get
        {
            var tip = Text;
            if (Model.ExcludesGroupInheritedAudio) tip += "\n重叠发言的人名沿用本场同组归属，该句不参与声纹提取和补样。";
            if (Model.RecognitionWarning is not null && Model.EditedText is null) tip += "\n" + Model.RecognitionWarning;
            if (HasFoldedMicrophoneEcho) tip += "\n选择本句后点「核对麦克风」可试听并恢复对应回声。";
            if (Model.PossibleStereoEchoOfUtteranceId.HasValue) tip += "\n麦克风部分声音与电脑播放相似，双击本句可试听麦克风录音。";
            if (!Model.IsOverlapping || Model.PrincipalSpeakerRanges is not { Count: > 0 } ranges) return tip;
            var offset = Model.StartMs - Model.LocalStartMs;
            var times = ranges.Select(range => $"{MainViewModel.FormatTime(offset + range.StartMs)}–{MainViewModel.FormatTime(offset + range.EndMs)}");
            return tip + "\n主讲人匹配依据：" + string.Join("，", times);
        }
    }
    public string Identity => MicrophoneState switch
    {
        MicrophoneReviewState.Hidden when Model.ManualEchoOfUtteranceId.HasValue => "人工折叠",
        MicrophoneReviewState.Hidden when Model.IsVerifiedWeakEcho => "回声折叠",
        MicrophoneReviewState.Hidden => "已隐藏",
        MicrophoneReviewState.Unconfirmed => "未确认",
        _ => IdentityLabel
    };
    private string IdentityLabel => Model.IdentitySource switch
    {
        _ when PageSpeakerSource is { } source => source,
        _ when Model.MeetingPageSuggestion is { } suggestion => suggestion.Status,
        IdentitySource.GroupInherited => "同组继承",
        _ when Model.VoiceRecheckPending => "待补算",
        _ when Model.IsOverlapping && Model.PrincipalSpeakerRanges is { Count: > 0 } && Model.PersonId.HasValue => "重叠发言·主讲",
        IdentitySource.Manual => "已确认",
        IdentitySource.Suggested when Model.MeetingSpeakerKey is not null => "已认定",
        IdentitySource.Suggested => "推测",
        _ => HasVoiceCandidate ? "待确认" : "未知"
    };
    public string Lock => Model.IsLocked ? "已锁定" : "";
    private string? PageSpeakerSource => Model.MeetingPageSpeakerSource
        ?? (Model.DingTalkSpeakerName is not null ? "钉钉会议" : null);
    private string PageConfidence => Model.MeetingPageConfidence switch
    {
        MeetingNameConfidence.High => "高",
        MeetingNameConfidence.Medium => "中",
        _ => "低"
    };
    private string MicrophoneNote => MicrophoneState == MicrophoneReviewState.Unconfirmed
        ? "\n麦克风声音尚未核实为本人。" : "";
    public string IdentityDisplay => MicrophoneState == MicrophoneReviewState.Hidden ? Identity
        : PageSpeakerSource is { } source ? $"{source}\n置信度{PageConfidence}"
        : Model.MeetingPageSuggestion is { } suggestion ? $"{suggestion.Source}\n{suggestion.Status}" : Identity;
    public bool HasVoiceCandidate => VoiceCandidateName is not null && PageSpeakerSource is null;
    public string VoiceCandidateLabel => (Model.IsOverlapping ? "主讲人可能是 " : "可能是 ") + VoiceCandidateName;
    public string SpeakerEvidenceTip
    {
        get
        {
            if (Model.MeetingPageSuggestion is { } candidate)
            {
                var basis = candidate.Kind switch
                {
                    MeetingPageSuggestionKind.MergedSegment => "原分段的页面姓名、声道和发言时间已对齐。合并后仅供试听核对，不进入纪要。",
                    MeetingPageSuggestionKind.StereoGroup => "同一段录音中，该发言组有多次姓名和声道证据。本句只根据分组提示，请试听核对。",
                    MeetingPageSuggestionKind.StereoVoice => "电脑端声音占主导，页面姓名与声纹候选一致。请试听核对。",
                    MeetingPageSuggestionKind.Stereo => "电脑端声音占主导，页面多次出现该姓名，仍需核对发言人。",
                    MeetingPageSuggestionKind.RecoveredStart => "句首短暂缺少画面，恢复后先读到空白，再读到发言人姓名。",
                    MeetingPageSuggestionKind.Continuous => "这句话中多次读到同一姓名，与同声道、同组发言的直接标注一致。",
                    _ => "这句话中多次读到同一姓名，但同组的依据来自句首画面恢复后的提示，请试听核对。"
                };
                return $"{candidate.Name} · {candidate.Source} · {candidate.Status}\n{basis}\n仅供本场参考，不用于自动学习声纹。{MicrophoneNote}";
            }
            if (PageSpeakerSource is { } source)
            {
                var reason = Model.MeetingPageConfidence switch
                {
                    MeetingNameConfidence.High when Model.MeetingPageSpeakerReliable =>
                        "从会议控件直接读到姓名，发言时间和声道吻合。建档还需通过音质和已有档案检查。",
                    MeetingNameConfidence.High =>
                        "不同发言片段的姓名得到交叉验证。建档还需两段声音通过本机比对及音质检查。",
                    MeetingNameConfidence.Medium when Model.MeetingPageStereoSupported =>
                        "电脑端声音占主导，同一发言组在不同时间显示相同姓名。只标注本场，不自动学习声纹。",
                    MeetingNameConfidence.Medium =>
                        "两次图像识别读到了相同姓名，但缺少独立佐证。仅标注本场。",
                    _ => "姓名依据不足或存在冲突。仅标注本场，建议核对。"
                };
                return $"{PersonName}\n{source} · 姓名置信度{PageConfidence}\n{reason}{MicrophoneNote}";
            }
            if (Model.ExcludesGroupInheritedAudio) return $"{PersonName}\n人名来自本场同一说话人分组。";
            if (Model.VoiceEvidence is not { } evidence) return PersonName;
            var runner = evidence.RunnerUpScore is { } second
                ? $"，次名 {second:F2}，分差 {evidence.BestScore - second:F2}（要求 ≥ {evidence.RequiredMargin:F2}）"
                : "，库中只有一个可比人物";
            var reference = evidence.BestReference is { } sample
                ? $"\n首名人物中最相似的参考样本 {sample.SampleId:N}，相似度 {sample.Score:F2}" : "";
            var excluded = evidence.ScoreWithoutBestReference is { } score ? $"；排除后该人物得分 {score:F2}" : "";
            return $"{PersonName}\n上次声音比对：首名 {evidence.BestScore:F2}{runner}，自动线 {evidence.AutomaticThreshold:F2}{reference}{excluded}";
        }
    }
}
public sealed record ChunkRow(ChunkSummary Model)
{
    public string Segment => $"第 {Model.Index + 1} 片 · {MainViewModel.FormatTime(Model.StartMs)}" + (Model.Channel switch
    { AudioChannel.Microphone => " · 麦克风", AudioChannel.Computer => " · 电脑", _ => "" });
    public string State => MainViewModel.StateText(Model.State);
    public string Detail => Model.Error ?? $"已发送 {Model.AttemptCount} 次";
}

internal static class StampBrushes
{
    private static readonly Dictionary<TranscriptStamp, System.Windows.Media.SolidColorBrush> Brushes = new()
    {
        [TranscriptStamp.Decision] = Make("#FF7A59"),
        [TranscriptStamp.Question] = Make("#7A6CFF"),
        [TranscriptStamp.Number] = Make("#2F86E8"),
        [TranscriptStamp.Laugh] = Make("#E09A12"),
    };

    internal static System.Windows.Media.Brush For(TranscriptStamp kind) =>
        Brushes.GetValueOrDefault(kind) ?? (System.Windows.Media.Brush)System.Windows.Media.Brushes.Transparent;

    private static System.Windows.Media.SolidColorBrush Make(string color)
    {
        var brush = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}
