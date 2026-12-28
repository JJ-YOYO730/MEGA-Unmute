using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Storage;
using Microsoft.Data.Sqlite;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App;

/// <summary>Exercises recording library controls, with no credentials or remote service calls.</summary>
internal sealed class RecordingLibraryActionsCheck(MainWindow window, AppServices services, string folder)
{
    private sealed record Check(string Name, bool Pass, string? Details);
    private RecordingsWebPage _recordings = null!;
    private readonly List<Check> _checks = [];

    internal static async Task<bool> RunAsync(MainWindow window, AppServices services, string folder)
    {
        Directory.CreateDirectory(folder);
        var check = new RecordingLibraryActionsCheck(window, services, folder);
        try { await check.VerifyAsync(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            check._checks.Add(new("recording-library-workflow", false, error.ToString()));
        }
        await File.WriteAllTextAsync(Path.Combine(folder, "ui-actions-recording-library.json"), JsonSerializer.Serialize(new
        {
            syntheticData = true,
            externalRequests = 0,
            results = check._checks.Select(result => new { name = result.Name, pass = result.Pass, details = result.Details })
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return check._checks.Count > 0 && check._checks.All(result => result.Pass);
    }

    private async Task VerifyAsync()
    {
        var original = services.SettingsService.Load();
        if (services.IsReviewOnly || services.SettingsService.HasApiKey || services.SettingsService.HasTextApiKey
            || original.AutoGenerateMinutes || original.AutoProcessNewRecordings || original.ApiBaseUrl.Length != 0 || original.TextApiBaseUrl.Length != 0)
            throw new InvalidOperationException("录音操作检查需要无密钥、无服务地址和自动处理的合成资料副本。");
        if (services.FollowUps.ConfiguredSelfPersonId is null)
        {
            var self = await services.Voice.CreatePersonAsync("录音库验收本人");
            await services.FollowUps.SaveSettingsAsync(new() { SelfPersonId = self.Id, DesktopNotificationsEnabled = false });
        }
        var fixture = await MeetingTitleEvidenceFixture.SeedAsync(services, folder);
        await ShowRecordingsAsync();
        await CheckTitlesAsync(fixture);
        using var reducedMotion = Presentation.AppearanceResources.OverrideMotionForTesting(false);
        window.SetStatus("较早的操作结果", StatusTone.Success, () => throw new InvalidOperationException("旧的撤销仍然可用"));
        await EvaluateAsync("toast('录音列表已更新', null, 'warning')");
        await UntilAsync(() => window.Status.Text == "录音列表已更新", "网页反馈替换原生提示");
        Record("web-toast-replaces-native-toast", window.StatusIcon.IsVisible && !window.StatusUndo.IsVisible);
        await UntilAsync(() => !window.StatusPanel.IsVisible, "网页反馈自动消失");
        Record("toast-expires-without-animation", !window.StatusPanel.HasAnimatedProperties);
        reducedMotion.Dispose();

        var importedPath = await CheckFilterAsync();
        var filtered = await services.Engine.GetExcludedRecordingsAsync(RecordingVisibility.Filtered);
        var importedId = filtered.Single(item => item.SourcePath == importedPath).Id;
        await CheckDeleteAsync(importedId, importedPath, fixture.Backfilled[3].Id, fixture.Backfilled[4].Id);
        await CheckProcessingGuardAsync();
        await CheckFollowUpsAsync(fixture.Backfilled[1].Id);
        await CheckMicrophoneReviewAsync();

        window.Navigate(AppPage.Settings);
        var settings = window.Settings;
        settings.LoadValues();
        settings.RecordingMinimumSeconds.Text = original.RecordingMinimumSeconds.ToString();
        settings.RecordingSpeechMinimumSeconds.Text = original.RecordingSpeechMinimumSeconds.ToString();
        settings.SaveValues();
    }

    private async Task OpenTranscriptToolsAsync(Guid id)
    {
        await window.OpenTranscriptAsync(id);
        var detail = window.Detail;
        if (detail.ReviewForChecks is { } reader)
        {
            try { await UntilAsync(() => detail.PresentedRevisionForChecks > 0, "回听正文"); }
            catch (InvalidOperationException error)
            {
                throw new InvalidOperationException($"回听正文未显示。page={window.Pages.SelectedIndex}, detail={detail.IsVisible}, " +
                    $"classic={detail.Sentences.IsVisible}, reader={detail.TranscriptWeb.IsVisible}, ready={reader.IsReady}, " +
                    $"suspended={reader.IsSuspended}, state={await reader.EvalAsync("JSON.stringify([typeof doc,doc?.revision,latestRevision])")}", error);
            }
            await reader.EvalAsync("advanced()");
            await UntilAsync(() => !detail.TranscriptWeb.IsVisible && detail.Sentences.IsVisible, "原文工具");
        }
    }

    private async Task CheckMicrophoneReviewAsync()
    {
        var id = Guid.NewGuid();
        var self = Guid.NewGuid();
        var store = new SqliteRepository(services.Paths);
        store.SaveRecording(new(id, "麦克风核对样例.wav", null, null, "fixture", RecordingState.Completed, DurationMs: 18_000)
            { MicrophoneSelfOnlyRequested = true, MicrophoneSelfPersonId = self, ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer });
        var mic = new Chunk(Guid.NewGuid(), id, 0, "fixture", "", 0, 288_000, 16_000, "", ChunkState.Completed)
            { Channel = AudioChannel.Microphone, MicrophoneSelfPersonId = self };
        var pc = mic with { Id = Guid.NewGuid(), Index = 1, Channel = AudioChannel.Computer, MicrophoneSelfPersonId = null };
        store.SaveChunk(mic);
        store.SaveChunk(pc);
        var pending = new Utterance(Guid.NewGuid(), id, mic.Id, 0, "我来确认下周交付时间。", null, "2", 0, 6000, 0, 6000);
        var hidden = new Utterance(Guid.NewGuid(), id, mic.Id, 1, "周五之前把评审反馈汇总一下。", null, "3", 6500, 11_500, 6500, 11_500)
            { MicrophoneSelfScore = .22f };
        store.SaveUtterances([pending, hidden, pending with
            { Id = Guid.NewGuid(), ChunkId = pc.Id, OriginalText = "我已经发了评审邀请。" }]);
        await OpenTranscriptToolsAsync(id);
        var detail = window.Detail;
        Record("retranscribe-unavailable-without-source", detail.RetranscribeButton.IsVisible
            && !detail.RetranscribeButton.IsEnabled && Equals(detail.RetranscribeButton.ToolTip, "原始录音不可用，无法重新转写。"));
        Record("mic-unconfirmed-visible-hidden-absent", detail.ReviewMicrophoneButton.IsVisible
            && detail.Sentences.Items.Cast<UtteranceRow>().Any(row => row.Model.Id == pending.Id && row.Identity == "未确认")
            && detail.Sentences.Items.Cast<UtteranceRow>().All(row => row.Model.Id != hidden.Id));
        Click(detail.ReviewMicrophoneButton);
        detail.SelectUtterance(hidden.Id);
        Record("mic-one-click-review-shows-hidden", detail.Sentences.Items.Count == 2 && detail.RestoreMicrophoneButton.IsVisible
            && detail.Sentences.SelectedItem is UtteranceRow { Identity: "已隐藏" });
        await UiTourRunner.ResizeForTourAsync(window, 96, 1366, 768);
        await CaptureDialogAsync(window, Path.Combine(folder, "filter-review.png"));
        Click(detail.RestoreMicrophoneButton);
        await UntilAsync(() => store.GetUtterances(id).Any(line => line.Id == hidden.Id && line.MicrophoneFilterRestored), "恢复隐藏的麦克风发言");
        await UntilAsync(() => detail.Sentences.Items.OfType<UtteranceRow>().Any(row =>
            row.Model.Id == hidden.Id && row.MicrophoneState == MicrophoneReviewState.Unconfirmed)
            && !detail.RestoreMicrophoneButton.IsVisible, "恢复后原文工具已刷新");
        await OpenTranscriptToolsAsync(id);
        if (Equals(detail.ReviewMicrophoneButton.Content, "返回全部转写")) Click(detail.ReviewMicrophoneButton);
        Record("mic-restore-survives-reopening", detail.Sentences.Items.Cast<UtteranceRow>().Any(row => row.Model.Id == hidden.Id));
        var recording = store.GetRecording(id);
        store.SaveRecording(recording with { AudioRetiredAtUtc = DateTimeOffset.UtcNow });
        await OpenTranscriptToolsAsync(id);
        Record("retranscribe-disabled-after-audio-retention", !detail.RetranscribeButton.IsEnabled && detail.RetranscriptionUnavailable.IsVisible
            && detail.RetranscriptionUnavailable.Text.Contains("原始录音已清理"));
    }

    private async Task CheckTitlesAsync(MeetingTitleEvidenceResult fixture)
    {
        await UntilAsync(async () => await EvaluateAsync($"state.rows.some(r => r.id === '{fixture.Backfilled[0].Id}')") == "true", "标题合成数据入库");
        foreach (var sample in fixture.Backfilled)
        {
            var expectedTitle = JsonSerializer.Serialize(sample.Title);
            var expectedLabel = JsonSerializer.Serialize(sample.SourceLabel ?? "");
            await ExpectJsAsync("title-" + sample.Title,
                $"document.querySelector('{Row(sample.Id)} .title')?.textContent === {expectedTitle} && " +
                $"(document.querySelector('{Row(sample.Id)} .rec-source-label')?.textContent || '') === {expectedLabel}");
        }
        await ExpectJsAsync("manual-title-kept",
            $"document.querySelector('{Row(fixture.ManualId)} .title')?.textContent === '人工指定的交付名称'");
        var fallback = window.ViewModel.Recordings.Single(row => row.Id == fixture.UnextractableId).LocalRecordingTime;
        await ExpectJsAsync("generic-title-falls-back-to-start",
            $"document.querySelector('{Row(fixture.UnextractableId)} .title')?.textContent === {JsonSerializer.Serialize($"{fallback:yyyy-MM-dd HH:mm} 会议")}");
        await EvaluateAsync($"setFilterText('{fallback:yyyyMMdd}_'); renderList(); document.querySelector('#page').scrollTop = 0");
        await ExpectJsAsync("title-source-tags-visible",
            "new Set([...document.querySelectorAll('.rec-source-label')].map(label => label.textContent)).size === 3");
        await UiTourRunner.ResizeForTourAsync(window, 96, 1366, 768);
        var titlesPath = Path.Combine(folder, "titles.png");
        await UiTourRunner.CapturePageAsync(window, titlesPath);
        Record("screenshot-titles.png", new FileInfo(titlesPath) is { Exists: true, Length: > 1000 });
        var roster = Row(fixture.Backfilled[2].Id) + " .rec-people";
        await EvaluateAsync($"document.querySelector('{roster}').scrollIntoView({{ block: 'nearest' }})");
        await ExpectJsAsync("roster-only-identified-avatars", $"document.querySelectorAll('{roster} .person-avatar').length === 1 && " +
            $"document.querySelector('{roster}').title === '林予青、有待归属发言' && " +
            $"!document.querySelector('{roster} .rec-unknown') && !document.querySelector('{roster}').textContent.includes('有待归属发言') && " +
            $"document.querySelector('{roster}').closest('.rec').getAttribute('aria-label').includes('有待归属发言')");
        await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, "recordings.png"));
        await EvaluateAsync("setFilterText(''); renderList()");

        var undo = fixture.Backfilled[0];
        await EvaluateAsync($"document.querySelector('{Row(undo.Id)} [data-act=more]').click();document.querySelector('#recMenu [data-library-action=undo-title]').click()");
        await ExpectJsAsync("restore-original-title",
            $"document.querySelector('{Row(undo.Id)} .title')?.textContent === {JsonSerializer.Serialize(undo.OriginalTitle)}");
        var meeting = (await services.Meetings.GetMeetingAsync(undo.Id)).Meeting;
        Record("original-title-undo-persisted", !meeting.CanUndoTitleBackfill && meeting.Title == undo.OriginalTitle);
    }

    private async Task<string> CheckFilterAsync()
    {
        window.Navigate(AppPage.Settings);
        var settings = window.Settings;
        settings.LoadValues();
        settings.RecordingMinimumSeconds.Text = "60";
        settings.RecordingSpeechMinimumSeconds.Text = "10";
        settings.SaveValues();
        var saved = services.SettingsService.Load();
        settings.LoadValues();
        Record("filter-thresholds-save-and-reload",
            saved.RecordingMinimumSeconds == 60 && saved.RecordingSpeechMinimumSeconds == 10
            && settings.RecordingMinimumSeconds.Text == "60" && settings.RecordingSpeechMinimumSeconds.Text == "10");

        var input = Path.Combine(Path.GetDirectoryName(services.Paths.DataRoot)!, "recording-check-audio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(input);
        var audio = Path.Combine(input, "短录音样例.wav");
        WriteWave(audio);
        File.SetLastWriteTimeUtc(audio, DateTime.UtcNow.AddMinutes(-15));
        var previousInputs = services.Settings.InputDirectories;
        var previousPolicy = services.Settings.CompletionPolicy;
        try
        {
            services.Settings.InputDirectories = [input];
            services.Settings.CompletionPolicy = CompletionPolicy.Stable;
            var scan = await services.Engine.ScanImportedDirectoryAsync(input);
            Record("imported-short-wave-scan", scan.Found == 1 && scan.Errors.Count == 0, string.Join(" · ", scan.Errors));
        }
        finally
        {
            services.Settings.InputDirectories = previousInputs;
            services.Settings.CompletionPolicy = previousPolicy;
        }

        await ShowRecordingsAsync();
        var filtered = (await services.Engine.GetExcludedRecordingsAsync(RecordingVisibility.Filtered)).Single(item => item.SourcePath == audio);
        Record("short-wave-filtered-without-transcription", filtered.DurationMs is > 0 and < 60_000
            && filtered.TotalChunks == 0 && filtered.IsImported && File.Exists(audio), filtered.FilterReason);
        await ExpectJsAsync("filtered-not-in-library", $"!state.rows.some(r => r.id === '{filtered.Id}') && state.filteredCount > 0");
        await ChooseChipAsync(5, "filtered");
        await ExpectJsAsync("filtered-row-available",
            $"document.querySelector('{Row(filtered.Id)} [data-act=restore]')?.textContent === '恢复到录音库'");
        await CapturePageAsync("rec-filtered.png");
        await ChooseChipAsync(0, "library");
        return audio;
    }

    private async Task CheckDeleteAsync(Guid importedId, string importedPath, Guid first, Guid second)
    {
        await ChooseChipAsync(5, "filtered");
        await EvaluateAsync($"document.querySelector('{Row(importedId)} [data-act=restore]').click()");
        await ExpectJsAsync("restored-row-removed-from-filter", $"!state.rows.some(r => r.id === '{importedId}')");
        await ChooseChipAsync(0, "library");
        await ExpectJsAsync("restore-returns-to-normal-library", $"state.rows.some(r => r.id === '{importedId}' && r.canStart)");
        await CheckMicrophoneFilterAsync(importedId);

        await EvaluateAsync($"document.querySelector('{Row(importedId)} [data-act=more]').click();document.querySelector('#recMenu [data-library-action=delete]').click()");
        var single = await WaitForDialogAsync();
        Record("single-delete-menu-and-unchecked-original",
            single.Title == "删除后 30 天内可在最近删除中恢复" && Equals(single.ConfirmButton.Foreground, window.FindResource("Brush.Danger.Foreground")) && single.RecycleImported.Visibility == Visibility.Visible && !single.RecycleImportedAudio);
        await CaptureDialogAsync(single, Path.Combine(folder, "delete-confirm.png"));
        var origin = window.PointToScreen(new System.Windows.Point());
        var end = window.PointToScreen(new System.Windows.Point(window.ActualWidth, window.ActualHeight));
        var center = single.PointToScreen(new System.Windows.Point(single.ActualWidth / 2, single.ActualHeight / 2));
        static bool Near(System.Windows.Point a, System.Windows.Point b) =>
            Math.Abs(a.X - b.X) < 3 && Math.Abs(a.Y - b.Y) < 3;
        Record("confirmation-layer-centered", single.Content is System.Windows.Controls.Border { CornerRadius.TopLeft: 12, Effect: System.Windows.Media.Effects.DropShadowEffect }
            && window.OwnedWindows.OfType<Window>().Any(item => item != single && item.IsVisible
                && Near(item.PointToScreen(new System.Windows.Point()), origin)
                && Near(item.PointToScreen(new System.Windows.Point(item.ActualWidth, item.ActualHeight)), end)
                && item.Background is System.Windows.Media.SolidColorBrush { Color.A: > 0 and < 255 })
            && Math.Abs(center.X - (origin.X + end.X) / 2) < 3 && Math.Abs(center.Y - (origin.Y + end.Y) / 2) < 3,
            $"dx={center.X - (origin.X + end.X) / 2}, dy={center.Y - (origin.Y + end.Y) / 2}, " +
            $"from={origin} to={end} mid={center}, owner={window.ActualWidth}x{window.ActualHeight}, layers={string.Join(',', window.OwnedWindows.OfType<Window>().Select(w => w.ActualWidth))}");
        UiTourRunner.CaptureVisibleWindow(window, Path.Combine(folder, "confirm.png"));
        Click(single.ConfirmButton);
        await ExpectJsAsync("single-delete-removes-library-row", $"!state.rows.some(r => r.id === '{importedId}') && state.deletedCount > 0");
        await UntilAsync(() => window.StatusUndo.IsVisible, "删除撤销提示");
        Record("default-delete-keeps-imported-original", File.Exists(importedPath));
        Click(window.StatusUndo);
        await ExpectJsAsync("single-delete-undo", $"state.rows.some(r => r.id === '{importedId}')");

        await EvaluateAsync($"document.querySelector('{Row(first)}').click();document.querySelector('{Row(second)}').click()");
        await ExpectJsAsync("selection-shows-batch-delete",
            "document.querySelector('#selCount').textContent === '已选 2 项' && !document.querySelector('#deleteSel').disabled");
        await EvaluateAsync("document.querySelector('#deleteSel').click()");
        var batch = await WaitForDialogAsync();
        Record("batch-delete-confirmation", Equals(batch.ConfirmButton.Content, "删除 2 项录音"));
        Click(batch.ConfirmButton);
        await ExpectJsAsync("batch-delete-removes-both", $"!state.rows.some(r => ['{first}', '{second}'].includes(r.id)) && state.deletedCount >= 2");
        await UntilAsync(() => window.StatusUndo.IsVisible, "批量删除撤销提示");
        Click(window.StatusUndo);
        await ExpectJsAsync("batch-undo-restores-both", $"state.rows.filter(r => ['{first}', '{second}'].includes(r.id)).length === 2");
        var restored = await services.Meetings.GetMeetingAsync(first);
        Record("batch-undo-restores-minutes-and-transcript", restored.CurrentVersion is not null && restored.Source.Lines.Count > 0);

        await DeleteSingleFromSelectionAsync(importedId);
        await ChooseChipAsync(6, "deleted");
        await ExpectJsAsync("recent-deleted-controls", $"!!document.querySelector('{Row(importedId)} [data-act=restore]') && !!document.querySelector('{Row(importedId)} [data-act=purge]')");
        await CapturePageAsync("recently-deleted.png");
        await EvaluateAsync($"document.querySelector('{Row(importedId)} [data-act=restore]').click()");
        await ExpectJsAsync("restored-leaves-recent-delete", $"!state.rows.some(r => r.id === '{importedId}')");
        await ChooseChipAsync(0, "library");
        await ExpectJsAsync("recent-delete-restores-library", $"state.rows.some(r => r.id === '{importedId}')");

        await DeleteSingleFromSelectionAsync(importedId);
        await ChooseChipAsync(6, "deleted");
        await ExpectJsAsync("recent-delete-again", $"!!document.querySelector('{Row(importedId)} [data-act=purge]')");
        await EvaluateAsync($"document.querySelector('{Row(importedId)} [data-act=purge]').click()");
        var permanent = await WaitForDialogAsync();
        Record("permanent-delete-confirmation", permanent.Title == "彻底删除后无法恢复" && !permanent.RecycleImportedAudio);
        Click(permanent.ConfirmButton);
        await ExpectJsAsync("permanent-delete-removes-row", $"!state.rows.some(r => r.id === '{importedId}')");
        var disappeared = false;
        try { _ = new SqliteRepository(services.Paths).GetRecording(importedId); }
        catch (InvalidOperationException) { disappeared = true; }
        Record("permanent-delete-removes-app-data-and-keeps-import", disappeared && File.Exists(importedPath));
        await ChooseChipAsync(0, "library");
    }

    private async Task DeleteSingleFromSelectionAsync(Guid id)
    {
        await EvaluateAsync($"document.querySelector('{Row(id)}').click()");
        await ExpectJsAsync("single-selection-delete-enabled", "!document.querySelector('#deleteSel').hidden && !document.querySelector('#deleteSel').disabled");
        await EvaluateAsync("document.querySelector('#deleteSel').click()");
        Click((await WaitForDialogAsync()).ConfirmButton);
        await ExpectJsAsync("selected-row-deleted", $"!state.rows.some(r => r.id === '{id}') && state.deletedCount > 0");
    }

    private async Task CheckProcessingGuardAsync()
    {
        services.Engine.Pause();
        var id = Guid.NewGuid();
        new SqliteRepository(services.Paths).SaveRecording(new Recording(id, "处理中样例.wav", id.ToString("N"), null, "library-check",
            RecordingState.Transcribing, DurationMs: 120_000));
        await window.ViewModel.RefreshAsync();
        await ExpectJsAsync("processing-row-shown", $"!!document.querySelector('{Row(id)}')");
        await EvaluateAsync($"document.querySelector('{Row(id)}').click()");
        await ExpectJsAsync("processing-disables-selection-delete",
            "document.querySelector('#deleteSel').disabled && document.querySelector('#selDeleteReason').textContent.includes('处理')");
        await EvaluateAsync($"document.querySelector('{Row(id)} [data-act=more]').click()");
        await ExpectJsAsync("processing-disables-menu-delete",
            "document.querySelector('#recMenu [data-library-action=delete]')?.disabled === true && document.querySelector('#rowDeleteReason').textContent.includes('处理')");
        await EvaluateAsync("document.querySelector('#clearSel').click()");
    }

    private async Task CheckFollowUpsAsync(Guid meeting)
    {
        var details = await services.Meetings.GetMeetingAsync(meeting);
        var before = await services.FollowUps.GetCenterAsync();
        var self = before.Settings.SelfPersonId ?? throw new InvalidOperationException("合成资料缺少跟进身份设置。");
        var line = details.Source.Lines.First();
        var cite = new FollowUpEvidence(meeting, details.Meeting.Title, line.Id, line.UtteranceId, line.Text, line.Speaker, line.StartMs, null);
        var confirmed = new FollowUpTask("library-confirmed-" + Guid.NewGuid().ToString("N"), self, "保留已确认的验证记录",
            null, null, FollowUpDirection.Promised, FollowUpTaskState.Open, null, null, null, null, [cite])
        { UpdatedAtUtc = services.FollowUps.UtcNow.AddSeconds(1) };
        var suggested = confirmed with { Id = "library-suggested-" + Guid.NewGuid().ToString("N"), Title = "待确认的验证记录", State = FollowUpTaskState.Suggested };
        SaveFollowUpFixture(Path.Combine(services.Paths.DataRoot, "assistant.db"), [confirmed, suggested]);
        var seeded = await services.FollowUps.ReadStoredCenterAsync();
        Record("confirmed-and-unconfirmed-followups-seeded", seeded.Tasks.Any(task => task.Id == confirmed.Id)
            && seeded.Tasks.Any(task => task.Id == suggested.Id));

        await window.OpenMeetingAsync(meeting);
        var reader = window.MinutesWeb ?? throw new InvalidOperationException("需要新版纪要阅读页。");
        await UntilAsync(() => window.Minutes.MeetingId == meeting && window.MinutesUsesWebReader, "已打开要删除的会议");
        await UntilAsync(async () => await reader.EvalAsync("!document.querySelector('#minutes-more').hidden") == "true", "纪要更多菜单");
        await reader.EvalAsync("document.querySelector('#minutes-more').click();document.querySelector('[data-action=deleteMeeting]').click()");
        var prompt = await WaitForDialogAsync();
        Record("minutes-more-delete", Equals(prompt.ConfirmButton.Content, "删除会议"));
        Click(prompt.ConfirmButton);
        await UntilAsync(() => window.Pages.SelectedIndex == (int)AppPage.Recordings && window.StatusUndo.IsVisible, "纪要删除后返回录音库");
        var summaries = await services.Meetings.GetMeetingSummariesAsync();
        var noTranscript = false;
        try { _ = await services.Engine.GetTranscriptAsync(meeting); }
        catch (KeyNotFoundException) { noTranscript = true; }
        Record("deletion-hides-minutes-and-transcript", summaries.All(row => row.Id != meeting) && noTranscript);

        window.Navigate(AppPage.Assistant);
        var followUps = window.FollowUpsWeb ?? throw new InvalidOperationException("需要新版跟进页。");
        var selector = $".fu[data-id=\"{confirmed.Id}\"]";
        await UntilAsync(async () => await followUps.EvalAsync(
            $"document.querySelector('{selector}')?.textContent.includes('来源会议已删除') === true") == "true", "已确认跟进显示来源会议已删除");
        var center = await services.FollowUps.ReadStoredCenterAsync();
        var retained = center.Tasks.Single(task => task.Id == confirmed.Id);
        Record("confirmed-followup-keeps-deleted-source-label", retained.State == FollowUpTaskState.Open
            && retained.Evidence.Any(quote => !quote.SourceAvailable && quote.MeetingTitle == "来源会议已删除"));
        Record("unconfirmed-followup-hidden", center.Tasks.All(task => task.Id != suggested.Id));
    }

    private async Task CheckMicrophoneFilterAsync(Guid id)
    {
        await UntilAsync(async () => (await services.Meetings.GetMeetingSummariesAsync()).Any(m => m.Id == id), "可设置的录音详情");
        await window.OpenMeetingAsync(id);
        var web = window.MinutesWeb!;
        // Imported audio has no known mic/computer split: the switch is unavailable and says why.
        await UntilAsync(async () => web.IsShown && await web.EvalAsync(
            "document.querySelector('#mic-enabled')?.disabled === true && document.querySelector('#mic-status').textContent.includes('声道来源未确认')") == "true", "未分声道时开关不可用");
        Record("filter-disabled-without-separate-lanes", true);
        var layoutStore = new SqliteRepository(services.Paths);
        layoutStore.SaveRecording(layoutStore.GetRecording(id) with { ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer });
        await window.ViewModel.RefreshAsync();
        await UntilAsync(async () => await web.EvalAsync("document.querySelector('#mic-enabled')?.disabled === false") == "true", "单场开关");
        await web.EvalAsync("document.querySelector('#mic-enabled').click()");
        await UntilAsync(() => Task.FromResult(window.ViewModel.Recordings.FirstOrDefault(row => row.Id == id)?.Filter?.Requested == true), "请求已记录");
        Record("web-filter-request-shared-with-transcript", true);
        await OpenTranscriptToolsAsync(id);
        await UntilAsync(() => window.Detail.IsVisible && window.Detail.FilterMicrophone.IsChecked == true, "转写页同步单场开关");
        using var db = SqliteDatabase.Open(services.Paths.DatabasePath, readOnly: true);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM microphone_filter WHERE recording_id=$id AND requested=1 AND applied IS NULL AND reason IS NULL";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        Record("filter-request-counted-once-before-transcription", Convert.ToInt32(cmd.ExecuteScalar()) == 1);
        var store = new SqliteRepository(services.Paths);
        var original = store.GetRecording(id);
        try
        {
            store.SaveRecording(original with { State = RecordingState.Completed, SpeechProcessingNote =
                "本次未应用麦克风过滤。本人档案缺少当前模型可用的已确认声音样本，使用普通混合转写。" });
            await window.ViewModel.RefreshAsync();
            await UntilAsync(() => Equals(window.Detail.FilterRemedy.Content, "去补声音样本"), "显示缺样本的回退");
            cmd.CommandText = "SELECT count(*) FROM microphone_filter WHERE recording_id=$id AND requested=1 AND applied=0 AND reason LIKE '%声音样本%'";
            Record("fallback-replaces-pending-outcome", Convert.ToInt32(cmd.ExecuteScalar()) == 1 && !window.Detail.FilterMicrophone.IsEnabled);
            Click(window.Detail.FilterRemedy);
            await UntilAsync(() => window.Detail.VoiceEnrollmentPane.IsExpanded, "打开补样位置");
        }
        finally { store.SaveRecording(original); await ShowRecordingsAsync(); }
    }

    private async Task ShowRecordingsAsync()
    {
        await window.ViewModel.RefreshAsync();
        window.Navigate(AppPage.Recordings);
        await UntilAsync(() => window.RecordingsWeb is { IsShown: true }, "新版录音列表初始化");
        _recordings = window.RecordingsWeb!;
        await UntilAsync(async () => await EvaluateAsync("typeof state === 'object' && state !== null") == "true", "录音列表状态推送");
        await ChooseChipAsync(0, "library");
    }

    private async Task ChooseChipAsync(int chip, string collection)
    {
        await EvaluateAsync($"document.querySelector('[data-chip=\"{chip}\"]').click()");
        await UntilAsync(async () => await EvaluateAsync($"state.collection === '{collection}' && document.querySelector('[data-chip=\"{chip}\"]').classList.contains('on')") == "true", collection + " 筛选");
    }

    private async Task CapturePageAsync(string name)
    {
        await Dispatcher.Yield(DispatcherPriority.Render);
        await _recordings.CaptureAsync(Path.Combine(folder, name)).WaitAsync(TimeSpan.FromSeconds(15));
        Record("screenshot-" + name, new FileInfo(Path.Combine(folder, name)) is { Exists: true, Length: > 1000 });
    }

    private async Task ExpectJsAsync(string name, string condition)
    {
        await UntilAsync(async () => await EvaluateAsync(condition) == "true", name);
        Record(name, true);
    }

    private Task<string> EvaluateAsync(string script) => _recordings.EvalAsync(script).WaitAsync(TimeSpan.FromSeconds(8));
    private static string Row(Guid id) => $".rec[data-id=\"{id}\"]";
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));

    private async Task<RecordingDeletionDialog> WaitForDialogAsync()
    {
        RecordingDeletionDialog? current = null;
        await UntilAsync(() => (current = window.OwnedWindows.OfType<RecordingDeletionDialog>().FirstOrDefault(dialog => dialog.IsVisible)) is not null,
            "录音删除确认框");
        // WPF can report IsVisible before layout and per-monitor placement finish.
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        return current!;
    }

    private void Record(string name, bool passed, string? details = null) => _checks.Add(new(name, passed, details));

    private static Task UntilAsync(Func<bool> condition, string name) => UntilAsync(() => Task.FromResult(condition()), name);

    private static async Task UntilAsync(Func<Task<bool>> condition, string name)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(12))
        {
            if (await condition()) return;
            await Task.Delay(75);
        }
        throw new InvalidOperationException($"检查超时：{name}");
    }

    private static async Task CaptureDialogAsync(Window dialog, string path)
    {
        await Dispatcher.Yield(DispatcherPriority.Render);
        dialog.UpdateLayout();
        var surface = (FrameworkElement)dialog.Content;
        var dpi = VisualTreeHelper.GetDpi(surface);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(surface.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(surface.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(surface);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        png.Save(stream);
    }

    private static void WriteWave(string path)
    {
        const int rate = 8000, frames = rate * 2, bytes = frames * sizeof(short);
        using var writer = new BinaryWriter(File.Create(path), Encoding.ASCII);
        writer.Write("RIFF"u8);
        writer.Write(36 + bytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * sizeof(short));
        writer.Write((short)sizeof(short));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(bytes);
        writer.Write(new byte[bytes]);
    }

    private static void SaveFollowUpFixture(string path, IReadOnlyList<FollowUpTask> tasks)
    {
        using var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        database.Open();
        using var transaction = database.BeginTransaction(deferred: false);
        foreach (var task in tasks)
        {
            using var command = database.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO followup_tasks(id,profile_id,state,payload) VALUES($id,$profile,$state,$payload)";
            command.Parameters.AddWithValue("$id", task.Id);
            command.Parameters.AddWithValue("$profile", task.SelfPersonId.ToString("N"));
            command.Parameters.AddWithValue("$state", (int)task.State);
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(task));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
