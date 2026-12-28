using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App.Views;

public partial class RecordingDetailView
{
    private WebSurface? _review;
    private string? _reviewRoot;
    private bool _classicRequested, _reviewWriting, _reviewFailed;
    private Guid? _reviewFocus, _playOnReady;
    private (Guid Recording, Guid Token)? _reviewUndo;
    private readonly Dictionary<Guid, (Guid Recording, string Text, string Original)> _webDrafts = [];
    private TranscriptDocument? _sentDocument;
    private long _pageSerial, _reviewEntry;
    private bool _loadingReview, _awaitingReview;
    private bool ReviewPresented => Reviewing && !_awaitingReview && _sentDocument is not null;

    internal AudioPreviewPlayer ReviewPlaybackForChecks => _reviewPlayer;
    internal WebSurface? ReviewForChecks => _review;
    internal long PresentedRevisionForChecks => ReviewPresented ? _pageSerial : 0;
    private bool Reviewing => IsVisible && TranscriptWeb.IsVisible && !_loadingReview && !_classicRequested && _review?.IsReady == true;

    // Invalidate before reading a new recording, even if it has the same ID.
    // The old rendered document must never become interactive on a new visit.
    private void InvalidateReview()
    {
        _reviewEntry++;
        _pageSerial++;
        _sentDocument = null;
        _awaitingReview = true;
        _reviewFocus = _playOnReady = null;
        ReviewLoading.Visibility = Visibility.Visible;
        _review?.ShowContent(false);
    }

    private void PresentReview()
    {
        if (!Reviewing || _review!.IsSuspended || _sentDocument is not null || _document is null) return;
        _awaitingReview = true;
        SendReviewDocument();
    }

    private async Task CheckReviewEntryAsync(long entry)
    {
        await Task.Delay(8000);
        if (_review is null || !IsVisible || _classicRequested || !_awaitingReview || entry != _reviewEntry) return;
        ShowClassicReview();
        UiFeedback.Show(Notice, "回听页未能显示本场内容，已打开本场原文工具。", StatusTone.Warning);
    }

    private void OpenReviewDocument()
    {
        _classicRequested = false;
        _samplesFor = null;
        _reviewSamples.Clear();
        ShowReviewWhenReady();
    }

    private void ShowReviewWhenReady()
    {
        if (_document is null || _loadingReview || !IsVisible || !App.WebUiEnabled || _classicRequested || _reviewFailed || _reviewRoot is null) return;
        TranscriptWeb.Visibility = Visibility.Visible;
        DetailScroll.Visibility = Visibility.Collapsed;
        if (_review is null)
        {
            _review = new WebSurface(TranscriptWeb, Path.Combine(_reviewRoot, "cache", "web-ui"), "transcript.html", HandleReviewAsync);
            _review.PageReady += (_, _) =>
            {
                _waveKey = default;
                StopReviewAudio();
                _sentDocument = null;
                _awaitingReview = true;
                _ = CheckReviewEntryAsync(++_reviewEntry);
                PresentReview();
            };
            _review.PageEntered += (_, _) => PresentReview();
            _review.Failed += (_, _) =>
            {
                _reviewFailed = true;
                ShowClassicReview();
                UiFeedback.Show(Notice, "回听页面加载失败，已切换为原文工具。", StatusTone.Warning);
            };
            _reviewPlayer.Changed += ReviewAudioChanged;
            _reviewPlayer.Completed += ReviewAudioCompleted;
            _ = _review.StartAsync();
        }
        else PresentReview();
        if (_awaitingReview) _ = CheckReviewEntryAsync(_reviewEntry);
    }

    internal void DisposeReview()
    {
        StopReviewAudio();
        _review?.Dispose();
        _review = null;
    }

    private void ShowClassicReview()
    {
        StopReviewAudio();
        InvalidateReview();
        _classicRequested = true;
        TranscriptWeb.Visibility = Visibility.Collapsed;
        DetailScroll.Visibility = Visibility.Visible;
        ReturnToTranscript.Visibility = App.WebUiEnabled && !_reviewFailed ? Visibility.Visible : Visibility.Collapsed;
        UpdateLayoutMode();
    }

