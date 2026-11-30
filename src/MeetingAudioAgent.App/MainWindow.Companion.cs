using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private readonly CancellationTokenSource _companionLifetime = new();
    private readonly DispatcherTimer _companionTimer = new(DispatcherPriority.Background);
    private Task _companionWork = Task.CompletedTask;
    private bool _companionAutomatic;
    private bool _companionRefreshRequested;
    private bool _companionSourceChanged;
    private bool _companionActionRunning;
    private bool _backgroundCompanionNotified;
    private bool _genericTrayBalloon;
    private string? _companionBalloonId;
    private DateTimeOffset? _companionAudioRetry;
    private Popup? _companionPopup;
    private CompanionCardView? _companionView;
    private CompanionCard? _activeCompanionCard;
    private AudioPreviewPlayer? _companionPlayer;
    private bool _companionOpenedExplicitly;

    internal CompanionCard? ActiveCompanionCard => _companionPopup?.IsOpen == true ? _activeCompanionCard : null;
    internal FrameworkElement? CompanionCardVisual => _companionView;
    internal IReadOnlyList<CompanionNowRow> CompanionNowRows { get; private set; } = [];
    private bool CompanionWindowActive => IsVisible && WindowState != WindowState.Minimized && (IsActive || !_companionAutomatic);
    private bool CompanionCaptureBusy => Volatile.Read(ref _companionCaptureBusy) != 0;
    private bool TrayBalloonAvailable => _tray is { Visible: true } && !_followUpBalloon
        && _companionBalloonId is null && !_genericTrayBalloon;

    private void ConnectCompanion()
    {
        _services.Engine.VoiceAdvisoriesChanged += CompanionVoiceAdvisoriesChanged;
        _companionTimer.Tick += (_, _) =>
        {
            _companionTimer.Stop();
            if (!_companionWork.IsCompleted) return;
            var includeMeetings = _companionSourceChanged;
            _companionRefreshRequested = _companionSourceChanged = false;
            _companionWork = EvaluateCompanionAsync(includeMeetings);
        };
        Settings.CompanionSettingsChanged += (_, _) =>
        {
            _ = UpdateFollowUpRemindersAsync();
            _ = RefreshPipPreferencesAsync();
            CloseCompanionPopup();
            RefreshCompanionPersonPanel();
            RequestCompanionEvaluation(includeMeetings: true);
        };
        Activated += (_, _) =>
        {
            _backgroundCompanionNotified = false;
            RequestCompanionEvaluation();
        };
        Deactivated += (_, _) =>
        {
            HideCompanionPopup();
            RequestCompanionEvaluation();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) HideCompanionPopup();
            RequestCompanionEvaluation();
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) HideCompanionPopup();
            RequestCompanionEvaluation();
        };
        LocationChanged += (_, _) => RepositionCompanion();
        SizeChanged += (_, _) => RepositionCompanion();
    }

    private void OnCompanionHabitsChanged()
    {
        if (_activeCompanionCard?.WrapUp?.Habit is not null) CloseCompanionPopup();
        RequestCompanionEvaluation();
    }

    internal void EnableCompanion()
    {
        if (_companionAutomatic || _services.IsReviewOnly) return;
        _companionAutomatic = true;
        _ = RefreshPipPreferencesAsync();
        _services.Meetings.Changed += CompanionMeetingsChanged;
        RequestCompanionEvaluation(includeMeetings: true);
    }

    private void CompanionMeetingsChanged(object? sender, EventArgs e) =>
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => RequestCompanionEvaluation(includeMeetings: true)));

    private void CompanionVoiceAdvisoriesChanged(object? sender, Core.Domain.AgentStateChangedEventArgs e)
    {
        _services.Companion.InvalidateVoiceQuestions();
        if (!_companionLifetime.IsCancellationRequested)
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => RequestCompanionEvaluation()));
    }

    private void RequestCompanionEvaluation(bool includeMeetings = false)
    {
        if (!_companionAutomatic || _companionLifetime.IsCancellationRequested) return;
        _companionRefreshRequested = true;
        _companionSourceChanged |= includeMeetings;
        if (_companionWork.IsCompleted) ArmCompanionTimer(TimeSpan.FromMilliseconds(260));
    }

    private void ArmCompanionTimer(TimeSpan interval)
    {
        _companionTimer.Stop();
        if (!_companionAutomatic || _companionLifetime.IsCancellationRequested) return;
        _companionTimer.Interval = interval < TimeSpan.FromMilliseconds(25) ? TimeSpan.FromMilliseconds(25) : interval;
        _companionTimer.Start();
    }

    private void CompanionCaptureChanged()
    {
        if (CompanionCaptureBusy) HideCompanionPopup();
        RequestCompanionEvaluation();
    }

    internal async Task EvaluateCompanionAsync(bool includeMeetings = true, bool? isRecording = null)
    {
        if (_services.IsReviewOnly || _companionLifetime.IsCancellationRequested) return;
        var service = _services.Companion;
        var token = _companionLifetime.Token;
        try
        {
            var cards = await Task.Run(async () =>
            {
                await service.RefreshAsync(includeMeetings, token);
                return service.ReadPending();
            }, token);
            token.ThrowIfCancellationRequested();
            PublishCompanionCards(cards);

            var busy = isRecording ?? CompanionCaptureBusy;
            var canFloat = CompanionWindowActive && ActiveCommandPalette is null;
            var canNotify = !CompanionWindowActive && TrayBalloonAvailable && !_backgroundCompanionNotified;
            var quietHours = service.IsQuiet(isRecording: false);
            var quiet = busy || quietHours;
            if (_pipQuiet != quietHours)
            {
                _pipQuiet = quietHours;
                UpdateFloatingPip();
            }
            if (quiet)
            {
                if (busy || !_companionOpenedExplicitly) HideCompanionPopup();
                return;
            }
            if (_activeCompanionCard is { } current)
            {
                if (current.State != CompanionCardState.Pending || cards.Any(card => card.Id == current.Id))
                {
                    if (canFloat && _companionPopup is not null) _companionPopup.IsOpen = true;
                    return;
                }
                CloseCompanionPopup();
            }
            if (_companionActionRunning || !canFloat && !canNotify ||
                cards.All(card => card.Deferred || card.PresentedAtUtc.HasValue || card.ReadAtUtc.HasValue)) return;

            // The existing recorder monitor supplies live meeting state. If automatic recording is
            // off, inspect audio sessions only just before holding or presenting a pending card.
            if (isRecording is null && _services.Capture is { } capture
                && await Task.Run(capture.DetectMeetingAudioForCompanion, token))
            {
                _companionAudioRetry = service.UtcNow.AddSeconds(15);
                return;
            }
            _companionAudioRetry = null;
            token.ThrowIfCancellationRequested();
            busy = isRecording ?? CompanionCaptureBusy;
            canFloat = CompanionWindowActive && ActiveCommandPalette is null;
            canNotify = !CompanionWindowActive && TrayBalloonAvailable && !_backgroundCompanionNotified;
            if ((!canFloat && !canNotify) || _activeCompanionCard is not null || _companionActionRunning) return;
            if (service.TryPresentNext(busy) is not { } next) return;
            if (canFloat) ShowCompanionCard(next);
            else if (_tray is { } tray)
            {
                _companionBalloonId = next.Id;
                _backgroundCompanionNotified = true;
                tray.ShowBalloonTip(5500, App.ProductName, "有一张伙伴卡片，点击查看。", System.Windows.Forms.ToolTipIcon.Info);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (_companionAutomatic && error is not OutOfMemoryException)
        {
            Debug.WriteLine("伙伴卡片更新失败：" + error.Message);
        }
        finally
        {
            if (_companionAutomatic && !token.IsCancellationRequested)
            {
                if (_companionRefreshRequested) ArmCompanionTimer(TimeSpan.FromMilliseconds(260));
                else
                {
                    try
                    {
                        var now = service.UtcNow;
                        var wake = service.NextWakeUtc(isRecording ?? CompanionCaptureBusy);
                        if (_pipEnabled && service.NextQuietChangeUtc() is { } quietChange && (wake is null || quietChange < wake))
                            wake = quietChange;
                        if (_companionAudioRetry is { } retry && retry > now && (wake is null || retry < wake)) wake = retry;
                        if (wake is { } due) ArmCompanionTimer(due - now);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        Debug.WriteLine("伙伴卡片排程失败：" + error.Message);
                    }
                }
            }
        }
    }

    private void PublishCompanionCards(IReadOnlyList<CompanionCard> cards)
    {
        SetTrayCompanionPending(cards.Any(card => !card.Deferred));
        CompanionNowRow[] rows = [];
        if (cards.Count > 0)
        {
            var zone = MeetingTime.GetTimeZone(_services.Companion.TimeZoneId);
            rows = cards.Select(card => new CompanionNowRow(card.Id,
                card.Kind == CompanionKind.Question && card.Tasks.FirstOrDefault() is { } task ? "确认跟进 · " + task.Title : card.Title,
                card.Body, card.ReadAtUtc is null, PipAvatar.ForCompanion(card.Kind), PipAvatar.At(card.CreatedAtUtc, zone))).ToArray();
        }
        if (CompanionNowRows.SequenceEqual(rows)) return;
        CompanionNowRows = rows;
        Today.ShowCompanionCards(rows, OpenCompanionCardAsync);
        _todayWeb?.CompanionCardsChanged(rows);
    }

    internal Task ActivateCompanionNotificationAsync(string id)
    {
        ShowFromTray();
        Navigate(AppPage.Today);
        return OpenCompanionCardAsync(id);
    }

    internal async Task OpenCompanionCardAsync(string id)
    {
        if (_services.IsReviewOnly || _companionLifetime.IsCancellationRequested || _companionActionRunning) return;
        if (CompanionCaptureBusy)
        {
            SetStatus("录音或会议结束后，可在「此刻」打开卡片。");
            return;
        }
        SetCompanionActionRunning(true);
        try
        {
            var service = _services.Companion;
            var result = await Task.Run(() =>
            {
                var cards = service.ReadPending();
                if (!cards.Any(card => card.Id == id)) return (Card: (CompanionCard?)null, Cards: cards);
                service.MarkRead(id);
                cards = service.ReadPending();
                return (Card: cards.FirstOrDefault(card => card.Id == id), Cards: cards);
            });
            PublishCompanionCards(result.Cards);
            if (!CompanionCaptureBusy && result.Card is { State: CompanionCardState.Pending } pending)
                ShowCompanionCard(pending, explicitly: true);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SetStatus("伙伴卡片未能打开：" + error.Message, StatusTone.Warning);
        }
        finally { SetCompanionActionRunning(false); }
    }

    private void ShowCompanionCard(CompanionCard card, bool explicitly = false, IReadOnlyList<PersonProfile>? people = null,
        string? undoMessage = null)
    {
        _activeCompanionCard = card;
        _companionOpenedExplicitly = explicitly;
        if (_companionPopup is null)
        {
            _companionPopup = new Popup
            {
                PlacementTarget = (UIElement)Content, Placement = PlacementMode.Custom,
                AllowsTransparency = true, StaysOpen = true,
                CustomPopupPlacementCallback = (popup, target, _) =>
                [
                    new(new System.Windows.Point(Math.Max(0, target.Width - popup.Width - 8),
                        Math.Max(0, target.Height - popup.Height - 5)), PopupPrimaryAxis.None)
                ]
            };
        }
        var zone = MeetingTime.GetTimeZone(_services.Companion.TimeZoneId);
        var view = new CompanionCardView(card, ActOnCompanionCardAsync, evidence => CompanionEvidenceTime(evidence, zone),
            time => TimeZoneInfo.ConvertTime(time, zone).ToString("M月d日 HH:mm", CultureInfo.InvariantCulture),
            zone, people, undoMessage);
        view.IsEnabled = !_companionActionRunning;
        view.SizeChanged += (_, _) => RepositionCompanion();
        view.PreviewKeyDown += async (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            args.Handled = true;
            await ActOnCompanionCardAsync(undoMessage is null && people is null ? "later" : "close", null);
        };
        var frame = new System.Windows.Controls.Grid();
        frame.Children.Add(view);
        _companionView = view;
        _companionPopup.Child = frame;
        _companionPopup.IsOpen = CompanionWindowActive || explicitly && IsVisible && WindowState != WindowState.Minimized;
    }

    private void RepositionCompanion()
    {
        if (_companionPopup is { IsOpen: true } popup) popup.HorizontalOffset = popup.HorizontalOffset == 0 ? .01 : 0;
    }

    private void HideCompanionPopup()
    {
        if (_companionPopup is not null) _companionPopup.IsOpen = false;
        _companionPlayer?.Stop();
    }

    private void CloseCompanionPopup()
    {
        HideCompanionPopup();
        _activeCompanionCard = null;
        _companionOpenedExplicitly = false;
        if (_companionPopup is not null) _companionPopup.Child = null;
        _companionView = null;
    }

    private static string CompanionEvidenceTime(FollowUpEvidence evidence, TimeZoneInfo zone)
    {
        var time = (evidence.SpokenAt ?? evidence.MeetingStartUtc) is { } when
            ? TimeZoneInfo.ConvertTime(when, zone)
                .ToString("M月d日 HH:mm", CultureInfo.InvariantCulture) : "";
        return evidence.StartMs is { } start
            ? string.Join(" · ", new[] { time, MainViewModel.FormatTime(start) }.Where(value => value.Length > 0))
            : time;
    }

    internal Task OpenCompanionEvidenceAsync(FollowUpEvidence evidence) =>
        evidence.SourceAvailable && evidence.UtteranceId != Guid.Empty
            ? OpenTranscriptAtAsync(evidence.MeetingId, evidence.UtteranceId.ToString("N"))
            : OpenMeetingAsync(evidence.MeetingId);

    private async Task PlayCompanionEvidenceAsync(FollowUpEvidence evidence)
    {
        if (!evidence.SourceAvailable || evidence.StartMs is not { } start || evidence.EndMs is not { } end || end <= start) return;
        if (_companionPlayer is { IsActive: true }) { _companionPlayer.Stop(); return; }
        var cardId = _activeCompanionCard?.Id;
        var document = await _services.Engine.GetTranscriptAsync(evidence.MeetingId);
        var line = document.Utterances.FirstOrDefault(item => item.Id == evidence.UtteranceId);
        if (line is null || line.StartMs != start || line.EndMs != end
            || !string.Equals(line.DisplayText.Trim(), evidence.OriginalText.Trim(), StringComparison.Ordinal)
            && !string.Equals(line.OriginalText.Trim(), evidence.OriginalText.Trim(), StringComparison.Ordinal))
            throw new InvalidOperationException("原始转写已更新，请打开会议核对这句。");
        var tracks = await AudioPreviewPlayer.ExcerptTracksAsync(_services.Engine, document, line);
        if (ActiveCompanionCard?.Id != cardId) return;
        if (_companionPlayer is null)
        {
            _companionPlayer = new AudioPreviewPlayer();
            _companionPlayer.Changed += () =>
            {
                _companionView?.PlaybackChanged(_companionPlayer.IsActive);
                if (_companionPlayer.Error is { } error) _companionView?.SetFeedback(error);
            };
        }
        _companionPlayer.Play(tracks, _services.Engine.DecodePlaybackFileAsync, document.AudioSkips, start, end);
    }

    private async Task ActOnCompanionCardAsync(string action, object? value)
    {
        if (_activeCompanionCard is not { } card || _companionActionRunning) return;
        SetCompanionActionRunning(true);
        var service = _services.Companion;
        try
        {
            switch (action)
            {
                case "close":
                    CloseCompanionPopup();
                    break;
                case "later":
                    await Task.Run(() => service.Defer(card.Id));
                    CloseCompanionPopup();
                    break;
                case "ignore":
                    await Task.Run(() => service.Ignore(card.Id));
                    CloseCompanionPopup();
                    break;
                case "less":
                    await Task.Run(() => { service.IncreaseSilence(card.Kind); service.Defer(card.Id); });
                    Settings.RefreshCompanionPreferences();
                    CloseCompanionPopup();
                    SetStatus("已减少这类提醒。", StatusTone.Success);
                    break;
                case "review" or "wrap-more":
                    await Task.Run(() => service.Defer(card.Id));
                    CloseCompanionPopup();
                    Navigate(AppPage.Assistant);
                    if (_followUpsWeb is not null && FollowUpsWebHost.Visibility == Visibility.Visible)
                        _followUpsWeb.FocusCompanionTasks(value as string[] ?? card.Tasks.Select(task => task.Id).ToArray());
                    else Assistant.ShowSection("followups");
                    break;
                case "confirm-all":
                    await ConfirmCompanionCardAsync(card);
                    break;
                case "play" when value is FollowUpEvidence clip:
                    await PlayCompanionEvidenceAsync(clip);
                    return;
                case "other":
                    await DeclineCompanionQuestionAsync(card);
                    return;
                case "mine" when card.Tasks.FirstOrDefault() is { } mine:
                    await AnswerCompanionCardAsync(card, mine.SelfPersonId);
                    break;
                case "skip":
                    await AnswerCompanionCardAsync(card, null);
                    break;
                case "voice-yes" or "voice-no":
                    var confirmed = await service.ResolveVoiceQuestionAsync(card.Id, action == "voice-yes");
                    CloseCompanionPopup();
                    SetStatus(confirmed ? (action == "voice-yes" ? "已确认发言人。" : "已记录否认。") : "这条发言人建议已更新。",
                        confirmed ? StatusTone.Success : StatusTone.Warning);
                    break;
                case var select when select.StartsWith("person:", StringComparison.Ordinal) && value is Guid owner:
                    await AnswerCompanionCardAsync(card, owner);
                    break;
                case "wrap-done":
                    await Task.Run(() => service.MarkProcessed(card.Id));
                    CloseCompanionPopup();
                    break;
                case "weekly-review" when card.ReviewWeek is { } week:
                    Navigate(AppPage.Today);
                    if (Pages.SelectedIndex != (int)AppPage.Today || _todayWeb is null) break;
                    _todayWeb.OpenWeeklyReview(week);
                    await Task.Run(() => service.MarkProcessed(card.Id));
                    CloseCompanionPopup();
                    break;
                case "commitment-timeline" when card.CommitmentId is { } commitment:
                    Navigate(AppPage.Assistant);
                    if (Pages.SelectedIndex != (int)AppPage.Assistant || _followUpsWeb is null) break;
                    _followUpsWeb.OpenTimeline(commitment);
                    await Task.Run(() => service.MarkProcessed(card.Id));
                    CloseCompanionPopup();
                    break;
                case var edit when value is string id && edit.StartsWith("wrap-", StringComparison.Ordinal):
                    await ApplyCompanionWrapUpAsync(card, id, edit.StartsWith("wrap-complete:", StringComparison.Ordinal)
                        ? FollowUpUpdateKind.Complete : FollowUpUpdateKind.Reschedule);
                    break;
                case "undo":
                    await UndoCompanionCardAsync(card);
                    break;
                case "tomorrow" or "fact" when value is CompanionFact first:
                    CloseCompanionPopup();
                    if (first.Evidence.FirstOrDefault() is { } firstLine) await OpenCompanionEvidenceAsync(firstLine);
                    else if (first.MeetingId is { } meetingId) await OpenMeetingAsync(meetingId);
                    else if (first.ScheduleId is not null) { Navigate(AppPage.Assistant); await OpenFollowUpSectionAsync("prep"); }
                    break;
                case var evidence when evidence.StartsWith("evidence:", StringComparison.Ordinal) && value is FollowUpEvidence line:
                    CloseCompanionPopup();
                    await OpenCompanionEvidenceAsync(line);
                    break;
            }
            PublishCompanionCards(await Task.Run(service.ReadPending));
            RequestCompanionEvaluation();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (_companionView is not null) _companionView.SetFeedback(error.Message);
            else SetStatus("伙伴卡片操作未完成：" + error.Message, StatusTone.Warning);
        }
        finally { SetCompanionActionRunning(false); }
    }

    private void SetCompanionActionRunning(bool running)
    {
        _companionActionRunning = running;
        if (_companionView is { } view) view.IsEnabled = !running;
    }

    private async Task ConfirmCompanionCardAsync(CompanionCard card)
    {
        var service = _services.Companion;
        var confirmed = await Task.Run(() => service.ConfirmAllAsync(card.Id));
        if (!confirmed) { _companionView?.SetFeedback("这些建议已经更新，请在我的跟进中核对。"); return; }
        ShowCompanionCard(service.ReadCard(card.Id) ?? card, _companionOpenedExplicitly, undoMessage: "已加入我的跟进");
        CompanionFollowUpsUpdated();
    }

    private async Task AnswerCompanionCardAsync(CompanionCard card, Guid? owner)
    {
        var service = _services.Companion;
        if (!await Task.Run(() => service.AnswerAsync(card.Id, owner)))
        {
            _companionView?.SetFeedback("这条建议已经更新，请在我的跟进中核对。");
            return;
        }
        var updated = service.ReadCard(card.Id);
        if (owner is not null && updated is { CanUndo: true })
            ShowCompanionCard(updated, _companionOpenedExplicitly, undoMessage: "已确认负责人");
        else CloseCompanionPopup();
        if (owner is not null) CompanionFollowUpsUpdated();
    }

    private async Task DeclineCompanionQuestionAsync(CompanionCard card)
    {
        CloseCompanionPopup();
        var service = _services.Companion;
        if (!await Task.Run(() => service.DeclineQuestionAsync(card.Id)))
        {
            SetStatus("这条建议已经更新，请在我的跟进中核对。", StatusTone.Warning);
            return;
        }
        PublishCompanionCards(await Task.Run(service.ReadPending));
        CompanionFollowUpsUpdated();
        RequestCompanionEvaluation();
        SetStatus("已标记为不是我的", StatusTone.Success,
            undo: async () =>
            {
                await UndoCompanionCardAsync(card);
                await OpenCompanionCardAsync(card.Id);
            },
            secondaryLabel: "指定给…", secondary: async () =>
            {
                if (await Task.Run(() => service.ReadCard(card.Id)) is not { QuestionDeclined: true } declined) return;
                var self = declined.Tasks.Single().SelfPersonId;
                var people = (await _services.Voice.GetPersonsAsync()).Where(person => person.Id != self).ToArray();
                ShowCompanionCard(declined, explicitly: true, people: people);
            });
    }

    private async Task ApplyCompanionWrapUpAsync(CompanionCard card, string id, FollowUpUpdateKind kind)
    {
        var service = _services.Companion;
        if (!await Task.Run(() => service.ApplyWrapUpAsync(card.Id, id, kind)))
        {
            _companionView?.SetFeedback("这件事已经更新，请在我的跟进中核对。");
            return;
        }
        var updated = service.ReadCard(card.Id) ?? card;
        ShowCompanionCard(updated, _companionOpenedExplicitly);
        _companionView?.SetFeedback(kind == FollowUpUpdateKind.Complete ? "已完成" : "已改到明天", canUndo: updated.CanUndo);
        if (kind == FollowUpUpdateKind.Complete) CelebratePipCompletion();
        CompanionFollowUpsUpdated();
    }

    private async Task UndoCompanionCardAsync(CompanionCard card)
    {
        var service = _services.Companion;
        if (!await Task.Run(() => service.UndoAsync(card.Id)))
        {
            _companionView?.SetFeedback("事项已经有新改动，当前操作无法撤销。");
            return;
        }
        SetStatus("已撤销。", StatusTone.Success);
        var updated = service.ReadCard(card.Id);
        if (updated is { State: CompanionCardState.Pending } && card.Kind == CompanionKind.WrapUp)
            ShowCompanionCard(updated, _companionOpenedExplicitly);
        else CloseCompanionPopup();
        CompanionFollowUpsUpdated();
    }

    private void CompanionFollowUpsUpdated()
    {
        _ = UpdateFollowUpRemindersAsync();
        Today.RequestFollowUpRefresh();
        _todayWeb?.FollowUpsChanged();
        _followUpsWeb?.RequestRefresh();
        RefreshCompanionPersonPanel();
    }

    internal async Task CaptureCompanionCardAsync(string path)
    {
        var element = _companionPopup?.Child as FrameworkElement
            ?? throw new InvalidOperationException("没有打开的伙伴卡片。");
        await Dispatcher.Yield(DispatcherPriority.Render);
        element.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(element);
        var bitmap = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(element.ActualWidth * dpi.DpiScaleX)),
            Math.Max(1, (int)Math.Ceiling(element.ActualHeight * dpi.DpiScaleY)),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private void StopCompanion()
    {
        _companionTimer.Stop();
        _services.Meetings.Changed -= CompanionMeetingsChanged;
        _services.Engine.VoiceAdvisoriesChanged -= CompanionVoiceAdvisoriesChanged;
        _companionLifetime.Cancel();
        CloseCompanionPopup();
    }

    internal Task WaitForCompanionAsync() => _companionWork;
}
