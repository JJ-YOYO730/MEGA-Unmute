using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private MinutesWebPage? _minutesWeb;
    private readonly AudioPreviewPlayer _minutesPlayer = new();
    private readonly DispatcherTimer _minutesProgress = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _minutesNativeWorkspace;
    private bool _minutesLoading;
    private Guid? _minutesUpdatedFrom;
    private long _minutesOpenRevision;
    private long _minutesRevision;
    private MinutesDocumentKey? _minutesDocumentKey;
    private MinutesJobState? _publishedMinutesStatus;
    private RecordingRow? _minutesRecording;
    private JsonObject? _minutesData;
    private int[] _minutesMyActions = [];
    private DateTimeOffset?[] _minutesDeadlines = [];
    private IReadOnlyList<PersonalFocusItem> _minutesFocus = [];
    private MeetingParticipants? _minutesParticipants;
    private long _minutesFocusRevision;
    private long _minutesEvidenceViewRevision;
    private MinutesEvidenceView? _minutesEvidenceView;
    private long _minutesEvidenceRevision;
    private EvidenceSelection? _minutesSelection;
    private MinutesSourceQuote? _minutesQuote;
    private string? _minutesPlaybackState;
    private string? _minutesPlaybackError;

    private sealed record MinutesDocumentKey(Guid Meeting, Guid? Version, string InputVersion, string? Data,
        bool HasRecording, DateTimeOffset? AudioRetiredAtUtc);
    private sealed record EvidenceSelection(string Kind, int Index, string Text);
    private sealed record TopicTimestamps(long? Time, long?[] Groups);
    private sealed record MinutesVoiceChoice(Guid LineId, Guid PersonId, string Name, string Group, string Speaker,
        string Time, string Text);
    private sealed record MinutesEvidenceView(MeetingTranscript? FrozenSource, MinutesReaderSpeakers Speakers,
        IReadOnlyDictionary<string, int[]> Indexes, string[] ExcerptSpeakers, TopicTimestamps[] TopicTimestamps);

    internal MinutesWebPage? MinutesWeb => _minutesWeb;
    internal (Guid Meeting, long Timestamp)? MinutesFirstPaint { get; private set; }
    internal long MinutesBrowserReadyAt { get; private set; }
    internal long MinutesDetailReadyAt { get; private set; }
    internal long MinutesPlaybackPosition => _minutesPlayer.PositionMs;
    internal long? MinutesPlaybackEnd => _minutesPlayer.EndMs;
    internal AudioPreviewPlayer MinutesPlayerForDiagnostics => _minutesPlayer;
    internal bool MinutesEvidenceReadyForDiagnostics => _minutesEvidenceView is not null;
    internal bool MinutesUsesWebReader => MinutesWebHost.Visibility == Visibility.Visible;
    private string MinutesRevision => _minutesRevision.ToString(CultureInfo.InvariantCulture);
    private const double WideMinutesThreshold = 1280;
    private bool IsWideMinutes => ActualWidth >= WideMinutesThreshold;

    private void ConnectMinutesReader()
    {
        Minutes.ReaderChanged += PublishMinutes;
        ViewModel.Refreshed += (_, _) =>
        {
            if (!MinutesWebHost.IsVisible) return;
            var recording = ViewModel.Recordings.FirstOrDefault(row => row.Id == Minutes.MeetingId);
            if ((recording is null) != (_minutesRecording is null) || recording?.Filter != _minutesRecording?.Filter
                || recording?.Model.DeletionBlockReason != _minutesRecording?.Model.DeletionBlockReason
                || recording?.Model.AudioRetiredAtUtc != _minutesRecording?.Model.AudioRetiredAtUtc)
                PublishMinutes();
        };
        Minutes.ReaderRegenerated += previous =>
        {
            if (!MinutesWebHost.IsVisible) return;
            _minutesUpdatedFrom = previous;
            _minutesWeb?.NotifyUpdated(MinutesRevision);
        };
        SizeChanged += (_, size) =>
        {
            if (size.WidthChanged && (size.PreviousSize.Width >= WideMinutesThreshold) != (size.NewSize.Width >= WideMinutesThreshold))
                PublishMinutes();
        };
        Minutes.ReaderWorkspaceClosed += () =>
        {
            if (_minutesNativeWorkspace && !Minutes.HasUnsavedChanges && !Minutes.ReaderHasWorkspace)
            {
                _minutesNativeWorkspace = false;
                SetMinutesReaderVisible(App.WebUiEnabled);
                _minutesWeb?.Focus();
            }
        };
        var navigation = (System.Windows.Controls.DockPanel)BackButton.Parent;
        MinutesWebHost.IsVisibleChanged += (_, _) =>
        {
            Minutes.WebReaderVisibilityChanged(MinutesWebHost.IsVisible);
            if (MinutesWebHost.IsVisible)
            {
                navigation.Children.Remove(BackButton);
                PublishMinutes();
                if (_minutesWeb is { FailureReason: null } page) _ = page.StartAsync(_todayWeb?.BrowserEnvironment);
            }
            else
            {
                if (BackButton.Parent is null) navigation.Children.Insert(0, BackButton);
                _minutesProgress.Stop();
                ClearMinutesEvidence();
            }
        };
        _minutesProgress.Tick += (_, _) => PublishMinutes(progressTick: true);
        _minutesPlayer.Changed += PublishMinutesPlayback;
        Closed += (_, _) =>
        {
            _minutesProgress.Stop();
            ClearMinutesEvidence();
            _minutesWeb?.Dispose();
        };
    }

    private async Task OpenMinutesReaderAsync(Guid id)
    {
        var opening = ++_minutesOpenRevision;
        var different = Minutes.MeetingId != id;
        var openedEarly = App.WebUiEnabled && different && !Minutes.HasUnsavedChanges;
        if (openedEarly)
        {
            _minutesLoading = true;
            SetMinutesReaderVisible(true);
            Navigate(AppPage.Minutes);
            PublishMinutes();
        }
        try
        {
            await Minutes.LoadAsync(id);
            if (opening != _minutesOpenRevision || Minutes.MeetingId != id) return;
            MinutesDetailReadyAt = Stopwatch.GetTimestamp();
            if (different) _minutesNativeWorkspace = false;
            SetMinutesReaderVisible(App.WebUiEnabled && !_minutesNativeWorkspace && !Minutes.ReaderHasWorkspace);
            if (!openedEarly) Navigate(AppPage.Minutes);
            RememberOpenedMeeting(id);
        }
        finally
        {
            if (opening == _minutesOpenRevision)
            {
                _minutesLoading = false;
                PublishMinutes();
            }
        }
    }

    internal async Task FocusMinutesFailureAsync(Guid meetingId)
    {
        await OpenMeetingAsync(meetingId);
        if (Minutes.MeetingId != meetingId || Minutes.ReaderDetail?.Meeting.Status is not (MinutesJobState.Failed or MinutesJobState.Uncertain)) return;
        if (MinutesWebHost.IsVisible) _minutesWeb?.FocusFailure();
        else if (!App.WebUiEnabled) Minutes.Retry.Focus();
    }

    private void SetMinutesReaderVisible(bool useWeb)
    {
        if (useWeb && _minutesWeb is null)
        {
            _minutesWeb = new MinutesWebPage(MinutesWebHost, Path.Combine(_services.Paths.CacheDirectory, "web-ui"), HandleMinutesAsync);
            _minutesWeb.PageReady += (_, _) => MinutesBrowserReadyAt = Stopwatch.GetTimestamp();
            _minutesWeb.Unavailable += (_, _) => ShowWebPageError(MinutesWebHost, "会议纪要加载失败", _minutesWeb.FailureReason);
        }
        Minutes.SetWorkspaceOnly(_minutesNativeWorkspace && App.WebUiEnabled);
        Minutes.SetWebReading(useWeb || _minutesNativeWorkspace && App.WebUiEnabled);
        if (useWeb)
        {
            Minutes.Visibility = Visibility.Collapsed;
            MinutesWebHost.Visibility = Visibility.Visible;
        }
        else
        {
            MinutesWebHost.Visibility = Visibility.Collapsed;
            Minutes.Visibility = Visibility.Visible;
        }
    }

    /// <summary>Who spoke when: merged segments per speaker for the rhythm strip (timing-reliable lines only).</summary>
    private static object? SpeakingRhythm(IReadOnlyList<MeetingAudioAgent.Core.Meetings.MeetingLine> lines)
    {
        var timed = lines.Where(line => line is { StartMs: { } s, EndMs: { } e } && e > s && !string.IsNullOrWhiteSpace(line.Speaker))
            .OrderBy(line => line.StartMs).ToArray();
        if (timed.Length < 2) return null;
        var speakers = timed.Select(line => line.Speaker).Distinct().ToList();
        var segments = new List<long[]>();
        foreach (var line in timed)
        {
            var who = speakers.IndexOf(line.Speaker);
            if (segments.Count > 0 && segments[^1][0] == who && line.StartMs!.Value - segments[^1][2] < 4000)
                segments[^1][2] = Math.Max(segments[^1][2], line.EndMs!.Value);
            else segments.Add([who, line.StartMs!.Value, line.EndMs!.Value]);
        }
        if (segments.Count > 1500) segments = segments.Where((_, index) => index % (segments.Count / 1500 + 1) == 0).ToList();
        return new { durationMs = timed.Max(line => line.EndMs!.Value), speakers, segments };
    }

    private void PublishMinutes() => PublishMinutes(progressTick: false);

    private void PublishMinutes(bool progressTick)
    {
        if (!MinutesWebHost.IsVisible || _minutesWeb is not { } web) return;
        if (_minutesLoading || Minutes.ReaderDetail is not { } detail)
        {
            _minutesProgress.Stop();
            _publishedMinutesStatus = null;
            web.Present(new { revision = MinutesRevision, status = "loading", wide = IsWideMinutes });
            return;
        }
        var meeting = detail.Meeting;
        var version = Minutes.ReaderVersion;
        var recording = progressTick ? _minutesRecording : ViewModel.Recordings.FirstOrDefault(row => row.Id == meeting.Id);
        var key = new MinutesDocumentKey(meeting.Id, version?.Id, detail.Source.InputVersion, version?.Artifact.DataJson,
            recording is not null, recording?.Model.AudioRetiredAtUtc);
        var running = meeting.Status is MinutesJobState.Queued or MinutesJobState.Generating;
        var writing = meeting.Status == MinutesJobState.Generating;
        var now = DateTimeOffset.UtcNow;
        var remainingSeconds = writing && meeting.Progress is { StartedAtUtc: { } began } timing
            ? timing.ExpectedSeconds - (now - began).TotalSeconds : 0;
        var estimate = remainingSeconds > 0 ? $"当前步骤预计还需约 {Math.Ceiling(remainingSeconds / 60):0} 分钟" : null;
        var progress = running ? meeting.Progress?.PercentAt(now) : null;
        var description = (running ? meeting.ProcessingStage : null) ?? (version is null ? Minutes.ReaderDescription : null);
        if (progressTick)
        {
            if (running && _minutesDocumentKey == key && _publishedMinutesStatus == meeting.Status)
                web.PresentProgress(MinutesRevision, progress, estimate, description);
            else PublishMinutes();
            return;
        }
        _minutesRecording = recording;
        _publishedMinutesStatus = meeting.Status;
        meeting = MeetingDisplayTitles.Show(meeting, MeetingTime.GetTimeZone(detail.Source.TimeZoneId), _services.Paths);
        if (_minutesDocumentKey != key)
        {
            _minutesUpdatedFrom = null;
            _minutesDocumentKey = key;
            _minutesRevision++;
            _minutesData = version is null ? null : ApprovedMinutesTemplate.ParseData(version.Artifact.DataJson);
            _minutesMyActions = [];
            _minutesDeadlines = [];
            _minutesFocus = [];
            _minutesParticipants = null;
            _minutesSpeakerReview = null;
            _minutesEvidenceView = null;
            MinutesFirstPaint = null;
            ClearMinutesEvidence();
        }

        var failed = meeting.Status is MinutesJobState.Failed or MinutesJobState.Uncertain;
        if (running && !_minutesProgress.IsEnabled) _minutesProgress.Start();
        if (!running) _minutesProgress.Stop();
        var start = MeetingTime.AtOffset(meeting.StartUtc, 0, detail.Source.TimeZoneId);
        var meta = new List<string> { start is { } time ? time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "时间待确认" };
        if (meeting.DurationMs is { } length) meta.Add("时长 " + MainViewModel.FormatTime(length));
        var deletionBlockReason = recording is null ? MissingMeetingRecordingForDeletion
            : recording.Model.DeletionBlockReason ?? (running ? "纪要处理中，完成后可删除。" : null);
        web.Present(new
        {
            revision = MinutesRevision, meetingId = meeting.Id, documentKey = version?.Id.ToString("N"), title = meeting.Title,
            wide = IsWideMinutes,
            sourceLabel = meeting.SourceLabel,
            audioRetired = recording?.Model.AudioRetiredAtUtc is { } retiredAt
                ? $"原始录音已于 {retiredAt.ToLocalTime():yyyy-MM-dd} 按保留期限清理，转写和纪要保留，不能再回放或重新转写。" : null,
            filter = recording?.Filter,
            deletionBlockReason,
            meta, data = _minutesData, nameLinks = version?.Artifact.NameLinks, myActionIndexes = _minutesMyActions,
            marks = _services.Pip.ReadMarks(meeting.Id).Select(offset =>
            {
                var line = FindPipMarkLine(detail.Source, offset);
                var facts = line is not null && version is not null && version.InputVersion == detail.Source.InputVersion
                    ? version.Artifact.Auxiliary.Highlights.Concat(version.Artifact.Auxiliary.DecisionEvidence ?? [])
                        .Where(point => point.LineIds.Contains(line.Id)).Select(point => point.Text)
                        .Concat((version.Artifact.Auxiliary.ActionEvidence ?? []).Where(action => action.LineIds.Contains(line.Id)).Select(action => action.Action)).ToArray() : [];
                return new { offset, time = MainViewModel.FormatTime(offset), quote = line?.Text, facts, canJump = recording is not null && line is not null };
            }).ToArray(),
            rhythm = recording is null ? null : SpeakingRhythm(detail.Source.Lines),
            agenda = AgendaStore.ForMeeting(_services.Paths.DataRoot, detail.Meeting.StartUtc, detail.Source.Lines),
            keywords = FocusKeywords.Load(_services.Paths.DataRoot),
            keywordHits = FocusKeywords.Hits(detail.Source.Lines, FocusKeywords.Load(_services.Paths.DataRoot)).Take(40)
                .Select(hit => new { offset = hit.Line.StartMs, time = MainViewModel.FormatTime(hit.Line.StartMs ?? 0), quote = hit.Line.Text, word = hit.Word }).ToArray(),
            participants = _minutesParticipants is { } people ? people.Speakers.Select(item => new
            {
                item.Name, kind = item.Kind.ToString(), item.SpeechMs, item.ConfirmedSpeechMs,
                share = people.Share(item.SpeechMs)
            }) : null,
            deadlines = _minutesDeadlines,
            personalFocus = _minutesFocus.Select((item, index) => new { item.Label, item.Text, item.Due, index, canJump = recording is not null && item.LineId is not null }).ToArray(),
            status = running ? "generating" : failed ? "failed" : version is null ? "empty" : "ready",
            statusText = TodayView.MinutesStateText(meeting),
            description,
            detail = failed ? meeting.Error : null,
            coverage = !meeting.IsComplete ? meeting.CoverageMessage : version?.Artifact.IsProvisional == true ? "分段稿 · 待核对"
                : version?.IsPartial == true ? "部分转写纪要" : null,
            archiveStatus = Minutes.ReaderArchive.Warning, notice = Minutes.ReaderNotice,
            progress, writing, estimate,
            allowPartial = !meeting.IsComplete,
            versionCount = detail.Versions.Count,
            history = Minutes.ReaderHistory,
            evidenceIndexes = _minutesEvidenceView?.Indexes,
            excerptSpeakers = _minutesEvidenceView?.ExcerptSpeakers,
            topicTimestamps = _minutesEvidenceView?.TopicTimestamps,
            voiceCandidates = recording is null ? [] : GetMinutesVoiceChoices(detail, _minutesEvidenceView?.Speakers),
            speakerReview = _minutesSpeakerReview,
            actions = new
            {
                transcript = recording is not null, edit = Minutes.ReaderCanEdit, metadata = true, history = Minutes.ReaderHasHistory,
                copy = version is not null, export = version is not null, archive = Minutes.ReaderArchive.Folder is not null,
                refreshArchive = Minutes.CanRefreshArchive,
                locateMinutes = Minutes.ReaderArchive.MinutesFile is not null,
                locateTranscript = Minutes.ReaderArchive.TranscriptFile is not null,
                regenerate = Minutes.ReaderCanGenerate && detail.CurrentVersion is not null,
                generate = Minutes.ReaderCanGenerate && detail.CurrentVersion is null,
                retry = Minutes.ReaderCanRetry,
                undoTitle = !_services.IsReviewOnly && meeting.CanUndoTitleBackfill,
                deleteMeeting = recording is not null && !_services.IsReviewOnly
            }
        });
    }

    private async Task<object?> HandleMinutesAsync(string method, JsonElement args)
    {
        if (!MinutesWebHost.IsVisible || _minutesLoading || Minutes.ReaderDetail is not { } detail ||
            args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("revision", out var revision) ||
            revision.ValueKind != JsonValueKind.String || revision.GetString() != MinutesRevision) return null;

        if (method is "timelinePlay" or "timelineRate" && args.TryGetProperty("rate", out var rate) &&
            rate.ValueKind == JsonValueKind.Number && rate.TryGetDouble(out var speed) && speed is 1 or 1.5 or 2)
            _minutesPlayer.SpeedRatio = speed;
        switch (method)
        {
            case "setKeywords" when args.TryGetProperty("words", out var words) && words.ValueKind == JsonValueKind.Array:
                FocusKeywords.Save(_services.Paths.DataRoot, words.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!));
                PublishMinutes();
                return null;
            case "painted":
                if (MinutesFirstPaint is null) MinutesFirstPaint = (detail.Meeting.Id, Stopwatch.GetTimestamp());
                if (_minutesRecording is { Model.AudioRetiredAtUtc: null } && _speakerReviewRevision != _minutesRevision)
                {
                    _speakerReviewRevision = _minutesRevision;
                    _ = LoadSpeakerReviewAsync(detail.Meeting.Id, _minutesRevision);
                }
                if (Minutes.ReaderVersion is { } version && _minutesData is { } data)
                {
                    if (_minutesFocusRevision != _minutesRevision)
                    {
                        _minutesFocusRevision = _minutesRevision;
                        _ = LoadMinutesFocusAsync(detail, version, data, _minutesRevision);
                    }
                    if (_minutesEvidenceViewRevision != _minutesRevision)
                    {
                        _minutesEvidenceViewRevision = _minutesRevision;
                        _ = LoadMinutesEvidenceViewAsync(detail, version, data, _minutesRevision);
                    }
                }
                break;
            case "action":
                // Native dialogs pump the dispatcher. Open them after the WebView callback has returned.
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (MinutesWebHost.IsVisible && !_minutesLoading && revision.GetString() == MinutesRevision)
                    await RunMinutesActionAsync(args, detail);
                break;
            case "evidence":
                return ShowMinutesEvidence(args, detail);
            case "timelinePlay" when args.TryGetProperty("offset", out var from) && from.TryGetInt64(out var at) && at >= 0:
                ClearMinutesEvidence();
                if (_minutesRecording is null)
                    return new { active = false, error = AgentEngine.MissingTranscriptRecordingMessage };
                var opening = _minutesEvidenceRevision;
                var engine = _services.Engine;
                var audio = await Task.Run(async () => (Tracks: engine.GetTranscriptPlaybackTracks(detail.Meeting.Id),
                    Document: await engine.GetTranscriptAsync(detail.Meeting.Id)));
                if (opening != _minutesEvidenceRevision || !MinutesWebHost.IsVisible) return null;
                _minutesPlayer.Play(audio.Tracks, engine.DecodePlaybackFileAsync, audio.Document.AudioSkips, at);
                goto case "timelineState";
            case "timelineState":
                return new { active = _minutesPlayer.IsActive, position = _minutesPlayer.PositionMs,
                    end = _minutesPlayer.EndMs ?? detail.Meeting.DurationMs, error = _minutesPlayer.Error };
            case "timelineStop":
                var stoppedAt = _minutesPlayer.PositionMs;
                ClearMinutesEvidence();
                return stoppedAt;
            case "pipMark" when args.TryGetProperty("offset", out var mark) && mark.TryGetInt64(out var offset)
                && _services.Pip.ReadMarks(detail.Meeting.Id).Contains(offset)
                && FindPipMarkLine(detail.Source, offset) is { } line:
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (MinutesWebHost.IsVisible && revision.GetString() == MinutesRevision)
                    await OpenTranscriptAtAsync(detail.Meeting.Id, line.UtteranceId.ToString("N"));
                break;
            case "evidencePlay" when ReadEvidenceSelection(args) == _minutesSelection && _minutesQuote is { } play:
                await PlayMinutesEvidenceAsync(detail.Meeting.Id, play.Line);
                break;
            case "evidenceJump" when ReadEvidenceSelection(args) == _minutesSelection && _minutesQuote is { } jump:
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (MinutesWebHost.IsVisible && ReferenceEquals(_minutesQuote, jump))
                    await OpenTranscriptAtAsync(detail.Meeting.Id, jump.Line.UtteranceId.ToString("N"));
                break;
            case "evidence-stop" when ReadEvidenceSelection(args) == _minutesSelection:
                _minutesEvidenceRevision++;
                _minutesPlayer.Stop();
                break;
            case "evidenceClose":
                ClearMinutesEvidence();
                break;
            case "voiceResolve" when ReadMinutesVoiceChoice(args, detail) is { } choice
                && args.TryGetProperty("accept", out var accept) && accept.ValueKind is JsonValueKind.True or JsonValueKind.False:
                return new { resolved = await _services.Engine.ResolveVoiceAdvisoryAsync(detail.Meeting.Id,
                    choice.LineId, choice.PersonId, accept.GetBoolean(), learnVoice: !_services.IsReviewOnly) };
            case "voiceJump" when ReadMinutesVoiceChoice(args, detail) is { } jumpChoice:
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (MinutesWebHost.IsVisible && revision.GetString() == MinutesRevision)
                    await OpenTranscriptAtAsync(detail.Meeting.Id, jumpChoice.LineId.ToString("N"));
                break;
            case "speakerReviewPlay" when ReadSpeakerReviewCard(args) is { } preview:
                await PlaySpeakerReviewAsync(detail.Meeting.Id, preview);
                break;
            case "speakerReviewStop":
                if (_speakerReviewPreview.HasValue) ClearMinutesEvidence();
                break;
            case "speakerReviewConfirm" when ReadSpeakerReviewCard(args) is { } card:
                return await ConfirmSpeakerReviewAsync(detail.Meeting.Id, card, args);
            case "speakerReviewNoise" when ReadSpeakerReviewCard(args) is { } noiseCard
                && args.TryGetProperty("scopeToken", out var noiseScope)
                && noiseScope.ValueKind == JsonValueKind.String && noiseScope.GetString() == noiseCard.NoiseScopeToken:
                return new { markedCount = await MarkSpeakerReviewNoiseAsync(detail.Meeting.Id, noiseCard) };
        }
        return null;
    }

    private async Task LoadMinutesEvidenceViewAsync(MeetingDetail detail, MinutesVersion version, JsonObject data, long revision)
    {
        try
        {
            var view = await Task.Run(() =>
            {
                var frozen = version.InputVersion == detail.Source.InputVersion ? null : _services.Meetings.GetMinutesEvidenceSource(version);
                var speakers = new MinutesReaderSpeakers(detail.Source);
                var evidence = new MinutesEvidenceView(frozen, speakers, MinutesSourceEvidence.AvailableIndexes(detail, version, data, frozen),
                    speakers.ExcerptNames(version, data, frozen), GetDiscussionTimestamps(detail, version, data, frozen));
                return (evidence, MeetingParticipants.From(detail.Source));
            });
            if (revision != _minutesRevision || _minutesLoading) return;
            (_minutesEvidenceView, _minutesParticipants) = view;
            PublishMinutes();
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException
            or JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            Debug.WriteLine("Minutes evidence view unavailable: " + error.Message);
        }
    }

    private async Task LoadMinutesFocusAsync(MeetingDetail detail, MinutesVersion version, JsonObject data, long revision)
    {
        try
        {
            var (items, own, deadlines) = await Task.Run(async () =>
            {
                var selfId = _services.FollowUps.ConfiguredSelfPersonId;
                var profile = await _services.Profiles.GetMinutesFocusAsync();
                var actions = data["actions"] as JsonArray ?? [];
                var own = actions.Select((action, index) => (Action: action as JsonObject, Index: index))
                    .Where(row => row.Action is not null && MinutesSourceEvidence.MatchAction(version, row.Action) is { } evidence
                        && (profile.OwnsAction(evidence) || selfId is { } self && evidence.Assignment == "assigned"
                            && string.Equals(evidence.OwnerIdentity, "person:" + self.ToString("N"), StringComparison.OrdinalIgnoreCase)))
                    .Select(row => row.Index).ToArray();
                var deadlines = actions.Select(action => FollowUpDeadlineResolver.Resolve((string?)action?["due"],
                    detail.Source.StartUtc, detail.Source.TimeZoneId, TimeOnly.MinValue) is { IsTentative: false } due ? due.DueUtc : null).ToArray();
                return (profile.ForMeeting(detail with { CurrentVersion = version }), own, deadlines);
            });
            if (revision != _minutesRevision || _minutesLoading) return;
            _minutesFocus = items;
            _minutesMyActions = own;
            _minutesDeadlines = deadlines;
            if (items.Count > 0 || own.Length > 0 || deadlines.Any(date => date.HasValue)) PublishMinutes();
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException
            or JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            Debug.WriteLine("Personal minutes focus unavailable: " + error.Message);
        }
    }

    private static TopicTimestamps[] GetDiscussionTimestamps(MeetingDetail detail, MinutesVersion version,
        JsonObject data, MeetingTranscript? frozen)
    {
        var source = version.InputVersion == detail.Source.InputVersion ? detail.Source : frozen;
        if (source is null || source.SpeakerExclusionVersion != detail.Source.SpeakerExclusionVersion) return [];
        var lineTimes = source.Lines.Where(line => line is { ReliableTiming: true, StartMs: >= 0, RecognitionWarning: null })
            .ToDictionary(line => line.Id, line => line.StartMs!.Value, StringComparer.Ordinal);
        var knownTimes = lineTimes.Values.ToLookup(value => MainViewModel.FormatTime(value), StringComparer.Ordinal);
        var chapters = Rows(data, "chapters").Where(chapter => knownTimes.Contains(Text(chapter, "at")))
            .ToLookup(chapter => Key(Text(chapter, "title")), StringComparer.Ordinal);
        var evidence = version.Artifact.Auxiliary.Highlights.Concat(version.Artifact.Auxiliary.DecisionEvidence ?? [])
            .ToLookup(point => Key(point.Text), StringComparer.Ordinal);
        return Rows(data, "topics").Select(topic =>
        {
            var groups = Rows(topic, "groups").Select(group =>
            {
                var supported = Rows(group, "items").Select(item => EvidenceTime(Text(item, "text"))).Where(time => time.HasValue);
                return (Chapter: ChapterTime(Text(group, "title")), Evidence: supported.Min());
            }).ToArray();
            var topicTime = ChapterTime(Text(topic, "title")) ?? groups.Select(group => group.Evidence).Min();
            return new TopicTimestamps(topicTime, groups.Select(group => group.Chapter ?? group.Evidence).ToArray());
        }).ToArray();

        long? ChapterTime(string title) => title.Length > 0 && chapters[Key(title)]
            .Select(chapter => Text(chapter, "at")).Distinct(StringComparer.Ordinal).Take(2).ToArray() is [var time] ? knownTimes[time].Min() : null;
        long? EvidenceTime(string text) => evidence[Key(text)].Take(2).ToArray() is [var point]
            ? point.LineIds.Where(lineTimes.ContainsKey).Select(id => (long?)lineTimes[id]).Min() : null;
        static string Key(string value) => value.Replace("**", "", StringComparison.Ordinal).Normalize(NormalizationForm.FormKC).Trim();
        static string Text(JsonObject item, string key) => item[key]?.GetValue<string>() ?? "";
        static IEnumerable<JsonObject> Rows(JsonObject item, string key) => (item[key] as JsonArray ?? []).OfType<JsonObject>();
    }

    private async Task RunMinutesActionAsync(JsonElement args, MeetingDetail detail)
    {
        var action = args.GetProperty("action").GetString();
        switch (action)
        {
            case "back":
                NavigateBack();
                break;
            case "history" when Minutes.ReaderHasHistory:
                Minutes.OpenReaderHistory();
                break;
            case "previousVersion" when _minutesUpdatedFrom is { } previous:
                Minutes.OpenReaderHistory(previous);
                break;
            case "previewVersion" when args.TryGetProperty("version", out var version) && version.TryGetGuid(out var versionId):
                Minutes.PreviewReaderVersion(versionId);
                break;
            case "closeHistory":
                Minutes.CloseReaderHistory();
                break;
            case "edit" when Minutes.ReaderCanEdit:
            case "metadata":
                Minutes.CloseReaderHistory();
                _minutesNativeWorkspace = true;
                SetMinutesReaderVisible(false);
                Minutes.OpenReaderWorkspace(action);
                break;
            case "transcript":
                if (_minutesRecording is null)
                {
                    _minutesWeb?.Notify(AgentEngine.MissingTranscriptRecordingMessage, "warning");
                    break;
                }
                try { await OpenTranscriptAsync(detail.Meeting.Id); }
                catch (InvalidOperationException error) when (error.Message == AgentEngine.MissingTranscriptRecordingMessage)
                {
                    await ViewModel.RefreshAsync();
                    if (Minutes.MeetingId == detail.Meeting.Id)
                        _minutesWeb?.Notify(error.Message, "warning");
                }
                break;
            case "setFilter" when !_services.IsReviewOnly && args.TryGetProperty("enabled", out var enabled)
                && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False:
                var row = ViewModel.Recordings.FirstOrDefault(r => r.Id == detail.Meeting.Id);
                if (row?.Filter is not { Lock: null } filter) break;
                await ViewModel.Engine.ConfigureMicrophoneFilterAsync(row.Id, enabled.GetBoolean(), filter.Known);
                await ViewModel.RefreshAsync();
                break;
            case "fixFilter":
                await ResolveMicrophoneFilterAsync(detail.Meeting.Id);
                break;
            case "undoTitle" when detail.Meeting.CanUndoTitleBackfill:
                await UndoAutomaticTitleAsync(detail.Meeting.Id);
                break;
            case "deleteMeeting":
                await DeleteRecordingsWithConfirmationAsync([detail.Meeting.Id], fromMeeting: true);
                break;
            case "focusJump" when args.TryGetProperty("index", out var index) && index.TryGetInt32(out var position)
                && position >= 0 && position < _minutesFocus.Count && _minutesFocus[position].LineId is { } line:
                await OpenTranscriptAtAsync(detail.Meeting.Id, line);
                break;
            case "participantJump" when args.TryGetProperty("index", out var participantIndex) && participantIndex.TryGetInt32(out var person)
                && _minutesParticipants is { Speakers: var participants } && person >= 0 && person < participants.Count:
                await OpenParticipantTranscriptAsync(detail.Meeting.Id, participants[person]);
                break;
            case "copy" or "exportHtml" or "exportText" or "openHtml" when Minutes.ReaderVersion is not null:
            case "archive" or "locateMinutes" or "locateTranscript" or "refreshArchive" or "generate" or "regenerate" or "retry" or "restoreVersion":
                if (action is "regenerate" or "retry") Minutes.CloseReaderHistory();
                var before = Minutes.ReaderNotice;
                await Minutes.RunReaderActionAsync(action, args.TryGetProperty("allowPartial", out var allow) && allow.ValueKind == JsonValueKind.True);
                if (Minutes.ReaderNotice is { Length: > 0 } notice && before != notice) _minutesWeb?.Notify(notice);
                break;
        }
    }

    internal async Task<bool> ConfirmRetranscriptionAsync(RecordingSummary recording)
    {
        if (_services.IsReviewOnly || recording.RetranscriptionBlockReason is not null) return false;
        var dialog = new RetranscriptionDialog(recording) { Owner = this };
        if (dialog.ShowDialog() != true) return false;
        await _services.Engine.RetranscribeAsync(recording.Id, dialog.SeparateChannels);
        SetStatus(_services.Engine.IsPaused ? "已加入重新转写队列。请恢复队列后继续。" : "已加入重新转写队列。");
        return true;
    }

    private async Task RetranscribeByChannelAsync(Guid id)
    {
        var answer = System.Windows.MessageBox.Show(this,
            string.Join(Environment.NewLine + Environment.NewLine,
                "将丢弃本场现有转写，按麦克风和电脑声音两路重新转写，完成后重新整理纪要。",
                "会重新调用转写服务和文字服务，产生费用；本场转写里手动改过的文字和人名会被覆盖。",
                "确定继续吗？"),
            "按声道重新转写", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK) return;
        await _services.Engine.RetranscribeByChannelAsync(id);
        _pendingMinutesRegeneration.Add(id);
        SetStatus("已开始按声道重新转写，完成后会自动重新整理纪要。");
    }

    internal async Task ResolveMicrophoneFilterAsync(Guid id)
    {
        var action = ViewModel.Recordings.FirstOrDefault(row => row.Id == id)?.Filter?.Action;
        if (action == "按声道重新转写") await RetranscribeByChannelAsync(id);
        else if (action == "去设置本人") await OpenMeAsync();
        else if (action == "检查本地模型") Navigate(AppPage.Settings);
        else if (action is "确认声道" or "去补声音样本")
        {
            if (Pages.SelectedIndex != (int)AppPage.Transcript || Detail.LibraryRecordingId != id) await OpenTranscriptAsync(id);
            Detail.FocusFilterAction(id, action);
        }
    }

    private object? ShowMinutesEvidence(JsonElement args, MeetingDetail detail)
    {
        ClearMinutesEvidence();
        if (ReadEvidenceSelection(args) is not { } selection || Minutes.ReaderVersion is not { } version
            || _minutesData is not { } data || _minutesEvidenceView is not { } view) return null;
        var quote = MinutesSourceEvidence.Resolve(detail, version, data, selection.Kind, selection.Index, selection.Text, view.FrozenSource);
        if (quote is null) return null;
        _minutesSelection = selection;
        _minutesQuote = quote;
        return new
        {
            lineId = quote.Line.UtteranceId.ToString("N"), speaker = view.Speakers.Display(quote.Line), time = LineTime(quote.Line), text = quote.Line.Text,
            before = Context(quote.Before, view.Speakers), after = Context(quote.After, view.Speakers),
            voiceCandidate = _minutesRecording is null ? null : GetMinutesVoiceChoice(detail, quote.Line, view.Speakers),
            canPlay = _minutesRecording is not null && quote.Line is { ReliableTiming: true, StartMs: >= 0 and { } start, EndMs: { } end } && end > start,
            canJump = _minutesRecording is not null && quote.Line.UtteranceId != Guid.Empty
        };
    }

    private static MinutesVoiceChoice[] GetMinutesVoiceChoices(MeetingDetail detail, MinutesReaderSpeakers? speakers) =>
        speakers is null || detail.VoiceCandidates is not { Count: > 0 } ? []
            : detail.Source.Lines.Select(line => GetMinutesVoiceChoice(detail, line, speakers)).OfType<MinutesVoiceChoice>()
                .DistinctBy(choice => choice.Group, StringComparer.Ordinal).ToArray();

    private static MinutesVoiceChoice? GetMinutesVoiceChoice(MeetingDetail detail, MeetingLine line, MinutesReaderSpeakers speakers) =>
        detail.VoiceCandidates?.GetValueOrDefault(line.UtteranceId) is { } candidate
            ? new(line.UtteranceId, candidate.PersonId, candidate.Name, (line.SpeakerIdentity ?? line.Id) + "/" + candidate.PersonId.ToString("N"),
                speakers.Display(line), LineTime(line), line.Text)
            : null;

    private static (Guid LineId, Guid PersonId)? ReadMinutesVoiceChoice(JsonElement args, MeetingDetail detail) =>
        args.TryGetProperty("lineId", out var line) && line.ValueKind == JsonValueKind.String && line.TryGetGuid(out var lineId)
        && args.TryGetProperty("personId", out var person) && person.ValueKind == JsonValueKind.String && person.TryGetGuid(out var personId)
        && detail.VoiceCandidates?.GetValueOrDefault(lineId)?.PersonId == personId
            ? (lineId, personId)
            : null;

    private static EvidenceSelection? ReadEvidenceSelection(JsonElement args) =>
        args.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String &&
        args.TryGetProperty("index", out var index) && index.ValueKind == JsonValueKind.Number && index.TryGetInt32(out var position) &&
        args.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
            ? new(kind.GetString()!, position, text.GetString()!) : null;

    private static string LineTime(MeetingLine line) => line.ReliableTiming && line.StartMs is { } offset
        ? MainViewModel.FormatTime(offset) : "时间未确认";

    private static MeetingLine? FindPipMarkLine(MeetingTranscript transcript, long offset) =>
        transcript.Lines.Where(line => line.ReliableTiming && line.StartMs <= offset && line.EndMs >= offset - 6000)
            .MaxBy(line => line.StartMs);
    private static object? Context(MeetingLine? line, MinutesReaderSpeakers speakers) => line is null
        ? null : new { speaker = speakers.Display(line), time = LineTime(line), text = line.Text };

    private async Task PlayMinutesEvidenceAsync(Guid meeting, MeetingLine line)
    {
        if (!line.ReliableTiming || line.StartMs is not { } start || line.EndMs is not { } end || start < 0 || end <= start) return;
        ClearSpeakerReviewPreview();
        _minutesPlayer.SpeedRatio = 1;
        var request = ++_minutesEvidenceRevision;
        _minutesPlayer.Stop();
        _minutesWeb?.PlaybackState("opening");
        try
        {
            var engine = _services.Engine;
            var document = await Task.Run(() => engine.GetTranscriptAsync(meeting));
            var selected = document.Utterances.FirstOrDefault(u => u.Id == line.UtteranceId);
            if (selected is null || selected.StartMs != start || selected.EndMs != end || selected.DisplayText.Trim() != line.Text.Trim())
                throw new InvalidOperationException("原始转写已更新，请重新打开纪要定位这句。");
            var tracks = await AudioPreviewPlayer.ExcerptTracksAsync(engine, document, selected);
            if (request == _minutesEvidenceRevision && MinutesWebHost.IsVisible)
                _minutesPlayer.Play(tracks, engine.DecodePlaybackFileAsync, document.AudioSkips, start, end);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            if (request == _minutesEvidenceRevision && MinutesWebHost.IsVisible) _minutesWeb?.PlaybackState("failed", error.Message);
        }
    }

    private void ClearMinutesEvidence()
    {
        ClearSpeakerReviewPreview();
        _minutesEvidenceRevision++;
        _minutesSelection = null;
        _minutesQuote = null;
        _minutesPlayer.Stop();
    }

    private void PublishMinutesPlayback()
    {
        var error = _minutesPlayer.Error;
        var state = error is not null ? "failed" : _minutesPlayer.IsOpening ? "opening" : _minutesPlayer.IsActive ? "playing" : "stopped";
        if (state == _minutesPlaybackState && error == _minutesPlaybackError) return;
        _minutesPlaybackState = state;
        _minutesPlaybackError = error;
        if (!MinutesWebHost.IsVisible) return;
        if (_speakerReviewPreview is { } id)
        {
            _minutesWeb?.SpeakerReviewPlayback(id, state, error);
            if (state is "stopped" or "failed") _speakerReviewPreview = null;
        }
        else _minutesWeb?.PlaybackState(state, error);
    }
}