    private void ReturnToTranscript_Click(object sender, RoutedEventArgs e)
    {
        if (_drafts.Any(x => _savedTexts.TryGetValue(x.Key, out var text) && x.Value.Text != text &&
            _document?.AllUtterances.Any(l => l.Id == x.Key) == true))
        {
            UiFeedback.Show(Notice, "请先保存或还原当前原文修订，再返回回听。", StatusTone.Warning);
            return;
        }
        StopPlayback();
        LeaveMicrophoneReview();
        ClearParticipantLines();
        _classicRequested = false;
        if (Sentences.SelectedItem is UtteranceRow row) _reviewFocus = row.Model.Id;
        ShowReviewWhenReady();
    }

    private void ForgetWebRecording(TranscriptDocument document)
    {
        foreach (var entry in _webDrafts.Where(d => d.Value.Recording == document.Recording.Id).ToArray())
            _webDrafts.Remove(entry.Key);
        _loadingReview = false;
        InvalidateReview();
        _samplesFor = null;
        _reviewSamples.Clear();
        _review?.Push("forget", new { id = document.Recording.Id, revision = _pageSerial });
    }

    internal bool ReviewShortcut(string command)
    {
        if (!TranscriptWeb.IsVisible) return false;
        if (ReviewPresented)
            _review!.Push("shortcut", new { command, recordingId = _sentDocument!.Recording.Id, revision = _pageSerial });
        return true;
    }

    private void FocusWebLine(Guid id)
    {
        _reviewFocus = id;
        if (!ReviewPresented) return;
        _review!.Push("focus", new { recordingId = _document?.Recording.Id, revision = _pageSerial, id });
        _reviewFocus = null;
    }

    private void PushReviewFilter()
    {
        if (Reviewing && _sentDocument is not null && _participantFilter is { } f)
            _review!.Push("participants", new { recordingId = f.RecordingId, revision = _pageSerial, ids = f.LineIds, label = f.Label });
    }

    // Compare only the state presented by the reader. Frequent background progress events
    // must not reset selection, unsaved inputs or an in-progress speaker review.
    private void NotifyReviewChange(TranscriptDocument? before, TranscriptDocument after)
    {
        if (!Reviewing || _sentDocument is null || _reviewWriting || before is null) return;
        if (before.Recording.Name == after.Recording.Name && before.Recording.State == after.Recording.State &&
            before.Recording.DurationMs == after.Recording.DurationMs && before.Recording.AudioRetiredAtUtc == after.Recording.AudioRetiredAtUtc &&
            before.MeetingStartUtc == after.MeetingStartUtc && before.MeetingTimeZoneId == after.MeetingTimeZoneId &&
            before.HasMeetingPageAttribution == after.HasMeetingPageAttribution &&
            SameReport(before.SpeakerReview, after.SpeakerReview) &&
            before.PersonNames.Count == after.PersonNames.Count && before.PersonNames.All(k => after.PersonNames.GetValueOrDefault(k.Key) == k.Value)
            && before.Utterances.Count == after.Utterances.Count && before.AudioSkips.SequenceEqual(after.AudioSkips)
            && before.Utterances.Zip(after.Utterances).All(pair => SameLine(pair.First, pair.Second))) return;
        SendReviewDocument();
    }

    private static bool SameReport(SpeakerReviewSummary? a, SpeakerReviewSummary? b) => a == b ||
        a != null && b != null && a.Evidence == b.Evidence && a.Detail == b.Detail && a.Conflicts.SetEquals(b.Conflicts) &&
        a.Matches.Count == b.Matches.Count && a.Matches.All(pair => b.Matches.GetValueOrDefault(pair.Key) == pair.Value);

