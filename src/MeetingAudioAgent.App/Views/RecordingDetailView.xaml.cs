using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Globalization;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App.Views;

public partial class RecordingDetailView : System.Windows.Controls.UserControl
{
    private MainViewModel _vm = null!;
    private Func<Func<Task>, Task> _run = null!;
    private Func<Guid?> _readSelfPersonId = () => null;
    private TranscriptDocument? _document;
    private readonly AudioPreviewPlayer _preview = new();
    internal AudioPreviewPlayer PreviewForChecks => _preview;
    private bool _populating;
    private bool _refreshingSnapshot;
    private bool _refreshPending;
    private long _editingRevision;
    private long _navigationRevision;
    private long _snapshotRevision, _publishedSnapshot;
    private long _playbackRevision;
    private readonly Dictionary<Guid, TextDraft> _drafts = new();
    private readonly Dictionary<Guid, string> _savedTexts = new();
    private readonly Dictionary<Guid, Guid> _lastSelections = new();
    private readonly Dictionary<Guid, double> _readingOffsets = new();
    private readonly Dictionary<Guid, long> _textEditVersions = new();
    private readonly HashSet<Guid> _saving = new();
    private Guid? _editingUtterance;
    private bool _savingAll;
    private bool _assigningPerson;
    private bool _creatingPerson;
    private (TranscriptDocument? Document, TranscriptAssignmentScope Scope, PersonOption? Person, HashSet<Guid> Seeds,
        TranscriptAssignmentTargets Targets)? _assignmentPlan;
    private string? _assignmentValidationWarning;
    private (TranscriptAssignmentScope Scope, bool MeetingNoise, bool PageNamed)? _assignmentHint;
    private bool _changingExclusion;
    private const string AssignmentHint = "确认人物归属后，软件会从符合条件的已确认发言中提取本机声音样本。";
    private const string MeetingNoiseLabel = "路人杂音（仅本场）";
    private const string MeetingNoiseHint = "标记后从本场转写、发言统计和纪要输入中排除，可在「移除与恢复发言」中恢复。";
    private sealed record TextDraft(string Text, Guid? PersonId, bool MeetingNoise, int Scope, bool Locked, bool Enroll,
        string ClipStart, string ClipEnd);
    public bool HasUnsavedTextEdits => _webDrafts.Count != 0 || _drafts.Any(x => _savedTexts.TryGetValue(x.Key, out var saved) && x.Value.Text != saved);
    public RecordingDetailView()
    {
        InitializeComponent();
        _preview.Changed += UpdatePlaybackStatus;
        Editor.TextChanged += (_, _) =>
        {
            if (_populating) return;
            if (_editingUtterance is { } id) _textEditVersions[id] = _textEditVersions.GetValueOrDefault(id) + 1;
            MarkEditingChanged();
        };
        PersonChoice.SelectionChanged += (_, _) => MarkEditingChanged();
        ScopeChoice.SelectionChanged += (_, _) => MarkEditingChanged();
        EnrollVoice.Checked += (_, _) => MarkEditingChanged();
        EnrollVoice.Unchecked += (_, _) => MarkEditingChanged();
        ClipStart.TextChanged += (_, _) => MarkEditingChanged();
        ClipEnd.TextChanged += (_, _) => MarkEditingChanged();
        LockIdentity.Checked += (_, _) => MarkEditingChanged();
        LockIdentity.Unchecked += (_, _) => MarkEditingChanged();
        Unloaded += (_, _) => StopPlayback();
        IsVisibleChanged += async (_, _) =>
        {
            if (!IsVisible) { StopPlayback(); InvalidateReview(); }
            else { if (_refreshPending) await RefreshVisibleSnapshotAsync(); ShowReviewWhenReady(); }
        };
        ErrorRecovery.Expanded += (_, _) => UpdateLayoutMode();
        ErrorRecovery.Collapsed += (_, _) => UpdateLayoutMode();
        Chunks.SelectionChanged += (_, _) => UpdateRecoveryActions();
    }
    private void MarkEditingChanged()
    {
        if (_populating) return;
        _editingRevision++;
        CaptureDraft();
        UpdateEditorStatus();
    }
    private void CaptureDraft()
    {
        if (!_editingUtterance.HasValue) return;
        var person = PersonChoice.SelectedItem as PersonOption;
        _drafts[_editingUtterance.Value] = new TextDraft(Editor.Text,
            person?.Id, person?.MeetingNoise == true, ScopeChoice.SelectedIndex, LockIdentity.IsChecked == true,
            EnrollVoice.IsChecked == true, ClipStart.Text, ClipEnd.Text);
    }
    private UtteranceRow? EditingSelection => Sentences.SelectedItem is UtteranceRow row &&
        row.Model.Id == _editingUtterance && row.Model.RecordingId == _document?.Recording.Id ? row : null;

    private void UpdateEditorStatus()
    {
        if (SaveTextButton is null) return;
        var selected = EditingSelection;
        RestoreMicrophoneButton.Visibility = _reviewingMicrophone && !_vm.IsReviewOnly
            && selected?.MicrophoneState == MicrophoneReviewState.Hidden ? Visibility.Visible : Visibility.Collapsed;
        var isSaving = selected is not null && _saving.Contains(selected.Model.Id);
        var dirty = selected is not null && _savedTexts.TryGetValue(selected.Model.Id, out var saved) && Editor.Text != saved;
        CompareEchoButton.Visibility = !_vm.IsReviewOnly && _document?.Recording.MicrophoneSelfOnlyRequested != false
            && selected is { MicrophoneState: not MicrophoneReviewState.Hidden, Model: { PossibleStereoEchoOfUtteranceId: not null,
                IsLocked: false, ExplicitlyClearedIdentity: false, ManualPersonId: null, EditedText: null } }
            ? Visibility.Visible : Visibility.Collapsed;
        CompareEchoButton.IsEnabled = !dirty && !isSaving;
        SaveTextButton.IsEnabled = selected is not null && dirty && !isSaving && !_savingAll;
        SaveTextButton.Content = isSaving ? "正在保存…" : "保存正文";
        AutomationProperties.SetItemStatus(Editor, dirty ? "有未保存的修改" : "");
        RestoreTextButton.IsEnabled = selected is not null && !isSaving && !_savingAll;
        PlaySentenceButton.IsEnabled = selected is not null;
        PlayRecordingButton.IsEnabled = _document is not null;
        ExportButton.IsEnabled = _document is not null && _document.Utterances.Count > 0;
        RematchButton.IsEnabled = _document is not null && _document.Utterances.Count > 0;
        UpdateRevokePageSpeakerLabels();
        var count = _drafts.Count(x => _savedTexts.TryGetValue(x.Key, out var text) && x.Value.Text != text);
        SaveAllTextButton.IsEnabled = count > 0 && !_savingAll && _saving.Count == 0;
        SaveAllTextButton.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveAllTextButton.Content = _savingAll ? "正在保存…" : "保存全部修订";
        var pendingEdits = count > 0 ? $"{count} 句有未保存的修订" : "";
        SaveAllTextButton.ToolTip = count > 0 ? pendingEdits : null;
        AutomationProperties.SetHelpText(SaveAllTextButton, pendingEdits);
        CopySentenceButton.IsEnabled = selected is not null;
        UpdateAssignmentStatus(selected?.Model);
        UpdateIdentityReview(selected);
    }