    private static bool SameLine(Utterance a, Utterance b) =>
        a.Id == b.Id && a.DisplayText == b.DisplayText && a.PersonId == b.PersonId && a.IdentitySource == b.IdentitySource &&
        a.IsLocked == b.IsLocked && a.StartMs == b.StartMs && a.EndMs == b.EndMs && a.IsOverlapping == b.IsOverlapping &&
        a.MeetingSpeakerKey == b.MeetingSpeakerKey && a.MeetingSpeakerNumber == b.MeetingSpeakerNumber &&
        a.RecognitionWarning == b.RecognitionWarning && a.TimingWarning == b.TimingWarning && a.VoiceEnrollmentSuppressed == b.VoiceEnrollmentSuppressed &&
        a.AdvisoryPersonId == b.AdvisoryPersonId && PageSpeakerName(a) == PageSpeakerName(b) &&
        a.MeetingPageSuggestion == b.MeetingPageSuggestion && a.MeetingPageSpeakerSource == b.MeetingPageSpeakerSource &&
        a.MeetingPageConfidence == b.MeetingPageConfidence && a.VoiceRecheckPending == b.VoiceRecheckPending &&
        (a.RejectedVoicePersonIds ?? []).SequenceEqual(b.RejectedVoicePersonIds ?? []);

    private void SendReviewDocument()
    {
        if (!Reviewing || _document is not { } doc) return;
        _review!.Push("document", ReviewModel(doc));
        StartReviewWave(doc);
    }

    private static bool Timed(Utterance l) => l.TimingWarning is null && l.StartMs >= 0 && l.EndMs > l.StartMs;

    private object ReviewModel(TranscriptDocument doc)
    {
        _sentDocument = doc;
        var revision = ++_pageSerial;
        var self = _readSelfPersonId();
        var start = MeetingTime.AtOffset(doc.MeetingStartUtc, 0, doc.MeetingTimeZoneId);
        var durationMs = ReviewDuration(doc);
        var rows = Sentences.Items.OfType<UtteranceRow>().ToDictionary(r => r.Model.Id);
        var groups = new Dictionary<string, int>(StringComparer.Ordinal);
        var labels = new List<string>();
        var lines = doc.Utterances.Select(l =>
        {
            var name = TranscriptSpeakerName(doc, l, self);
            var group = TranscriptAssignmentTargets.Group(l, TranscriptAssignmentScope.MeetingSpeaker);
            var person = PageSpeakerName(l) is null ? l.PersonId : null;
            // A retrospective name is not evidence that two anonymous segments share one voice.
            var key = person is { } id ? "person:" + id : PageSpeakerName(l) is { } shown ? "page:" + shown :
                l.MeetingPageSuggestion is { } hint ? "candidate:" + hint.DisplayName + ":" + group :
                group ?? (l.MeetingSpeakerNumber is { } no ? "number:" + no : "unassigned");
            if (!groups.TryGetValue(key, out var p)) { groups.Add(key, p = labels.Count); labels.Add(name); }
            var valid = Timed(l);
            var learn = LearningReason(l, doc);
            var row = rows.GetValueOrDefault(l.Id) ?? new UtteranceRow(l, name);
            var clock = valid ? MeetingTime.AtOffset(doc.MeetingStartUtc, l.StartMs, doc.MeetingTimeZoneId) : null;
            var draft = _webDrafts.TryGetValue(l.Id, out var entry) ? entry : default;
            var match = doc.SpeakerReview?.Matches.GetValueOrDefault(l.Id);
            var conflict = doc.SpeakerReview?.Conflicts.Contains(l.Id) == true;
            return new
            {
                uid = l.Id, filterKey = key, p, t = l.DisplayText, original = l.OriginalText, edited = l.EditedText is not null,
                draft = draft.Text, draftBase = draft.Original,
                a = valid ? l.StartMs / 1000.0 : null, b = valid ? l.EndMs / 1000.0 : null, valid,
                wall = clock?.ToString(clock?.Date == start?.Date ? "HH:mm:ss" : "MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                personId = person, group, locked = l.IsLocked, manual = l.IdentitySource == IdentitySource.Manual,
                bulk = TranscriptAssignmentTargets.Eligible(l, null), learn = learn is null && !_vm.IsReviewOnly,
                reason = learn, rejected = l.RejectedVoicePersonIds ?? [], overlap = l.IsOverlapping,
                status = row.Identity, warning = l.RecognitionWarning ?? l.TimingWarning, evidence = row.ReadingTip,
                speakerTip = conflict ? "姓名依据冲突，已跳过页面标注，请试听核对。" :
                    PageSpeakerName(l) != null || l.MeetingPageSuggestion != null ? row.SpeakerEvidenceTip : match?.Reason,
                advisoryId = !_vm.IsReviewOnly && !conflict && row.HasVoiceCandidate ? l.AdvisoryPersonId : null,
                match, candidate = conflict ? "姓名依据冲突" :
                    row.VoiceCandidateName is { } candidate ? "声纹候选 · " + candidate :
                    match != null && l.MeetingPageSuggestion == null && l.AdvisoryPersonId == null ? "同组候选 · " + match.Name : null,
                stamp = row.HasStamp ? row.StampLabel : null,
                stampTitle = row.HasStamp ? row.StampTip : null
            };
        }).ToArray();
        return new
        {
            id = doc.Recording.Id, revision, title = doc.Recording.Name, durationMs, readOnly = _vm.IsReviewOnly,
            state = MainViewModel.StateText(doc.Recording.State), error = doc.Recording.Error,
            start = start?.ToString("yyyy年M月d日 HH:mm:ss", CultureInfo.InvariantCulture),
            noAudio = doc.Recording.AudioRetiredAtUtc.HasValue,
            lines, names = labels, people = doc.PersonNames.OrderBy(k => k.Value).Select(k => new { id = k.Key, name = k.Value }).ToArray(),
            speakerReport = SpeakerReport(doc), canRevokePage = doc.HasMeetingPageAttribution && !_vm.IsReviewOnly,
            canUndo = _reviewUndo?.Recording == doc.Recording.Id, entering = _awaitingReview,
            participant = _participantFilter is { } f && f.RecordingId == doc.Recording.Id ? new { label = f.Label, ids = f.LineIds } : null,
            excluded = doc.AudioSkips, sampleCount = _samplesFor == doc.Recording.Id ? (int?)_reviewSamples.Count : null
        };
    }

    private static string? LearningReason(Utterance line, TranscriptDocument doc) =>
        doc.Recording.AudioRetiredAtUtc.HasValue ? "录音已清理" : AgentEngine.TranscriptReviewLearningReason(line);

    private async Task<object?> HandleReviewAsync(string method, JsonElement args)
    {
        // A late receipt can only acknowledge its own snapshot. Do not replay
        // requests or relax the ID/version checks for audio or writes.
        if (method == "rendered")
        {
            if (Reviewing && _awaitingReview && _sentDocument is { } sent && _document?.Recording.Id == sent.Recording.Id &&
                args.GetProperty("recordingId").GetGuid() == sent.Recording.Id && args.GetProperty("revision").GetInt64() == _pageSerial)
            {
                _awaitingReview = false;
                _review!.ShowContent(true);
                ReviewLoading.Visibility = Visibility.Collapsed;
                if (_reviewFocus is { } focusId) FocusWebLine(focusId);
                if (_playOnReady is { } playId)
                    _review.Push("playLine", new { recordingId = sent.Recording.Id, revision = _pageSerial, id = playId });
                _playOnReady = null;
            }
            return null;
        }
        if (!ReviewPresented || _sentDocument is not { } doc || _document?.Recording.Id != doc.Recording.Id ||
            args.GetProperty("recordingId").GetGuid() != doc.Recording.Id || args.GetProperty("revision").GetInt64() != _pageSerial)
            throw new InvalidOperationException("转写已更新，请在当前页面重试。");
        var id = doc.Recording.Id;
        var serial = _pageSerial;
        switch (method)
        {
            case "audio": return await HandleReviewAudioAsync(doc, args);
            case "samples": return await ReadReviewSamplesAsync(doc);
            case "copy": System.Windows.Clipboard.SetText(ReviewQuote(doc, args.GetProperty("uid").GetGuid())); return null;
            case "export": await ExportReviewAsync(doc, args); return null;
            case "speakerFilter": FilterSpeakerReview(doc, args.GetProperty("key").GetString()); return null;
            case "unfilter": _participantFilter = null; RefreshNames(); return null;
            case "advanced":
                if (_webDrafts.Values.Any(d => d.Recording == id)) throw new InvalidOperationException("请先保存或取消本场文字修订。");
                ShowClassicReview();
                if (args.TryGetProperty("uid", out var focus) && focus.TryGetGuid(out var uid)) SelectUtterance(uid);
                return null;
            case "draft":
                var line = ReviewLine(doc, args.GetProperty("uid").GetGuid());
                var draft = args.GetProperty("text").GetString();
                if (draft is null || draft == line.DisplayText) _webDrafts.Remove(line.Id);
                else _webDrafts[line.Id] = (id, draft, args.GetProperty("original").GetString() ?? line.DisplayText);
                return null;
            case "reload":
                await RefreshTranscriptAsync(id);
                if (serial != _pageSerial || _document?.Recording.Id != id) return null;
                return ReviewModel(_document);
        }

        if (_vm.IsReviewOnly) throw new InvalidOperationException("当前为离线核对模式，请在原文工具中操作。");
        if (_reviewWriting) throw new InvalidOperationException("正在保存，请稍后再试。");
        _reviewWriting = true;
        try
        {
            switch (method)
            {
                case "edit":
                {
                    var l = ReviewLine(doc, args.GetProperty("uid").GetGuid());
                    var original = args.GetProperty("original").GetString();
                    var text = args.GetProperty("text").GetString();
                    if (text is not null && string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("请输入发言内容。");
                    var latest = await _vm.Engine.GetReviewTranscriptAsync(id);
                    if (serial != _pageSerial || ReviewLine(latest, l.Id).DisplayText != original)
                        throw new InvalidOperationException("原文已更新。请复制保留草稿，刷新后再核对。");
                    await _vm.Engine.UpdateTextAsync(l.Id, text);
                    if (text is not null) LearnTerms([(l.DisplayText, text)]);
                    _webDrafts.Remove(l.Id);
                    _drafts.Remove(l.Id);
                    if (_editingUtterance == l.Id)
                    {
                        _populating = true;
                        Editor.Text = text ?? l.OriginalText;
                        _populating = false;
                    }
                    break;
                }
                case "resolveCandidate":
                {
                    var turn = ReviewLine(doc, args.GetProperty("uid").GetGuid());
                    var person = args.GetProperty("person").GetGuid();
                    if (turn.AdvisoryPersonId != person || PageSpeakerName(turn) is not null ||
                        doc.SpeakerReview?.Conflicts.Contains(turn.Id) == true || turn.PersonId is not null)
                        throw new InvalidOperationException("候选已变化，请刷新后核对。");
                    var resolved = await _vm.Engine.ResolveSingleAdvisoryAsync(id, turn.Id, person, args.GetProperty("accept").GetBoolean());
                    if (resolved) _reviewUndo = null;
                    return new { resolved };
                }
                case "assign": return await AssignWebAsync(doc, args);
                case "undoAssign":
                    if (_reviewUndo is not { } undo || undo.Recording != id) throw new InvalidOperationException("当前没有可撤销的归属。");
                    var warning = await _vm.Engine.UndoTranscriptReviewAsync(id, undo.Token);
                    _reviewUndo = null;
                    _samplesFor = null;
                    return new { message = warning ?? "已撤销上一次人物归属。" };
                case "removeSample":
                    var sample = CheckedSample(id, args.GetProperty("id").GetGuid());
                    var fresh = (await _vm.Voice.GetSamplesAsync(sample.PersonId)).FirstOrDefault(s => s.Id == sample.Id);
                    if (_pageSerial != serial || fresh is null || fresh.RecordingId != id || fresh.PersonId != sample.PersonId ||
                        fresh.IsPaused != sample.IsPaused || fresh.ReviewReason != sample.ReviewReason || fresh.AudioPath != sample.AudioPath)
                        throw new InvalidOperationException("样本已变化，请重新核对。");
                    if (_playingSample == sample.Id) StopReviewAudio();
                    await _vm.Engine.RemoveVoiceSampleAsync(sample.Id);
                    _reviewSamples.Remove(sample.Id);
                    _reviewUndo = null;
                    return new { message = "已移除声纹样本，保留原文与人物归属。" };
                default: throw new InvalidOperationException("当前回听页面不支持此操作。");
            }
            return null;
        }
        finally { _reviewWriting = false; }
    }

    private static Utterance ReviewLine(TranscriptDocument doc, Guid uid) =>
        doc.Utterances.FirstOrDefault(l => l.Id == uid) ?? throw new InvalidOperationException("发言已变化，请刷新后重试。");
}