    private void UpdateAssignmentStatus(Utterance? selected)
    {
        if (AssignButton is null || AssignmentFeedback is null) return;
        var person = PersonChoice.SelectedItem as PersonOption;
        var noise = person?.MeetingNoise == true;
        var hasPageName = selected is not null && PageSpeakerName(selected) is not null;
        AssignButton.Content = noise ? "标记为路人杂音" : hasPageName ? "更正人物归属" : "确认人物归属";
        EnrollVoice.Visibility = LockIdentity.Visibility = noise ? Visibility.Collapsed : Visibility.Visible;
        ClipEditor.Visibility = !noise && selected?.IsOverlapping == true && _vm?.IsReviewOnly == false
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateAssignmentSuggestion(selected, person?.Id);
        var warning = ValidateAssignmentEditor(selected, person, out _);
        AssignButton.IsEnabled = !_assigningPerson && warning is null;
        if (_assigningPerson) return;
        // The normal hint doubles as the empty-selection state.
        var inlineWarning = selected is null || (hasPageName && person?.Id is null && !noise) ? null : warning;
        var hint = (AssignmentScope, noise, hasPageName);
        if (_assignmentValidationWarning == inlineWarning && _assignmentHint == hint) return;
        _assignmentHint = hint;
        _assignmentValidationWarning = inlineWarning;
        if (inlineWarning is not null) UiFeedback.Show(AssignmentFeedback, inlineWarning, StatusTone.Warning);
        else ShowAssignmentHint();
    }

    private void ShowAssignmentHint()
    {
        _assignmentValidationWarning = null;
        var noise = (PersonChoice.SelectedItem as PersonOption)?.MeetingNoise == true;
        var hasPageName = Sentences.SelectedItem is UtteranceRow { Model: var line } && PageSpeakerName(line) is not null;
        _assignmentHint = (AssignmentScope, noise, hasPageName);
        if (!noise && hasPageName)
        {
            UiFeedback.Show(AssignmentFeedback, "已使用会议页面姓名自动标注。需要更正时可手动选择人物。");
            return;
        }
        UiFeedback.Show(AssignmentFeedback, noise ? MeetingNoiseHint : AssignmentScope == TranscriptAssignmentScope.MeetingSpeaker
            ? "按住 Ctrl 可多选声音组，一次归属给同一人物。无跨片关联时仅匹配本片。"
            : _vm?.IsReviewOnly == true ? "确认后将归属保存到离线核对副本。" : AssignmentHint);
    }

    private string? ValidateAssignmentEditor(Utterance? line, PersonOption? person, out Core.Contracts.TimeRange? clip)
    {
        if (person?.MeetingNoise == true)
        {
            clip = null;
            return line is null ? "请先选中一句转写文字。" : AssignmentPlan(person).Warning;
        }
        return TranscriptAssignment.Validate(line, person is not null, AssignmentScope == TranscriptAssignmentScope.ChunkSpeaker,
            AssignmentScope == TranscriptAssignmentScope.SelectedLines && Sentences.SelectedItems.Count == 1,
            ClipStart.Text, ClipEnd.Text, out clip) ?? AssignmentPlan(person).Warning;
    }

    private TranscriptAssignmentScope AssignmentScope => (TranscriptAssignmentScope)ScopeChoice.SelectedIndex;
    private HashSet<Guid> SelectedLineIds() => Sentences.SelectedItems.Cast<UtteranceRow>().Select(row => row.Model.Id).ToHashSet();

    private TranscriptAssignmentTargets AssignmentPlan(PersonOption? person)
    {
        var seeds = SelectedLineIds();
        var scope = AssignmentScope;
        if (_assignmentPlan is { } cached && ReferenceEquals(cached.Document, _document) && cached.Scope == scope
            && cached.Person == person && cached.Seeds.SetEquals(seeds)) return cached.Targets;
        var targets = person?.MeetingNoise == true
            ? TranscriptAssignmentTargets.ResolveMeetingNoise(_document?.Utterances ?? [], seeds, scope)
            : TranscriptAssignmentTargets.Resolve(_document?.Utterances ?? [], seeds, scope, person?.Id);
        _assignmentPlan = (_document, scope, person, seeds, targets);
        return targets;
    }
    private void RememberSavedText(TranscriptDocument document)
    {
        foreach (var row in document.Utterances) _savedTexts[row.Id] = row.DisplayText;
    }
    public void Connect(MainViewModel vm, Func<Func<Task>, Task> run, Func<Guid?>? readSelfPersonId = null, string? preferenceRoot = null)
    {
        LoadStampPreference(preferenceRoot);
        _reviewRoot = preferenceRoot;
        if (readSelfPersonId is not null) _readSelfPersonId = readSelfPersonId;
        _vm = vm; _run = run; UpdateRecoveryActions();
        vm.Refreshed += async (_, _) =>
        {
            _refreshPending = true;
            if (IsVisible) await RefreshVisibleSnapshotAsync();
        };
    }

    private async Task RefreshVisibleSnapshotAsync()
    {
        if (_refreshingSnapshot) return;
        _refreshingSnapshot = true;
        try
        {
            while (IsVisible && _refreshPending && !_loadingReview)
            {
                _refreshPending = false;
                if (_document is null) { RefreshNames(); continue; }
                var id = _document.Recording.Id;
                await ReadSnapshotAsync(id, background: true, () => _vm.Engine.GetReviewTranscriptAsync(id));
            }
        }
        catch (Exception ex)
        {
            if (IsVisible) UiFeedback.Show(Notice, "刷新详情未完成：" + ex.Message, StatusTone.Error);
            else _refreshPending = true;
        }
        finally { _refreshingSnapshot = false; }
    }
    public async Task<bool> LoadAsync(Guid recordingId)
    {
        var navigation = ++_navigationRevision;
        _refreshPending = false;
        CaptureDraft();
        if (_document is not null)
        {
            if (Sentences.SelectedItem is UtteranceRow previous) _lastSelections[_document.Recording.Id] = previous.Model.Id;
            _readingOffsets[_document.Recording.Id] = FindScroll(Sentences)?.VerticalOffset ?? 0;
        }
        StopPlayback();
        InvalidateReview();
        _loadingReview = true;
        TranscriptDocument document;
        try { document = await _vm.Engine.GetReviewTranscriptAsync(recordingId); }
        catch
        {
            if (navigation == _navigationRevision)
            {
                _loadingReview = false;
                ShowReviewWhenReady();
            }
            throw;
        }
        if (navigation != _navigationRevision) return false;
        _loadingReview = false;
        StopPlayback();
        if (_document?.Recording.Id != recordingId)
        {
            SpeakerExclusionsPane.IsExpanded = false;
            SpeakerExclusionChoice.SelectedItem = null;
        }
        _publishedSnapshot = ++_snapshotRevision;
        _document = document;
        UpdateSpeechOptions(document);
        RememberSavedText(document);
        _populating = true;
        Sentences.SelectedItem = null;
        _editingUtterance = null; Editor.Clear();
        _populating = false;
        ShowRecordingTitle(document);
        RefreshNames(); Chunks.ItemsSource = _document.Chunks.Select(x => new ChunkRow(x));
        OpenReviewDocument();
        if (_lastSelections.TryGetValue(recordingId, out var last) && document.Utterances.Any(x => x.Id == last)) Sentences.SelectedItem = Sentences.Items.Cast<UtteranceRow>().FirstOrDefault(r => r.Model.Id == last);
        if (_readingOffsets.TryGetValue(recordingId, out var offset)) RestoreScroll(recordingId, offset);
        UpdateEditorStatus();
        var error = document.Recording.Error;
        UiFeedback.Show(Notice, error ?? "", error is null ? StatusTone.Info : StatusTone.Error, announce: error is not null);
        if (IsVisible && _refreshPending) _ = RefreshVisibleSnapshotAsync();
        return true;
    }

    internal void FocusProcessingIssue(Guid recordingId)
    {
        if (_document?.Recording.Id != recordingId) return;
        ShowClassicReview();
        ErrorRecovery.IsExpanded = true;
        ErrorRecovery.BringIntoView();
        if (Chunks.Items.OfType<ChunkRow>().FirstOrDefault(row => row.Model.State is
                ChunkState.Failed or ChunkState.ConfigurationError or ChunkState.SourceChanged
                || row.Model.State == ChunkState.Uncertain && !row.Model.UncertainResultKept) is not { } chunk)
        {
            ErrorRecovery.Focus();
            return;
        }
        Chunks.SelectedItem = chunk;
        Chunks.ScrollIntoView(chunk);
        Chunks.Focus();
    }
    private void RefreshNames()
    {
        if (_document is null) { RefreshChoices(); return; }
        var document = _document;
        RefreshExclusionChoices(document);
        var firstClock = MeetingTime.AtOffset(document.MeetingStartUtc, 0, document.MeetingTimeZoneId);
        var self = _readSelfPersonId();
        var lines = _reviewingMicrophone ? document.AllUtterances.Where(line => document.MicrophoneReview.ContainsKey(line.Id)) : document.Utterances;
        var foldedTargets = document.AllUtterances.Where(line => line.FoldedEchoReference.HasValue
            && document.MicrophoneReview.GetValueOrDefault(line.Id) == MicrophoneReviewState.Hidden)
            .Select(line => line.FoldedEchoReference).ToHashSet();
        var rows = lines.Select(line =>
        {
            var name = TranscriptSpeakerName(document, line, self);
            var clock = line.TimingWarning is null && line.EndMs > line.StartMs
                ? MeetingTime.AtOffset(document.MeetingStartUtc, line.StartMs, document.MeetingTimeZoneId) : null;
            var label = clock is { } actual
                ? actual.ToString(actual.Date == firstClock?.Date ? "HH:mm:ss" : "MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                : firstClock.HasValue && line.StartMs >= 0 ? "+" + MainViewModel.FormatTime(line.StartMs) : null;
            var candidate = PageSpeakerName(line) is null && line.PersonId is null && line.AdvisoryPersonId is { } possible
                ? document.PersonNames.GetValueOrDefault(possible) : null;
            return new UtteranceRow(line, name, label, candidate, document.MicrophoneReview.GetValueOrDefault(line.Id), foldedTargets.Contains(line.Id));
        }).ToList();
        rows = FilterParticipantRows(document, WithStamps(rows));
        if (Sentences.Items.Cast<UtteranceRow>().SequenceEqual(rows) &&
            (Sentences.SelectedItem as UtteranceRow)?.Model.Id == _editingUtterance)
        {
            RefreshChoices();
            UpdateEditorStatus();
            return;
        }
        ReplaceSentenceRows(document.Recording.Id, rows);
    }

    private void ReplaceSentenceRows(Guid recordingId, List<UtteranceRow> rows)
    {
        var selected = SelectedLineIds();
        var primary = _editingUtterance is { } id && selected.Remove(id)
            ? rows.FirstOrDefault(row => row.Model.Id == id && row.Model.RecordingId == recordingId) : null;
        var offset = FindScroll(Sentences)?.VerticalOffset ?? 0;
        var populating = _populating;
        _populating = true;
        try
        {
            // Extended selection makes the first restored item the editor target.
            // Keep it ahead of earlier Ctrl-selected rows without reloading its draft
            // or stopping playback through the normal SelectionChanged handler.
            Sentences.SelectedItems.Clear();
            Sentences.ItemsSource = rows;
            if (primary is not null)
            {
                Sentences.SelectedItem = primary;
                if (selected.Count != 0)
                    foreach (var row in rows)
                        if (selected.Contains(row.Model.Id)) Sentences.SelectedItems.Add(row);
            }
            if (primary is null || EditingSelection is null)
            {
                // Never transfer a vanished row's editor to a surviving selection.
                // The per-sentence draft remains available if the row comes back.
                Sentences.SelectedItems.Clear();
                if (_editingUtterance.HasValue) _editingRevision++;
                _editingUtterance = null;
                Editor.Clear();
            }
            UpdateNextDecision(rows);
            DrawHeat();
            RefreshChoices();
        }
        finally { _populating = populating; }
        RestoreScroll(recordingId, offset);
        UpdateEditorStatus();
    }

    private void ShowRecordingTitle(TranscriptDocument document)
    {
        var start = MeetingTime.AtOffset(document.MeetingStartUtc, 0, document.MeetingTimeZoneId);
        Title.Text = document.Recording.Name + " · " + MainViewModel.StateText(document.Recording.State)
            + (start is { } time ? " · 开始 " + time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "");
    }
    private static ScrollViewer? FindScroll(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer scroll) return scroll;
            if (FindScroll(child) is { } found) return found;
        }
        return null;
    }
    private void RestoreScroll(Guid recordingId, double offset)
    {
        var navigation = _navigationRevision;
        Dispatcher.BeginInvoke(() => { if (_document?.Recording.Id == recordingId && navigation == _navigationRevision) FindScroll(Sentences)?.ScrollToVerticalOffset(offset); }, DispatcherPriority.Loaded);
    }
    private void RefreshChoices()
    {
        var selection = PersonChoice.SelectedItem as PersonOption;
        var options = new[] { new PersonOption(null, "未归属 / 清除人物归属"), new PersonOption(null, MeetingNoiseLabel, true) }
            .Concat(_vm.Persons.Select(person => new PersonOption(person.Id, person.Name))).ToArray();
        if (PersonChoice.Items.Cast<PersonOption>().SequenceEqual(options)) return;
        var populating = _populating; _populating = true;
        PersonChoice.ItemsSource = options;
        SelectPersonOption(selection?.Id, selection?.MeetingNoise == true);
        _populating = populating;
    }

    private void SelectPersonOption(Guid? id, bool meetingNoise = false) =>
        PersonChoice.SelectedItem = PersonChoice.Items.Cast<PersonOption>()
            .FirstOrDefault(person => person.Id == id && person.MeetingNoise == meetingNoise) ?? PersonChoice.Items[0];
    private Utterance Selected() => (Sentences.SelectedItem as UtteranceRow)?.Model ?? throw new InvalidOperationException("请先选中一句转写文字。");
    private void Sentences_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_populating) return;
        if (DetailScroll.IsVisible) StopPlayback();
        CaptureDraft();
        _editingRevision++;
        if (Sentences.SelectedItem is not UtteranceRow row) { _editingUtterance = null; UpdateEditorStatus(); return; }
        _editingUtterance = row.Model.Id;
        _lastSelections[row.Model.RecordingId] = row.Model.Id;
        _savedTexts.TryAdd(row.Model.Id, row.Model.DisplayText);
        _populating = true;
        EnrollVoice.IsEnabled = !_vm.IsReviewOnly;
        EnrollVoice.IsChecked = !_vm.IsReviewOnly && !row.Model.VoiceEnrollmentSuppressed && !row.Model.ExcludesGroupInheritedAudio;
        ClipStart.Text = (row.Model.VoiceEnrollmentStartMs - row.Model.LocalStartMs)?.ToString() ?? "";
        ClipEnd.Text = (row.Model.VoiceEnrollmentEndMs - row.Model.LocalStartMs)?.ToString() ?? "";
        Editor.Text = row.Model.DisplayText; LockIdentity.IsChecked = row.Model.IsLocked || row.Model.IdentitySource != IdentitySource.Manual;
        SelectPersonOption(PageSpeakerName(row.Model) is null ? row.Model.PersonId : null);
        ScopeChoice.SelectedIndex = (int)TranscriptAssignmentTargets.DefaultScope(row.Model, _document?.Chunks.Count > 1, _reviewingMicrophone);
        if (_drafts.TryGetValue(row.Model.Id, out var draft))
        {
            Editor.Text = draft.Text;
            SelectPersonOption(draft.PersonId, draft.MeetingNoise);
            ScopeChoice.SelectedIndex = draft.Scope; LockIdentity.IsChecked = draft.Locked;
            EnrollVoice.IsChecked = !_vm.IsReviewOnly && draft.Enroll; ClipStart.Text = draft.ClipStart; ClipEnd.Text = draft.ClipEnd;
        }
        _populating = false;
        CaptureDraft();
        if (!_assigningPerson) ShowAssignmentHint();
        UpdateEditorStatus();
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await _run(async () => { if (_document is not null) await LoadAsync(_document.Recording.Id); });
    private async void SaveText_Click(object sender, RoutedEventArgs e) => await _run(SaveEditorAsync);
    public Task SaveEditorAsync() => WriteEditorAsync(Editor.Text, false);
    private async void SaveAllText_Click(object sender, RoutedEventArgs e) => await _run(SaveAllTextAsync);
    public async Task SaveAllTextAsync()
    {
        if (_savingAll || _saving.Count > 0) return;
        CaptureDraft();
        var pending = _drafts.Where(x => _savedTexts.TryGetValue(x.Key, out var saved) && x.Value.Text != saved)
            .Select(x => (Id: x.Key, x.Value.Text, Previous: _savedTexts[x.Key])).ToArray();
        if (pending.Length == 0) return;
        var navigation = _navigationRevision;
        _savingAll = true; UpdateEditorStatus();
        try
        {
            var edits = pending.Select(edit => (edit.Id, (string?)edit.Text)).ToArray();
            try { await Task.Run(() => _vm.Engine.UpdateTextsAsync(edits)); }
            catch (Core.Storage.MissingTranscriptLinesException ex)
            {
                // Keep the draft text in the session, but exclude vanished rows from the next batch.
                foreach (var id in ex.MissingIds) _savedTexts.Remove(id);
                if (navigation == _navigationRevision)
                    UiFeedback.Show(Notice, $"{ex.MissingIds.Count} 句原文已移除，本次修订未写入。其余草稿可再次保存。", StatusTone.Warning);
                return;
            }
            foreach (var edit in pending) _savedTexts[edit.Id] = edit.Text;
            LearnTerms(pending.Select(edit => ((string?)edit.Previous, (string?)edit.Text)));
            if (navigation != _navigationRevision) return;
            if (_document is not null) await RefreshTranscriptAsync(_document.Recording.Id);
            if (navigation == _navigationRevision)
                UiFeedback.Show(Notice, $"已保存 {pending.Length} 句修订。", StatusTone.Success);
        }
        finally { _savingAll = false; UpdateEditorStatus(); }
    }
    private int _learnedTerms;
    private void LearnTerms(IEnumerable<(string? Before, string? After)> edits)
    {
        try
        {
            var added = HotwordLearning.Learn(_vm.SettingsService, _vm.Settings, edits);
            if (added > 0) { _learnedTerms += added; UiFeedback.Show(Notice, $"已把修改的专有名词加入转写热词（共 {_learnedTerms} 个），下次转写会更准。", StatusTone.Success); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    private void CopySentence_Click(object sender, RoutedEventArgs e)
    {
        if (Sentences.SelectedItem is not UtteranceRow) return;
        System.Windows.Clipboard.SetText(Editor.Text);
        UiFeedback.Show(Notice, "已复制当前句。", StatusTone.Success);
    }
    private sealed record EditorContext(Guid RecordingId, Guid UtteranceId, long NavigationRevision, long EditingRevision, long TextEditVersion);
    private bool IsCurrent(EditorContext context) => _document?.Recording.Id == context.RecordingId &&
        _navigationRevision == context.NavigationRevision && _editingRevision == context.EditingRevision &&
        EditingSelection?.Model.Id == context.UtteranceId;

    private async Task WriteEditorAsync(string? text, bool restoreOriginal)
    {
        if (_populating || _savingAll) return;
        // Keyboard shortcuts and programmatic commands can bypass disabled buttons.
        if (EditingSelection is not { Model: var selected })
        {
            UpdateEditorStatus();
            UiFeedback.Show(Notice, "请重新选中要修订的句子。未更改转写。", StatusTone.Warning);
            return;
        }
        if (!_saving.Add(selected.Id)) return;
        CaptureDraft(); UpdateEditorStatus();
        var context = new EditorContext(selected.RecordingId, selected.Id, _navigationRevision, _editingRevision, _textEditVersions.GetValueOrDefault(selected.Id));
        try
        {
            var previous = _savedTexts.GetValueOrDefault(context.UtteranceId);
            await _vm.Engine.UpdateTextAsync(context.UtteranceId, text);
            if (!restoreOriginal) LearnTerms([(previous, text)]);
            var revision = ++_snapshotRevision;
            var snapshot = await _vm.Engine.GetReviewTranscriptAsync(context.RecordingId);
            if (revision < _publishedSnapshot && _document?.Recording.Id == context.RecordingId)
                snapshot = _document;
            RememberSavedText(snapshot);
            // Restore changes the durable text even if the user has navigated away. Synchronize
            // that sentence's session cache, but never replace text entered after the request.
            if (restoreOriginal && _textEditVersions.GetValueOrDefault(context.UtteranceId) == context.TextEditVersion &&
                (snapshot.Utterances.FirstOrDefault(line => line.Id == context.UtteranceId) ??
                 snapshot.AllUtterances.FirstOrDefault(line => line.Id == context.UtteranceId)) is { } restoredLine)
            {
                var restored = restoredLine.DisplayText;
                if (_drafts.TryGetValue(context.UtteranceId, out var draft)) _drafts[context.UtteranceId] = draft with { Text = restored };
                if (_document?.Recording.Id == context.RecordingId && EditingSelection?.Model.Id == context.UtteranceId)
                {
                    _populating = true; Editor.Text = restored; _populating = false;
                    CaptureDraft();
                }
            }
            // A completed save belongs to its original editor session, not whichever row is now open.
            if (!IsCurrent(context)) return;
            _publishedSnapshot = Math.Max(_publishedSnapshot, revision);
            _document = snapshot; RefreshNames();
            CaptureDraft();
            UiFeedback.Show(Notice, restoreOriginal ? "已恢复原始文字。" : "正文修订已保存在本机。", StatusTone.Success);
        }
        finally { _saving.Remove(selected.Id); UpdateEditorStatus(); }
    }
    private static readonly Dictionary<TranscriptStamp, string> StampNames = new()
    {
        [TranscriptStamp.Decision] = "拍板", [TranscriptStamp.Question] = "没人接的提问",
        [TranscriptStamp.Number] = "数字", [TranscriptStamp.Laugh] = "笑声",
    };
    private TranscriptStamp _stampKinds = TranscriptStamp.Decision | TranscriptStamp.Question | TranscriptStamp.Number | TranscriptStamp.Laugh;
    private TranscriptStamp _jumpKind = TranscriptStamp.Decision;
    private string? _stampPreferencePath;

    private sealed record StampPreference(int Shown, int Jump);

    private void LoadStampPreference(string? root)
    {
        if (root is null) return;
        _stampPreferencePath = System.IO.Path.Combine(root, "transcript-stamps.json");
        try
        {
            if (!System.IO.File.Exists(_stampPreferencePath)) return;
            var saved = System.Text.Json.JsonSerializer.Deserialize<StampPreference>(System.IO.File.ReadAllBytes(_stampPreferencePath));
            if (saved is null) return;
            _stampKinds = (TranscriptStamp)saved.Shown & (TranscriptStamp)15;
            if (TranscriptStamps.Kinds.Contains((TranscriptStamp)saved.Jump)) _jumpKind = (TranscriptStamp)saved.Jump;
        }
        catch (Exception error) when (error is System.IO.IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { }
    }

    private void SaveStampPreference()
    {
        if (_stampPreferencePath is null) return;
        try { System.IO.File.WriteAllBytes(_stampPreferencePath, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new StampPreference((int)_stampKinds, (int)_jumpKind))); }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException) { }
    }

    private List<UtteranceRow> WithStamps(List<UtteranceRow> rows)
    {
        var stamps = TranscriptStamps.For(rows.Select(row => new StampLine(row.Text, row.PersonName,
            row.Model.StartMs ?? 0, row.Model.EndMs ?? row.Model.StartMs ?? 0)).ToList());
        return rows.Select((row, i) => row with { Stamps = stamps[i], ShownStamp = TranscriptStamps.Primary(stamps[i], _stampKinds) }).ToList();
    }

    private void UpdateNextDecision(IReadOnlyCollection<UtteranceRow> rows)
    {
        // Jump by the chosen kind; if it is switched off or absent, fall back to the first shown kind that is present.
        var kind = _stampKinds.HasFlag(_jumpKind) && rows.Any(row => row.Stamps.HasFlag(_jumpKind)) ? _jumpKind
            : TranscriptStamps.Kinds.FirstOrDefault(k => _stampKinds.HasFlag(k) && rows.Any(row => row.Stamps.HasFlag(k)));
        var count = kind == TranscriptStamp.None ? 0 : rows.Count(row => row.Stamps.HasFlag(kind));
        NextDecisionButton.Tag = kind;
        NextDecisionButton.Content = $"下一处{StampNames.GetValueOrDefault(kind, "")}（{count}）";
        NextDecisionButton.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        StampTools.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StampMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new System.Windows.Controls.ContextMenu { PlacementTarget = StampMenuButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.Items.Add(new System.Windows.Controls.MenuItem { Header = "显示的印章", IsEnabled = false });
        foreach (var kind in TranscriptStamps.Kinds)
        {
            var item = new System.Windows.Controls.MenuItem { Header = $"「{TranscriptStamps.Label(kind)}」{StampNames[kind]}", IsCheckable = true, IsChecked = _stampKinds.HasFlag(kind), StaysOpenOnClick = true };
            item.Click += (_, _) => { _stampKinds ^= kind; SaveStampPreference(); RefreshStamps(); };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(new System.Windows.Controls.MenuItem { Header = "按哪种跳转", IsEnabled = false });
        foreach (var kind in TranscriptStamps.Kinds)
        {
            var item = new System.Windows.Controls.MenuItem { Header = StampNames[kind], IsCheckable = true, IsChecked = _jumpKind == kind, IsEnabled = _stampKinds.HasFlag(kind) };
            item.Click += (_, _) => { _jumpKind = kind; SaveStampPreference(); RefreshStamps(); };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void RefreshStamps()
    {
        if (_document is not { } document || Sentences.ItemsSource is not List<UtteranceRow> current) return;
        var rows = current.Select(item => item with { ShownStamp = TranscriptStamps.Primary(item.Stamps, _stampKinds) }).ToList();
        ReplaceSentenceRows(document.Recording.Id, rows);
    }

    private double[] _heat = [];
    private void DrawHeat()
    {
        HeatCells.Children.Clear();
        var rows = Sentences.ItemsSource as IReadOnlyList<UtteranceRow> ?? [];
        var timed = rows.Where(row => row.Model is { StartMs: >= 0, EndMs: { } end } && end > row.Model.StartMs).ToList();
        _heat = MeetingHeat.PerMinute(timed.Select(row => (row.Model.StartMs!.Value, row.Model.EndMs!.Value)));
        // A strip needs a few minutes to say anything.
        HeatStrip.Visibility = _heat.Length >= 3 ? Visibility.Visible : Visibility.Collapsed;
        var width = HeatStrip.ActualWidth;
        if (_heat.Length < 3 || width <= 0) return;
        var cell = width / _heat.Length;
        var accent = (System.Windows.Media.Brush)FindResource("Brush.Accent");
        for (var minute = 0; minute < _heat.Length; minute++)
        {
            var rect = new System.Windows.Shapes.Rectangle
            {
                Width = Math.Max(1, cell - (cell > 4 ? 1 : 0)), Height = 10, Fill = accent, RadiusX = 2, RadiusY = 2,
                Opacity = 0.08 + 0.82 * _heat[minute],
                ToolTip = $"第 {minute + 1} 分钟 · 说话约占 {Math.Round(_heat[minute] * 100)}%"
            };
            Canvas.SetLeft(rect, minute * cell); Canvas.SetTop(rect, 2);
            HeatCells.Children.Add(rect);
        }
        var total = _heat.Length * 60_000d;
        foreach (var row in timed.Where(row => row.Stamps.HasFlag(TranscriptStamp.Decision) && _stampKinds.HasFlag(TranscriptStamp.Decision)))
        {
            var tick = new System.Windows.Shapes.Rectangle { Width = 3, Height = 14, Fill = StampBrushes.For(TranscriptStamp.Decision), IsHitTestVisible = false };
            Canvas.SetLeft(tick, Math.Clamp(row.Model.StartMs!.Value / total * width - 1.5, 0, width - 3));
            HeatCells.Children.Add(tick);
        }
    }

    private void HeatStrip_SizeChanged(object sender, SizeChangedEventArgs e) { if (e.WidthChanged) DrawHeat(); }

    private void HeatStrip_Click(object sender, MouseButtonEventArgs e)
    {
        if (_heat.Length == 0 || HeatStrip.ActualWidth <= 0) return;
        var at = e.GetPosition(HeatStrip).X / HeatStrip.ActualWidth * _heat.Length * 60_000d;
        var target = Sentences.Items.Cast<UtteranceRow>().Where(row => row.Model.StartMs is >= 0)
            .MinBy(row => Math.Abs(row.Model.StartMs!.Value - at));
        if (target is null) return;
        Sentences.SelectedItem = target;
        Sentences.ScrollIntoView(target);
        Sentences.Focus();
    }

    /// <summary>Selects the next stamped sentence after the current one, wrapping to the first.</summary>
    private void NextDecision_Click(object sender, RoutedEventArgs e)
    {
        var rows = Sentences.Items.Cast<UtteranceRow>().ToList();
        var start = Sentences.SelectedItem is UtteranceRow current ? rows.IndexOf(current) + 1 : 0;
        if (NextDecisionButton.Tag is not TranscriptStamp kind || kind == TranscriptStamp.None) return;
        var next = rows.Skip(start).Concat(rows.Take(start)).FirstOrDefault(row => row.Stamps.HasFlag(kind));
        if (next is null) return;
        Sentences.SelectedItem = next;
        Sentences.ScrollIntoView(next);
        Sentences.Focus();
    }

    public void SelectUtterance(Guid id) { FocusWebLine(id); Sentences.SelectedItem = Sentences.Items.Cast<UtteranceRow>().FirstOrDefault(x => x.Model.Id == id); if (Sentences.SelectedItem is not null) Sentences.ScrollIntoView(Sentences.SelectedItem); }
    public string EditedText { get => Editor.Text; set => Editor.Text = value; }
    public Task RestoreOriginalAsync() => WriteEditorAsync(null, true);
    private async void RestoreText_Click(object sender, RoutedEventArgs e) => await _run(RestoreOriginalAsync);
    private Task RefreshTranscriptAsync(Guid recordingId) =>
        ReadSnapshotAsync(recordingId, background: false, () => _vm.Engine.GetReviewTranscriptAsync(recordingId));

    // Explicit actions and background events can both finish after a newer read.
    // Publish in revision order on the dispatcher, across both sources.
    private async Task ReadSnapshotAsync(Guid recordingId, bool background, Func<Task<TranscriptDocument>> read)
    {
        var navigation = _navigationRevision;
        if (_document?.Recording.Id != recordingId) return;
        if (!background) _refreshPending = false;
        var revision = ++_snapshotRevision;
        var snapshot = await read();
        if (_document?.Recording.Id != recordingId || navigation != _navigationRevision || revision < _publishedSnapshot) return;
        if (background && !IsVisible) { _refreshPending = true; return; }
        if (background && revision != _snapshotRevision) return;
        _publishedSnapshot = revision;
        RefreshSnapshot(snapshot);
        if (background) ShowRecordingTitle(snapshot);
    }

#if UI_TESTS
    internal void RefreshStampsForCheck() => RefreshStamps();

    // Reproduce an out-of-sync grid independently of the normal restoration path
    // to verify that keyboard/programmatic saves cannot write into another row.
    internal void SelectWithoutEditorForCheck(Guid id)
    {
        _populating = true;
        try
        {
            Sentences.SelectedItems.Clear();
            Sentences.SelectedItem = Sentences.Items.Cast<UtteranceRow>().Single(row => row.Model.Id == id);
        }
        finally { _populating = false; }
    }

    internal async Task CheckReversedReadsAsync(TranscriptDocument old, TranscriptDocument current, bool oldIsBackground)
    {
        var delayed = new TaskCompletionSource<TranscriptDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = ReadSnapshotAsync(old.Recording.Id, oldIsBackground, () => delayed.Task);
        await ReadSnapshotAsync(current.Recording.Id, !oldIsBackground, () => Task.FromResult(current));
        delayed.SetResult(old);
        await pending;
    }
#endif

    private void RefreshSnapshot(TranscriptDocument snapshot)
    {
        var previousSnapshot = _document;
        if (_document is not null && !_document.AudioSkips.SequenceEqual(snapshot.AudioSkips)) StopPlayback();
        _document = snapshot;
        UpdateSpeechOptions(snapshot);
        RememberSavedText(snapshot);
        RefreshNames();
        Chunks.ItemsSource = snapshot.Chunks.Select(chunk => new ChunkRow(chunk));
        NotifyReviewChange(previousSnapshot, snapshot);
    }

    private sealed record SpeakerExclusionOption(TranscriptSpeaker Speaker)
    {
        public string Label => $"{Speaker.Name} · {Speaker.UtteranceCount} 句" + (Speaker.IsExcluded ? " · 已移除" : "");
    }

    private void RefreshExclusionChoices(TranscriptDocument document)
    {
        var previous = (SpeakerExclusionChoice.SelectedItem as SpeakerExclusionOption)?.Speaker.Key;
        var options = document.Speakers.Select(speaker => new SpeakerExclusionOption(speaker)).ToArray();
        if (!SpeakerExclusionChoice.Items.Cast<SpeakerExclusionOption>().SequenceEqual(options))
        {
            SpeakerExclusionChoice.ItemsSource = options;
            SpeakerExclusionChoice.SelectedItem = options.FirstOrDefault(option => option.Speaker.Key == previous) ?? options.FirstOrDefault();
        }
        SpeakerExclusionsPane.IsEnabled = options.Length > 0;
        EmptyTranscript.Text = document.Speakers.Any(speaker => speaker.IsExcluded)
            ? "没有保留的发言。可在「移除与恢复发言」中恢复。"
            : "当前录音还没有转写文字。";
        UpdateExclusionActions();
    }

    private void SpeakerExclusionChoice_Changed(object sender, SelectionChangedEventArgs e) => UpdateExclusionActions();

    private void UpdateExclusionActions()
    {
        if (ExcludeSpeakerButton is null || RestoreSpeakerButton is null) return;
        var selected = (SpeakerExclusionChoice.SelectedItem as SpeakerExclusionOption)?.Speaker;
        ExcludeSpeakerButton.IsEnabled = !_changingExclusion && selected is { IsExcluded: false };
        RestoreSpeakerButton.IsEnabled = !_changingExclusion && selected is { IsExcluded: true };
    }

    private async void ExcludeSpeaker_Click(object sender, RoutedEventArgs e) => await _run(() => ApplySpeakerExclusionAsync(true));
    private async void RestoreSpeaker_Click(object sender, RoutedEventArgs e) => await _run(() => ApplySpeakerExclusionAsync(false));

    internal async Task ApplySpeakerExclusionAsync(bool excluded)
    {
        if (_changingExclusion || _document is not { } document || SpeakerExclusionChoice.SelectedItem is not SpeakerExclusionOption choice
            || choice.Speaker.IsExcluded == excluded) return;
        var recordingId = document.Recording.Id;
        var navigation = _navigationRevision;
        CaptureDraft();
        StopPlayback();
        _changingExclusion = true;
        UpdateExclusionActions();
        try
        {
            await Task.Run(() => _vm.Engine.SetSpeakerExclusionAsync(recordingId, choice.Speaker.Key, excluded));
            await RefreshTranscriptAsync(recordingId);
            if (_navigationRevision == navigation && _document?.Recording.Id == recordingId)
                UiFeedback.Show(Notice, excluded
                    ? $"已移除「{choice.Speaker.Name}」的发言。今后生成的纪要使用保留的转写。"
                    : $"已恢复「{choice.Speaker.Name}」的发言。", StatusTone.Success);
        }
        finally
        {
            _changingExclusion = false;
            UpdateExclusionActions();
        }
    }
    private async void Assign_Click(object sender, RoutedEventArgs e) => await _run(() =>
        ApplyAssignmentAsync((title, description) => DangerConfirmationDialog.ConfirmAsync(this, title, description, "应用", danger: false)));

    internal async Task ApplyAssignmentAsync(Func<string, string, Task<bool>> confirm)
    {
        if (_assigningPerson) return;
        var selected = (Sentences.SelectedItem as UtteranceRow)?.Model;
        var person = PersonChoice.SelectedItem as PersonOption;
        var warning = ValidateAssignmentEditor(selected, person, out var clip);
        if (selected is null || person is null || warning is not null)
        {
            UiFeedback.Show(AssignmentFeedback, warning ?? "请先选中一句转写文字并选择人物。", StatusTone.Warning);
            return;
        }
        var plan = AssignmentPlan(person);
        var ids = plan.Ids.ToHashSet();
        var seeds = SelectedLineIds();
        var scope = AssignmentScope;
        if (ids.Count == 0)
        {
            UiFeedback.Show(AssignmentFeedback, "所选转写已变化，请重新选择。", StatusTone.Warning);
            return;
        }
        var scopeText = scope switch
        {
            TranscriptAssignmentScope.MeetingSpeaker => $"本场所选 {plan.GroupCount} 个声音组中的",
            TranscriptAssignmentScope.ChunkSpeaker => $"所选片段内 {plan.GroupCount} 个声音组中的",
            _ => "当前选中的"
        };
        var locked = LockIdentity.IsChecked == true;
        var enroll = person.Id.HasValue && !_vm.IsReviewOnly && EnrollVoice.IsChecked == true;
        UpdateAssignmentSuggestion(selected, person.Id);
        var suggestion = _selectedSuggestion;
        var sampleNotice = enroll ? "\n软件会从该人物已确认的单人发言中提取本机声音样本。" : "";
        var navigation = _navigationRevision;
        var editing = _editingRevision;
        _assigningPerson = true;
        UpdateEditorStatus();
        try
        {
            var description = person.MeetingNoise
                ? $"将{scopeText} {ids.Count} 句标为路人杂音。{MeetingNoiseHint} 该标记仅用于本场会议。"
                : $"将{scopeText} {ids.Count} 句归属为“{person.Name}”，{(locked ? "并锁定" : "不锁定")}。{sampleNotice}\n确认应用？";
            if (!await confirm(person.MeetingNoise ? "标记本场路人杂音" : "确认人物与作用范围", description)) return;
            if (navigation != _navigationRevision || _document?.Recording.Id != selected.RecordingId) return;
            var current = (Sentences.SelectedItem as UtteranceRow)?.Model;
            var currentPerson = PersonChoice.SelectedItem as PersonOption;
            warning = ValidateAssignmentEditor(current, currentPerson, out var currentClip);
            if (warning is not null || current is null || current.Id != selected.Id || currentPerson != person ||
                editing != _editingRevision || currentClip != clip || _selectedSuggestion != suggestion ||
                AssignmentScope != scope || !seeds.SetEquals(SelectedLineIds()) || !ids.SetEquals(AssignmentPlan(person).Ids))
            {
                UiFeedback.Show(AssignmentFeedback, warning ?? "所选转写已变化，请重新确认人物归属。", StatusTone.Warning);
                return;
            }

            if (person.MeetingNoise)
            {
                UiFeedback.Show(AssignmentFeedback, "正在标记本场路人杂音…");
                StopPlayback();
                var count = await _vm.Engine.MarkMeetingNoiseAsync(selected.RecordingId, seeds, scope, ids,
                    reconcileSources: !_vm.IsReviewOnly);
                if (navigation != _navigationRevision || _document?.Recording.Id != selected.RecordingId) return;
                if (editing == _editingRevision)
                    SelectPersonOption(selected.PersonId);
                else if (_editingUtterance != selected.Id && _drafts.TryGetValue(selected.Id, out var draft) && draft.MeetingNoise)
                    _drafts[selected.Id] = draft with { PersonId = selected.PersonId, MeetingNoise = false };
                await RefreshTranscriptAsync(selected.RecordingId);
                if (navigation == _navigationRevision && _document?.Recording.Id == selected.RecordingId)
                    UiFeedback.Show(Notice, $"已将 {count} 句标为本场路人杂音。可在「移除与恢复发言」中恢复。", StatusTone.Success);
                return;
            }

            UiFeedback.Show(AssignmentFeedback, "正在保存人物归属…");
            var result = scope == TranscriptAssignmentScope.SelectedLines && seeds.Count == 1
                ? await _vm.Engine.ConfirmPersonAssignmentAsync(selected.RecordingId, ids, person.Id, locked, learnVoice: enroll,
                    onlyUnidentified: suggestion.HasValue, confirmedClip: enroll ? clip : null, reconcileSources: !_vm.IsReviewOnly)
                : await _vm.Engine.ConfirmTranscriptGroupsAsync(selected.RecordingId, seeds, scope, ids, person.Id, locked,
                    learnVoice: enroll, reconcileSources: !_vm.IsReviewOnly);
            if (_selectedSuggestion == suggestion) _selectedSuggestion = null;
            await RefreshTranscriptAsync(selected.RecordingId);
            if (navigation != _navigationRevision || _document?.Recording.Id != selected.RecordingId) return;
            var sampleStatus = enroll ? $"新增 {result.SampleCount} 份声音样本，复用 {result.ReusedCount} 份。" : "";
            UiFeedback.Show(AssignmentFeedback, $"已保存 {result.AssignedCount} 句人物归属。{sampleStatus}{result.VoiceWarning}",
                result.VoiceWarning is null ? StatusTone.Success : StatusTone.Warning);
        }
        catch (InvalidOperationException error) when (AgentEngine.IsPersonAssignmentValidationError(error))
        {
            if (navigation == _navigationRevision)
                UiFeedback.Show(AssignmentFeedback, error.Message, StatusTone.Warning);
        }
        finally
        {
            _assigningPerson = false;
            UpdateEditorStatus();
        }
    }
    private async void CreatePerson_Click(object sender, RoutedEventArgs e) => await _run(CreatePersonAsync);

    internal async Task CreatePersonAsync()
    {
        if (_creatingPerson) return;
        var submitted = NewPersonName.Text;
        var name = submitted.Trim();
        if (name is "" or "?" or "？")
        {
            UiFeedback.Show(AssignmentFeedback, "请填写新人物姓名。", StatusTone.Warning);
            return;
        }

        var navigation = _navigationRevision;
        var editing = _editingRevision;
        _creatingPerson = true;
        try
        {
            var created = await _vm.Voice.CreatePersonAsync(name);
            if (NewPersonName.Text == submitted) NewPersonName.Clear();
            await _vm.RefreshAsync();
            if (navigation != _navigationRevision) return;

            // The person list is ready even if the transcript snapshot is still refreshing.
            RefreshChoices();
            if (editing == _editingRevision && PersonChoice.Items.OfType<PersonOption>()
                .FirstOrDefault(person => person.Id == created.Id) is { } option)
                PersonChoice.SelectedItem = option;
            UiFeedback.Show(AssignmentFeedback, $"已新建人物“{created.Name}”。", StatusTone.Success);
        }
        finally { _creatingPerson = false; }
    }
    private async void Rematch_Click(object sender, RoutedEventArgs e) => await _run(RematchCurrentAsync);
    public async Task RematchCurrentAsync()
    {
        if (_document is null) return;
        var recordingId = _document.Recording.Id;
        await _vm.Engine.RematchAsync(recordingId);
        await RefreshTranscriptAsync(recordingId);
        if (_document?.Recording.Id == recordingId) UiFeedback.Show(Notice, "本地重新匹配完成；锁定的人物判断已保留。", StatusTone.Success);
    }
    private void Play_Click(object sender, RoutedEventArgs e) => PlaySelected();
    private void Sentences_DoubleClick(object sender, MouseButtonEventArgs e) => PlaySelected();
    private async void PlaySelected() => await _run(PlayUtteranceAsync);
    internal Task PlayUtteranceAsync() => PlayUtteranceAsync(_reviewingMicrophone);
    private async Task PlayUtteranceAsync(bool isolatedChannel)
    {
        var selected = Selected();
        if (selected.StartMs is not { } start || selected.EndMs is not { } end || end <= start)
            throw new InvalidOperationException("这句缺少可靠的时间戳，可选择「试听整场」。");
        var document = _document!;
        StopPlayback();
        if (!isolatedChannel && TranscriptWeb.IsVisible && _review is not null)
        {
            if (ReviewPresented) _review.Push("playLine", new { recordingId = document.Recording.Id, revision = _pageSerial, id = selected.Id });
            else _playOnReady = selected.Id;
            return;
        }
        var playback = _playbackRevision;
        var tracks = await AudioPreviewPlayer.ExcerptTracksAsync(_vm.Engine, document, selected, isolatedChannel);
        if (CanPlay(document.Recording.Id, playback)) _preview.Play(tracks, _vm.Engine.DecodePlaybackFileAsync, _document!.AudioSkips, start, end);
    }

    private async void PlayRecording_Click(object sender, RoutedEventArgs e) => await _run(async () =>
    {
        if (_document is not { } document) return;
        StopPlayback();
        var playback = _playbackRevision;
        var tracks = await Task.Run(() => _vm.Engine.GetTranscriptPlaybackTracks(document.Recording.Id));
        if (CanPlay(document.Recording.Id, playback)) _preview.Play(tracks, _vm.Engine.DecodePlaybackFileAsync, _document!.AudioSkips);
    });

    private bool CanPlay(Guid recordingId, long revision) => IsVisible && _playbackRevision == revision && _document?.Recording.Id == recordingId;

    private void UpdatePlaybackStatus()
    {
        StopAudioButton.IsEnabled = _preview.IsActive;
        if (_preview.Error is { } error) PlaybackStatus.Text = error;
        else if (_preview.IsOpening) PlaybackStatus.Text = "正在准备试听…";
        else if (_preview.IsActive)
        {
            var position = MainViewModel.FormatTime(_preview.PositionMs);
            PlaybackStatus.Text = "正在试听 · " + position + (_preview.EndMs is { } end ? " / " + MainViewModel.FormatTime(end) : "");
        }
        else PlaybackStatus.Text = "";
        PlaybackStatus.Visibility = PlaybackStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    public void StopPlayback()
    {
        _playOnReady = null;
        _playbackRevision++;
        _preview.Stop();
        StopReviewAudio();
    }
    private void View_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateLayoutMode();
    private void UpdateLayoutMode()
    {
        if (ReadingColumn is null) return;
        var compact = ActualWidth < 1040;
        ReadingColumn.Width = compact ? new GridLength(1, GridUnitType.Star) : new GridLength(5, GridUnitType.Star);
        EditorGap.Width = compact ? new GridLength(0) : new GridLength(24);
        EditorColumn.Width = compact ? new GridLength(0) : new GridLength(3, GridUnitType.Star);
        Grid.SetColumn(EditorPane, compact ? 0 : 2); Grid.SetRow(EditorPane, compact ? 1 : 0);
        EditorPane.Margin = compact ? new Thickness(0, 20, 0, 0) : new Thickness(0);
        // In a narrow window the editor belongs to the page's single scrolling surface.
        // Keep only the transcript list bounded, so long rows stay virtualized and editor
        // actions are measured into the outer scroll extent instead of being clipped.
        EditorPane.MaxHeight = double.PositiveInfinity;
        EditorPane.VerticalScrollBarVisibility = compact ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        TranscriptReadingPane.Height = compact ? Math.Clamp(ActualHeight * 0.48, 220, 340) : double.NaN;
        TranscriptLayout.RowDefinitions[0].Height = compact ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        TranscriptLayout.RowDefinitions[1].Height = compact ? GridLength.Auto : new GridLength(0);
        DetailRoot.RowDefinitions[2].Height = compact ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        if (compact)
        {
            DetailRoot.ClearValue(HeightProperty);
            DetailRoot.MinHeight = 0;
        }
        else
        {
            if (!BindingOperations.IsDataBound(DetailRoot, HeightProperty)) DetailRoot.SetBinding(HeightProperty, new System.Windows.Data.Binding(nameof(ScrollViewer.ViewportHeight)) { Source = DetailScroll });
            DetailRoot.MinHeight = 500 + (ErrorRecovery.IsExpanded ? 220 : 0);
        }
    }
    private void Stop_Click(object sender, RoutedEventArgs e) => StopPlayback();
    private async void Export_Click(object sender, RoutedEventArgs e) => await _run(async () =>
    {
        if (_document is null) throw new InvalidOperationException("请先打开一条录音。");
        var (format, ext) = ExportFormat.SelectedIndex switch
        {
            0 => (MeetingAudioAgent.Core.Domain.ExportFormat.Markdown, ".md"),
            1 => (MeetingAudioAgent.Core.Domain.ExportFormat.Txt, ".txt"),
            2 => (MeetingAudioAgent.Core.Domain.ExportFormat.Srt, ".srt"),
            3 => (MeetingAudioAgent.Core.Domain.ExportFormat.ShareJson, ".json"),
            4 => (MeetingAudioAgent.Core.Domain.ExportFormat.Json, ".json"),
            _ => throw new InvalidOperationException("请选择导出格式。")
        };
        var dialog = new Microsoft.Win32.SaveFileDialog { Title = "导出转写", FileName = Path.GetFileNameWithoutExtension(_document.Recording.Name) + ext, DefaultExt = ext, Filter = $"转写文件 (*{ext})|*{ext}", InitialDirectory = Directory.Exists(_vm.Settings.OutputDirectory) ? _vm.Settings.OutputDirectory : null };
        if (dialog.ShowDialog() != true) return;
        await ExportToAsync(format, dialog.FileName);
    });
    public async Task<ExportResult> ExportToAsync(MeetingAudioAgent.Core.Domain.ExportFormat format, string destination)
    {
        if (_document is null) throw new InvalidOperationException("请先打开一条录音。");
        var result = await _vm.Engine.ExportAsync(_document.Recording.Id, format, destination); UiFeedback.Show(Notice, "已导出：" + result.Path + (result.Warnings.Count > 0 ? "\n" + string.Join("\n", result.Warnings) : ""), result.Warnings.Count > 0 ? StatusTone.Warning : StatusTone.Success); return result;
    }
    private ChunkSummary SelectedChunk() => (Chunks.SelectedItem as ChunkRow)?.Model ?? throw new InvalidOperationException("请先在片段状态表中选中一片。");
    private void UpdateRecoveryActions()
    {
        if (RetryChunkButton is null) return;
        var state = (Chunks.SelectedItem as ChunkRow)?.Model.State;
        var canProcess = _vm is not null && !_vm.IsReviewOnly;
        RetryChunkButton.IsEnabled = canProcess && state is ChunkState.Failed or ChunkState.ConfigurationError;
        KeepChunkButton.IsEnabled = canProcess && Chunks.SelectedItem is ChunkRow
            { Model: { State: ChunkState.Uncertain, UncertainResultKept: false } };
        ResendChunkButton.IsEnabled = canProcess && state == ChunkState.Uncertain;
        if (_vm?.IsReviewOnly == true)
        {
            RetryChunkButton.ToolTip = KeepChunkButton.ToolTip = ResendChunkButton.ToolTip = "离线预览中不修改处理队列";
        }
    }
    private async void Retry_Click(object sender, RoutedEventArgs e) => await _run(async () =>
    {
        if (_vm.IsReviewOnly) return;
        var chunk = SelectedChunk();
        var recordingId = _document!.Recording.Id;
        if (chunk.State is not (ChunkState.Failed or ChunkState.ConfigurationError)) throw new InvalidOperationException("仅失败或设置错误的片段可以在此重试。不确定结果请使用专用操作。");
        if (!await DangerConfirmationDialog.ConfirmAsync(this, "重试失败片段", "重新发送此片段会新增一次服务请求，可能产生费用。确认重试？", "重试", danger: false)) return;
        await _vm.Engine.RetryChunkAsync(chunk.Id);
        await RefreshTranscriptAsync(recordingId);
    });
    private async void Keep_Click(object sender, RoutedEventArgs e) => await ResolveAsync(false);
    private async void Resend_Click(object sender, RoutedEventArgs e) => await ResolveAsync(true);
    private async Task ResolveAsync(bool resend) => await _run(async () =>
    {
        if (_vm.IsReviewOnly) return;
        var chunk = SelectedChunk();
        var recordingId = _document!.Recording.Id;
        if (chunk.State != ChunkState.Uncertain) throw new InvalidOperationException("请选择结果不确定的片段。");
        if (resend && !await DangerConfirmationDialog.ConfirmAsync(this, "结果不确定",
            "前一次请求可能已成功并产生费用，但本机没有完整结果。重新发送可能重复计费。确认仅重新发送此片段？", "重新发送", danger: false)) return;
        await _vm.Engine.ResolveUncertainAsync(chunk.Id, resend);
        await RefreshTranscriptAsync(recordingId);
        if (!resend)
        {
            await _vm.RefreshAsync();
            UiFeedback.Show(Notice, "已保留现有转写。", StatusTone.Success);
        }
    });
    private sealed record PersonOption(Guid? Id, string Name, bool MeetingNoise = false);
}
