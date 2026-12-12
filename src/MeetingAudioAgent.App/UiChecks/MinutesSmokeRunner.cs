using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;
using Microsoft.Web.WebView2.Core;

namespace MeetingAudioAgent.App;

/// <summary>Actual WPF and durable pipeline, isolated synthetic audio and controllable generators; no network.</summary>
internal static class MinutesSmokeRunner
{
    internal static async Task<int> RunAsync(App app)
    {
        var directory = Path.Combine(Path.GetTempPath(), "MeetingAudioAgent-Minutes-Smoke", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        var checks = new List<string>(); AppServices? services = null; MainWindow? window = null;
        var asr = new FixtureAsr(); var generator = new FixtureGenerator();
        var followUpClock = new FollowUpSmokeClock(new DateTimeOffset(2026, 11, 18, 9, 0, 0, TimeSpan.FromHours(8)));
        var report = Path.Combine(directory, "minutes-smoke-report.json");
        try
        {
            var input = Path.Combine(directory, "input"); Directory.CreateDirectory(input);
            var settings = new AppSettings
            {
                InputDirectories = [input], OutputDirectory = Path.Combine(directory, "exports"),
                RecordingMinimumSeconds = 0, RecordingSpeechMinimumSeconds = 0,
                CompletionPolicy = CompletionPolicy.Strict, ScanIntervalSeconds = 3600,
                ApiBaseUrl = "https://synthetic-asr.invalid", TextApiBaseUrl = "https://synthetic-text.invalid/v1",
                TextApiModel = "synthetic-only",
                ModelPath = Path.Combine(directory, "unavailable.onnx")
            };
            var paths = AppPaths.CreateDefault(Path.Combine(directory, "data"));
            services = new AppServices(paths, settings, asr, minutesGenerator: generator, followUpClock: followUpClock);
            services.SettingsService.Save(settings);
            services.SettingsService.SaveTextApiKey("synthetic-key-no-network", settings.TextApiBaseUrl);
            services.SettingsService.SaveApiKey("synthetic-asr-key-no-network");
            window = new MainWindow(services, true); app.MainWindow = window; window.Show();
            await window.InitializeAsync();
            Require(window.Pages.SelectedIndex == (int)AppPage.Today, "应用未默认进入今日");
            await window.Today.RefreshAsync(); Capture(window, directory, "today-empty");
            UiSmokeChecks.VerifyPageAutomation(window, "SelectedDay");
            checks.Add("实际WPF启动默认今日，未扫描空状态可显示；所有数据和测试密钥在独立临时目录");

            await services.Engine.ScanAsync();
            window.Settings.Workspace.Text = "synthetic unsaved settings draft";
            Require(window.SetAutomaticRun(true) && window.AutomaticRun.IsChecked == true && window.Settings.HasUnsavedChanges
                && window.Settings.Workspace.Text == "synthetic unsaved settings draft"
                && services.SettingsService.Load() is { AutoProcessNewRecordings: true, AutoGenerateMinutes: true },
                "打开自动运行没有同步保存两项设置，或覆盖了未保存的表单草稿");
            window.Settings.LoadValues();
            var recordingPath = Path.Combine(input, "20261117_093000_多片合成会议.wav");
            WriteWave(recordingPath, 241);
            await services.Engine.ScanAsync();
            var recording = (await services.Engine.GetRecordingsAsync()).Single();
            Require(recording.DurationMs == 241_000 && asr.Calls == 0, "录音时长未在转写前从本机音频读取");
            var day = new DateOnly(2026, 11, 17);
            var start = new DateTimeOffset(2026, 11, 17, 9, 30, 0, TimeSpan.FromHours(8));
            var importDeadline = DateTime.UtcNow.AddSeconds(10);
            while (!(await services.Meetings.GetDayAsync(day)).Meetings.Any(m => m.Id == recording.Id) && DateTime.UtcNow < importDeadline) await Task.Delay(50);
            var inferred = await services.Meetings.GetMeetingAsync(recording.Id);
            Require(inferred.Meeting.StartUtc == start && inferred.Source.StartUtc == start
                && inferred.Meeting.StartTimeSource == MeetingStartTimeSource.Filename,
                "完整文件名时间没有自动成为会议开始时间");
            checks.Add("完整文件名时间按会议时区进入当日时间线，原文使用同一开始时间");
            await services.Meetings.SetMeetingMetadataAsync(recording.Id, "接口方案评审", start, start.AddSeconds(241));
            await File.WriteAllTextAsync(recordingPath + settings.CompletionMarkerSuffix,
                JsonSerializer.Serialize(SourceSnapshot.CaptureVersion(recordingPath, true)));
            await services.Engine.ScanAsync();
            await generator.Entered.Task.WaitAsync(TimeSpan.FromSeconds(40));
            await window.Today.SelectDayAsync(day); await window.OpenMeetingAsync(recording.Id);
            Require(window.Minutes.ProcessingIndicator.IsVisible && window.Minutes.ProcessingIndicator.Estimate is not null,
                "整理纪要处理中没有显示预估进度条");
            Capture(window, directory, "minutes-processing");
            generator.Release.TrySetResult();
            var failed = await WaitAsync(services, recording.Id, d => d.Status == MinutesJobState.Uncertain);
            Require(failed.CurrentVersion is null, "不确定请求错误保存为完整结果");
            await window.Minutes.LoadAsync(recording.Id); await window.ViewModel.RefreshAsync(); await IdleAsync(window);
            Capture(window, directory, "minutes-uncertain");
            UiSmokeChecks.VerifyPageAutomation(window, "MeetingTitle");
            await window.ViewModel.RefreshAsync(); window.RecordingFilter.SelectedIndex = 2;
            Require(window.Recordings.Items.Cast<MeetingAudioAgent.App.ViewModels.RecordingRow>().Any(row => row.Id == recording.Id && row.StateLabel == "纪要待核对"), "纪要不确定结果必须进入问题筛选并显示对应阶段。");
            window.RecordingFilter.SelectedIndex = 3;
            Require(window.Recordings.Items.Count == 0, "纪要失败的录音不能显示为整场已完成。");
            window.RecordingFilter.SelectedIndex = 0;
            Require((await services.Engine.GetTranscriptAsync(recording.Id)).Chunks.Count == 2 && asr.Calls == 2, "241秒未形成两个原场会议切片");
            Require((await services.Engine.GetTranscriptAsync(recording.Id)).Utterances.Count == 2, "失败后原文不可读");
            Require((await services.Meetings.GetMeetingAsync(recording.Id)).Source.Lines[1].StartMs >= 240000,
                "第二切片时间没有保持原录音全局偏移");
            checks.Add("自动运行开关保存并保留设置草稿；新录音结束后自动转写、整理并显示进度和失败；241秒音频的两片归于同一场会议");

            generator.FailBody = false;
            await services.Meetings.RetryMeetingAsync(recording.Id);
            var complete = await WaitAsync(services, recording.Id, d => d.CurrentVersion is not null);
            Require(generator.ExtractCalls == 1, "重试未复用已成功的持久化步骤");
            Require(asr.Calls == 2, "重试纪要重新调用了ASR");
            var archive = (await WaitAsync(services, recording.Id, d => d.Meeting.ArchiveDirectory is not null)).Meeting.ArchiveDirectory!;
            const string archiveWeek = "2026-11-16至2026-11-22";
            const string archiveStem = "2026-11-17 09-30 接口方案评审";
            var archivedHtml = Path.Combine(archive, archiveWeek, archiveStem, "2026-11-17_接口方案评审_会议纪要.html");
            Require(archive == Path.GetFullPath(settings.OutputDirectory)
                && File.Exists(archivedHtml) && await File.ReadAllTextAsync(archivedHtml) == complete.CurrentVersion!.Artifact.Html
                && !File.Exists(Path.ChangeExtension(archivedHtml, ".txt")),
                "已采用纪要未自动写入统一归档目录");
            checks.Add("已采用的完整纪要按会议目录自动归档，HTML 与当前版本一致");
            await services.Meetings.RetryDayAsync(day);
            await WaitDayAsync(services, day);
            await window.Today.SelectDayAsync(day); window.Navigate(AppPage.Today);
            var dashboard = await services.Meetings.GetDayAsync(day);
            Require(dashboard.Meetings.Count == 1, "多个切片在首页成为多场会议");
            Require(dashboard.Highlights.Count == 2 && window.Today.Highlights.Children.Count == 1
                && ((System.Windows.Controls.StackPanel)window.Today.Highlights.Children[0]).Children.OfType<System.Windows.Controls.Button>().Count() == 1,
                "同一场会议的多条重点应共用一处来源入口");
            await IdleAsync(window);
            window.Activate(); await IdleAsync(window);
            var timelineGroup = (System.Windows.Controls.StackPanel)window.Today.Timeline.Children[0];
            var meetingButton = (System.Windows.Controls.Button)timelineGroup.Children[0];
            meetingButton.BringIntoView(); window.UpdateLayout();
            Require(meetingButton.Focus(), "会议入口无法通过WPF键盘焦点访问");
            var meetingFocusName = System.Windows.Automation.AutomationProperties.GetName(meetingButton);
            await window.Today.RefreshAsync(); await IdleAsync(window);
            timelineGroup = (System.Windows.Controls.StackPanel)window.Today.Timeline.Children[0];
            meetingButton = (System.Windows.Controls.Button)timelineGroup.Children[0];
            Require(System.Windows.Automation.AutomationProperties.GetName(meetingButton) == meetingFocusName && System.Windows.Input.Keyboard.FocusedElement == meetingButton,
                $"刷新未保留同一会议入口的焦点（窗口活跃：{window.IsActive}，当前：{System.Windows.Input.Keyboard.FocusedElement?.GetType().Name ?? "null"}）。");
            Require(meetingButton.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.Next)), "会议入口无法向后移动键盘焦点");
            Require(System.Windows.Input.Keyboard.FocusedElement != meetingButton, "前向导航没有离开当前会议入口。");
            Capture(window, directory, "today-completed");
            foreach (var size in new[] { (960, 640), (1050, 700), (1320, 880) })
            {
                window.WindowState = WindowState.Normal;
                window.Width = size.Item1; window.Height = size.Item2;
                await IdleAsync(window); Capture(window, directory, $"today-{size.Item1}x{size.Item2}");
                window.Today.DaySummaryPanel.BringIntoView();
                await IdleAsync(window);
                Require(window.Today.DaySummaryPanel.ActualWidth >= 360, "今日概览在当前布局中过窄");
                Capture(window, directory, $"today-summary-{size.Item1}x{size.Item2}");
                window.Today.DayScroll.ScrollToTop();
            }
            var todayDivider = window.Today.SummaryDivider;
            Require(todayDivider.IsVisible && todayDivider.Focusable
                && System.Windows.Automation.AutomationProperties.GetName(todayDivider) == "调整今日概览宽度",
                "宽屏今日概览没有可访问的分隔线");
            var defaultSummaryWidth = window.Today.DaySummaryPanel.ActualWidth;
            todayDivider.RaiseEvent(new System.Windows.Controls.Primitives.DragStartedEventArgs(0, 0)
                { RoutedEvent = System.Windows.Controls.Primitives.Thumb.DragStartedEvent });
            todayDivider.RaiseEvent(new System.Windows.Controls.Primitives.DragDeltaEventArgs(-96, 0)
                { RoutedEvent = System.Windows.Controls.Primitives.Thumb.DragDeltaEvent });
            todayDivider.RaiseEvent(new System.Windows.Controls.Primitives.DragCompletedEventArgs(-96, 0, false)
                { RoutedEvent = System.Windows.Controls.Primitives.Thumb.DragCompletedEvent });
            await IdleAsync(window);
            var resizedSummaryWidth = window.Today.DaySummaryPanel.ActualWidth;
            Require(resizedSummaryWidth > defaultSummaryWidth + 48 && window.Today.TimelineColumn.ActualWidth >= 280,
                "拖动分隔线没有加宽今日概览或压缩了时间线的可读宽度");
            window.Width = 960;
            await IdleAsync(window);
            Require(!todayDivider.IsVisible && System.Windows.Controls.Grid.GetRow(window.Today.DaySummaryPanel) == 1,
                "窄屏今日概览没有切换到上下布局");
            window.Width = 1320;
            await IdleAsync(window);
            Require(Math.Abs(window.Today.DaySummaryPanel.ActualWidth - resizedSummaryWidth) <= 2
                && File.Exists(Path.Combine(paths.DataRoot, "today-pane-ratio.txt")),
                "返回双栏后没有恢复今日概览的自定义宽度");
            checks.Add("今日概览分隔线支持拖动，窄屏自动堆叠，返回宽屏恢复并保留自定义宽度");
            await window.OpenMeetingAsync(recording.Id);
            await VerifyEmbeddedReaderAsync(window, directory, checks);
            Capture(window, directory, "minutes-completed");
            Require(window.Pages.SelectedIndex == (int)AppPage.Minutes, "点击会议未进入纪要页");
            var stableDocument = window.Minutes.MinutesReader.Document;
            await window.Minutes.RefreshAsync(); await IdleAsync(window);
            Require(ReferenceEquals(stableDocument, window.Minutes.MinutesReader.Document), "同一纪要版本刷新不应重建阅读文档。");
            checks.Add("同一版本刷新复用FlowDocument，避免后台更新重置阅读与选择");
            await window.OpenTranscriptAsync(recording.Id);
            Require(window.Pages.SelectedIndex == (int)AppPage.Transcript && window.Detail.Title.Text.Contains("多片合成会议"), "原文入口未打开正确会议");
            var clockRows = window.Detail.Sentences.Items.Cast<MeetingAudioAgent.App.ViewModels.UtteranceRow>().ToArray();
            Require(window.Detail.Title.Text.Contains("2026-11-17 09:30:00")
                && clockRows.Length == 2 && clockRows[1].Time.StartsWith("09:34:", StringComparison.Ordinal), "逐句时钟没有使用会议开始时间叠加跨片段偏移");
            checks.Add("原始转写按会议开始时间显示发言时钟，跨片段仍使用整条录音偏移");
            var artifact = complete.CurrentVersion!.Artifact;
            var data = ApprovedMinutesTemplate.ParseData(artifact.DataJson);
            Require(artifact.Html == ApprovedMinutesTemplate.RenderHtml(artifact.DataJson), "固定HTML母版不一致");
            Require(new[] { "结论与决定", "行动项", "讨论过程" }.All(artifact.PlainText.Contains), "正文栏目不完整");
            await File.WriteAllTextAsync(Path.Combine(directory, "canonical-minutes.html"), artifact.Html);
            await window.OpenMeetingAsync(recording.Id);
            await window.Minutes.ExportMinutesToAsync(Path.Combine(directory, "exported-minutes.html"), true);
            await window.Minutes.ExportMinutesToAsync(Path.Combine(directory, "exported-minutes.txt"), false);
            Require(await File.ReadAllTextAsync(Path.Combine(directory, "exported-minutes.html")) == artifact.Html
                && await File.ReadAllTextAsync(Path.Combine(directory, "exported-minutes.txt")) == artifact.PlainText, "界面导出改变了正文格式");
            checks.Add("手动重试只补失败步骤，已成功提取不重发、ASR仍为2次；今日1条会议及重点、960/1050/1320窗口、纪要与原文导航、固定HTML与四栏正文通过");

            Require(window.Today.FindName("Questions") is null && window.Today.FindName("DaySearch") is null
                && !artifact.PlainText.Contains("待确认事项", StringComparison.Ordinal),
                "今日概览或新纪要仍然暴露独立待确认入口");
            var sourceLineId = clockRows[^1].Model.Id.ToString("N");
            await window.OpenTranscriptAtAsync(recording.Id, sourceLineId);
            Require((window.Detail.Sentences.SelectedItem as MeetingAudioAgent.App.ViewModels.UtteranceRow)?.Model.Id.ToString("N") == sourceLineId,
                "可用原文标识没有定位到对应发言");
            checks.Add("今日概览与纪要没有独立待确认栏目或当天筛选入口；原文仍可按准确标识定位");
            await window.OpenMeetingAsync(recording.Id);
            const string editedLead = "用户保存的修订：方案仍需确认，尚未形成正式决策。";
            var minutes = window.Minutes;
            Require(minutes.ReadingPane.IsVisible && !minutes.Metadata.IsVisible && !minutes.History.IsVisible && !minutes.EditPanel.IsVisible,
                "阅读页默认暴露了会议信息、历史或编辑表单");
            minutes.MoreMinutes.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Require(minutes.MoreMinutes.ContextMenu.IsOpen && minutes.MoreMinutes.ContextMenu.Items.Contains(minutes.EditMinutes),
                "编辑入口未收进更多菜单");
            minutes.MoreMinutes.ContextMenu.IsOpen = false;
            minutes.HistoryMenu.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            Require(minutes.History.Visibility == Visibility.Visible && minutes.ReadingPane.IsVisible, "版本历史遮挡了用于预览的纪要正文");
            minutes.MetadataMenu.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            Require(minutes.Metadata.Visibility == Visibility.Visible && !minutes.ReadingPane.IsVisible && !minutes.History.IsVisible,
                "会议信息未进入独立的二级界面");
            minutes.EditMinutes.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            Require(minutes.EditPanel.Visibility == Visibility.Visible && !minutes.Metadata.IsVisible, "二级菜单未进入编辑状态");
            checks.Add("默认只显示本地纪要正文，更多菜单打开单独的会议信息、版本预览和编辑视图");
            minutes.SetEditedField("/lead", editedLead);
            window.Navigate(AppPage.Today); await window.OpenMeetingAsync(recording.Id);
            Require(window.Minutes.GetEditedField("/lead") == editedLead, "返回同一会议丢失未保存纪要草稿");
            await window.Minutes.SaveCurrentEditAsync();
            await services.Meetings.RetryDayAsync(day);
            await WaitDayAsync(services, day);
            var current = await services.Meetings.GetMeetingAsync(recording.Id);
            Require(current.CurrentVersion!.IsManualEdit, "人工修改状态丢失");
            Require(current.Meeting.ArchiveDirectory == archive && await File.ReadAllTextAsync(archivedHtml) == current.CurrentVersion.Artifact.Html
                && current.CurrentVersion.Artifact.PlainText.Contains(editedLead),
                "人工修订未写回原归档位置");
            var dayCallsBeforeRegeneration = generator.DayCalls;
            await services.Meetings.QueueMeetingAsync(recording.Id, force: true);
            var regenerated = await WaitAsync(services, recording.Id, d => d.CurrentVersion is { IsManualEdit: false } version && version.Id != current.CurrentVersion.Id);
            Require(regenerated.Meeting.CandidateVersionId is null && regenerated.Versions.Any(version => version.Id == current.CurrentVersion.Id
                && version.Artifact.PlainText.Contains("用户保存的修订")), "重新生成未自动采用，或人工修订未进入历史");
            Require(regenerated.Versions.Count >= 3, "没有保留原成功、人工修订及新生成版本");
            Require(asr.Calls == 2, "重新生成触发重新转写");
            Require(generator.DayCalls == dayCallsBeforeRegeneration,
                "重新生成自动发起了单独的当日重点请求");
            await services.Meetings.RetryDayAsync(day);
            await WaitDayAsync(services, day);
            var calls = generator.Calls; var days = generator.DayCalls;
            for (var i = 0; i < 3; i++)
            {
                await window.Today.SelectDayAsync(day.AddDays(-1)); await window.Today.SelectDayAsync(day);
                await services.Meetings.QueueMeetingAsync(recording.Id); await services.Meetings.GetMeetingAsync(recording.Id);
            }
            await Task.Delay(300);
            Require(generator.Calls == calls && generator.DayCalls == days, "读取日期/重复回调产生了重复整理");
            await window.OpenMeetingAsync(recording.Id); Capture(window, directory, "minutes-regenerated");
            checks.Add("本地人工修改持久化；显式重新生成自动采用并保留历史；日期切换、读取及相同自动队列键不重复生成");

            window.PrepareForExit(); window.Close(); window = null;
            await services.DisposeAsync(); services = null;
            services = new AppServices(paths, asr: asr, minutesGenerator: generator, followUpClock: followUpClock);
            window = new MainWindow(services, true); app.MainWindow = window; window.Show(); await window.InitializeAsync();
            await window.Today.SelectDayAsync(day);
            var restored = await services.Meetings.GetMeetingAsync(recording.Id);
            Require(restored.CurrentVersion!.Id == regenerated.CurrentVersion!.Id && restored.Meeting.CandidateVersionId is null
                && restored.Versions.Any(version => version.Id == current.CurrentVersion.Id), "重启丢失新纪要或人工修订历史");
            await Task.Delay(300);
            Require(generator.Calls == calls && generator.DayCalls == days && asr.Calls == 2, "重启读取触发重复付费处理");
            var cachedDayCalls = generator.DayCalls;
            await services.Meetings.UseMinutesVersionAsync(recording.Id, current.CurrentVersion.Id);
            Require((await services.Meetings.GetMeetingAsync(recording.Id)).CurrentVersion!.Artifact.PlainText.Contains(editedLead), "版本历史未恢复人工修订");
            await WaitDayAsync(services, day);
            await services.Meetings.UseMinutesVersionAsync(recording.Id, regenerated.CurrentVersion.Id);
            await WaitDayAsync(services, day);
            Require(generator.DayCalls == cachedDayCalls, "采用历史版本未复用对应的已保存当日重点");
            await window.OpenMeetingAsync(recording.Id);
            var metadataBefore = (await services.Meetings.GetMeetingAsync(recording.Id)).Meeting;
            window.Minutes.MeetingName.Text = "接口方案评审（名称已核对）";
            window.Minutes.SaveMetadata.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var metadataAfter = await WaitAsync(services, recording.Id, d => d.Meeting.Title == "接口方案评审（名称已核对）");
            Require(metadataAfter.Meeting.StartUtc == metadataBefore.StartUtc && metadataAfter.Meeting.EndUtc == metadataBefore.EndUtc,
                "仅改名保存损失了可靠会议时间精度");
            await services.Meetings.RetryDayAsync(day);
            await WaitDayAsync(services, day);
            await window.Today.RefreshAsync(); window.Navigate(AppPage.Today); Capture(window, directory, "today-restored");
            checks.Add("关闭重开保留新纪要及人工修订历史，未增加ASR和会议生成；历史版本切换复用当日缓存；只改名保留原时间秒数");
            await window.OpenMeetingAsync(recording.Id);
            Require(window.Minutes.CanonicalPlainText is not null, "排除回归要求有现成的纪要版本");
            await window.OpenTranscriptAsync(recording.Id);
            window.Detail.SpeakerExclusionChoice.SelectedIndex = 0;
            await window.Detail.ApplySpeakerExclusionAsync(true);
            await window.OpenMeetingAsync(recording.Id);
            Require(window.Minutes.CanonicalPlainText is null && window.Minutes.HistoryMenu.IsEnabled && window.Minutes.MinutesEmptyTitle.Text == "发言范围已更新",
                "修改发言范围后旧版纪要仍默认可见，或历史版本入口丢失");
            await window.OpenTranscriptAsync(recording.Id);
            Require(window.Detail.RestoreSpeakerButton.IsEnabled, "返回原始转写后没有保留已移除人物的选择");
            await window.Detail.ApplySpeakerExclusionAsync(false);
            await window.OpenMeetingAsync(recording.Id);
            Require(window.Minutes.CanonicalPlainText is not null && asr.Calls == 2, "恢复发言范围没有复用相同范围的历史纪要");
            checks.Add("排除发言使旧版纪要仅能从版本历史打开；恢复范围重新显示适用的纪要，无新增转写");
            await VerifyLongReadingAsync(window, directory, regenerated.CurrentVersion.Artifact.DataJson);
            checks.Add("受控长标题/长摘要/四列三行宽表、两项alpha行动与省略note的flow在960/1050/1320窗口实际渲染；完整文档仍可读取，布局夹具不写入会议或调用模型");
            var historicalDirectory = Path.Combine(directory, "historical-import");
            Directory.CreateDirectory(historicalDirectory);
            var historicAudio = Path.Combine(historicalDirectory, "已录完的历史录音.wav");
            WriteWave(historicAudio, 1);
            await File.WriteAllTextAsync(historicAudio + settings.CompletionMarkerSuffix,
                JsonSerializer.Serialize(SourceSnapshot.CaptureVersion(historicAudio, true)));
            await window.ImportFolderAsync(historicalDirectory);
            Require(window.AutomaticRun.IsChecked == true && !services.Engine.IsPaused && asr.Calls == 2
                && (await services.Engine.GetRecordingsAsync()).Any(item => item.Name == Path.GetFileName(historicAudio) && item.State == RecordingState.Ready),
                "自动运行期间导入历史录音暂停了队列或自动提交了历史录音");
            Require(window.SetAutomaticRun(false) && window.AutomaticRun.IsChecked == false
                && services.SettingsService.Load() is { AutoProcessNewRecordings: false, AutoGenerateMinutes: false },
                "关闭自动运行没有同步保存状态");
            checks.Add("自动运行开启时导入历史录音，历史录音显示为可手动开始，当前自动队列继续；关闭开关同步保存两阶段配置");

            var self = await services.Voice.CreatePersonAsync("测试用户");
            var commitmentLine = (await services.Engine.GetTranscriptAsync(recording.Id)).Utterances[0];
            var lineId = commitmentLine.Id.ToString("N");
            await services.Engine.AssignPersonAsync([commitmentLine.Id], self.Id, true);
            var dayCallsBeforeFollowUpRegeneration = generator.DayCalls;
            await services.Meetings.QueueMeetingAsync(recording.Id, force: true);
            await WaitAsync(services, recording.Id, d => d.CurrentVersion?.Artifact.Auxiliary.ActionEvidence?.Any(a =>
                a.LineIds.Contains(lineId) && a.OwnerIdentity == "person:" + self.Id.ToString("N")) == true);
            Require(generator.DayCalls == dayCallsBeforeFollowUpRegeneration,
                "跟进纪要重新生成不应自动发起当日重点请求");
            checks.AddRange(await AssistantViewSmokeChecks.RunAsync(window, services, recording.Id, lineId, self.Id));
            var accepted = (await services.FollowUps.GetCenterAsync()).Tasks.Single(task => task.Title == "输出接口清单");
            Require(accepted.State == MeetingAudioAgent.Core.Assistant.FollowUpTaskState.Open
                && accepted.DueUtc == new DateTimeOffset(2026, 11, 19, 17, 0, 0, TimeSpan.FromHours(8)),
                "后天的承诺没有按原会议日期保存为已认领的 11 月 19 日提醒");
            Require(await services.FollowUps.GetDueCountAsync() == 0, "跨天提醒在到期日前进入今日或逾期计数");
            followUpClock.Now = new DateTimeOffset(2026, 11, 19, 17, 5, 0, TimeSpan.FromHours(8));
            var badgeDeadline = DateTime.UtcNow.AddSeconds(5);
            while (window.AssistantBadge.Visibility != Visibility.Visible && DateTime.UtcNow < badgeDeadline)
            {
                await window.UpdateFollowUpRemindersAsync();
                await Task.Delay(30);
            }
            Require(window.AssistantBadge.Visibility == Visibility.Visible && window.AssistantBadge.Text == "1",
                "日期跨日后侧栏没有显示应跟进的提醒");
            checks.Add("会议 11 月 17 日说后天，认领后保存为 11 月 19 日 17:00；跨天到期后侧栏显示提醒，未发外部请求");
            window.Navigate(AppPage.Assistant);
            await IdleAsync(window);
            Capture(window, directory, "assistant-follow-up");
            await services.Meetings.RetryDayAsync(day);
            await WaitDayAsync(services, day);
            window.PrepareForExit(); window.Close(); window = null;
            await services.DisposeAsync(); services = null;
            await VerifyFollowUpsRestoreAsync(paths, asr, generator, followUpClock, accepted.Id);
            checks.Add("重开同一资料保留已认领承诺和逾期计数；离线预览副本可读，拒绝修改与桌面提醒");

            await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { success = true, utc = DateTimeOffset.UtcNow, directory, externalNetworkRequests = 0, asrCalls = asr.Calls, generator.Calls, generator.ExtractCalls, generator.DayCalls, checks }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { success = false, directory, externalNetworkRequests = 0, checks, error = ex.ToString() }, new JsonSerializerOptions { WriteIndented = true }));
            return 1;
        }
        finally
        {
            generator.Release.TrySetResult(); window?.PrepareForExit(); window?.Close();
            if (services is not null) await services.DisposeAsync();
            await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(directory)!, "latest-report.txt"), report);
        }
    }
    private static async Task<MeetingDetail> WaitAsync(AppServices services, Guid id, Func<MeetingDetail, bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline) { var detail = await services.Meetings.GetMeetingAsync(id); if (predicate(detail)) return detail; await Task.Delay(50); }
        var last = await services.Meetings.GetMeetingAsync(id); throw new InvalidOperationException("等待纪要超时：" + last.Status + " / " + last.Meeting.Error);
    }
    private static async Task WaitDayAsync(AppServices services, DateOnly day)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline) { var dashboard = await services.Meetings.GetDayAsync(day); if (dashboard.Highlights.Count > 0 && dashboard.Status == MinutesJobState.Completed && !dashboard.NeedsUpdate) return; await Task.Delay(50); }
        var last = await services.Meetings.GetDayAsync(day);
        throw new InvalidOperationException($"今日重点未保存或更新：{last.Status}，待更新 {last.IsUpdatePending}，过期 {last.NeedsUpdate}。{last.DayError}");
    }
    private static async Task VerifyFollowUpsRestoreAsync(AppPaths paths, FixtureAsr asr, FixtureGenerator generator,
        FollowUpSmokeClock clock, string taskId)
    {
        var asrCalls = asr.Calls;
        var textCalls = generator.Calls + generator.DayCalls;
        await using (var reopened = new AppServices(paths, asr: asr, minutesGenerator: generator, followUpClock: clock))
        {
            await reopened.Meetings.InitializeAsync();
            await reopened.Engine.InitializeAsync();
            var center = await reopened.FollowUps.GetCenterAsync();
            Require(center.Tasks.Count(task => task.Id == taskId && task.DueUtc is not null) == 1
                && await reopened.FollowUps.GetDueCountAsync() == 1, "重新启动后没有恢复到期跟进，或任务重复");
        }
        var snapshot = ReviewSession.Capture(paths);
        await using var review = new AppServices(snapshot, reviewOnly: true, followUpClock: clock);
        await review.Meetings.InitializeAsync();
        var reviewCenter = await review.FollowUps.GetCenterAsync();
        Require(reviewCenter.Tasks.Any(task => task.Id == taskId) && !review.SettingsService.HasApiKey && !review.SettingsService.HasTextApiKey
            && (await review.FollowUps.ClaimDueRemindersAsync()).Count == 0, "离线预览丢失跟进或尝试启动有外部影响的操作");
        var rejected = false;
        try { await review.FollowUps.SetDueAsync(taskId, null); }
        catch (InvalidOperationException) { rejected = true; }
        Require(rejected && asr.Calls == asrCalls && generator.Calls + generator.DayCalls == textCalls,
            "离线预览接受了跟进修改，或重开触发了新的转写或纪要任务");
    }
    private static async Task IdleAsync(MainWindow window) { await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); window.UpdateLayout(); }
    private static async Task VerifyEmbeddedReaderAsync(MainWindow window, string directory, List<string> checks)
    {
        try { _ = CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch (WebView2RuntimeNotFoundException)
        {
            Require(window.Minutes.MinutesReader.IsVisible, "未安装 WebView2 时仍应显示原生纪要");
            checks.Add("未安装 WebView2，原生纪要可读");
            return;
        }
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (window.Minutes.EmbeddedReader is null && window.Minutes.EmbeddedReaderFailure is null && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        var browser = window.Minutes.EmbeddedReader ?? throw new InvalidOperationException(
            $"本机有 WebView2，嵌入式纪要未完成加载。阅读区可见 {window.Minutes.ReadingPane.IsVisible}。{window.Minutes.EmbeddedReaderFailure}");
        var originalSize = (window.Width, window.Height);
        window.Width = 960; window.Height = 640;
        await IdleAsync(window);
        var report = JsonNode.Parse(await browser.ExecuteScriptAsync("""
            (() => {
              const sections = document.querySelectorAll('main > section');
              const width = document.documentElement.clientWidth;
              const selection = getSelection();
              selection.selectAllChildren(document.getElementById('title'));
              window.dispatchEvent(new WheelEvent('wheel', { deltaY: 100, cancelable: true }));
              return { sections: sections.length, title: selection.toString(), width, contentWidth: document.documentElement.scrollWidth, scroll: scrollY };
            })()
            """))!;
        var scroll = report["scroll"]!.GetValue<double>();
        var selection = report["title"]!.GetValue<string>();
        Require(report["sections"]!.GetValue<int>() == 4 && selection.Contains("接口方案评审")
            && report["contentWidth"]!.GetValue<int>() <= report["width"]!.GetValue<int>() + 1 && scroll >= 200,
            "嵌入式 HTML 正文、文本选择、页面宽度或滚动量不符合预期");
        await window.Minutes.RefreshAsync();
        await IdleAsync(window);
        Require(ReferenceEquals(window.Minutes.EmbeddedReader, browser)
            && JsonSerializer.Deserialize<string>(await browser.ExecuteScriptAsync("getSelection().toString()")) == selection
            && JsonSerializer.Deserialize<double>(await browser.ExecuteScriptAsync("window.scrollY")) == scroll,
            "同一版本刷新重置 HTML 文本选择或阅读位置");
        var localAddress = browser.Source;
        browser.Navigate("about:blank");
        await IdleAsync(window);
        Require(browser.Source == localAddress, "嵌入式阅读器允许跳转到其他地址");
        await browser.ExecuteScriptAsync("getSelection().removeAllRanges(); window.scrollTo(0, 0)");
        await using var screenshot = File.Create(Path.Combine(directory, "minutes-embedded-reader.png"));
        await browser.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, screenshot);
        (window.Width, window.Height) = originalSize;
        await IdleAsync(window);
        checks.Add($"WebView2 本地渲染四节纪要，单次滚轮位移 {scroll:0} 像素，常规刷新保留选择和阅读位置，阻止离开本地页面");
    }
    private static async Task VerifyLongReadingAsync(MainWindow window, string directory, string dataJson)
    {
        var data = ApprovedMinutesTemplate.ParseData(dataJson);
        var longTitle = string.Concat(Enumerable.Repeat("接口方案、条件与版本边界核对", 4));
        data["title"] = longTitle;
        data["lead"] = string.Concat(Enumerable.Repeat("这是用于实际布局检查的长摘要，核对中文换行和阅读滚动，不写入会议。", 16));
        var board = data["board"]!.AsObject(); board["tableTitle"] = "四列长内容布局夹具";
        board["columns"] = new JsonArray("版本与接口", "生效条件", "限制与风险", "待核实事项");
        board["rows"] = new JsonArray(Enumerable.Range(0, 3).Select(i => (JsonNode?)new JsonArray(Enumerable.Range(0, 4)
            .Select(j => (JsonNode?)JsonValue.Create($"行{i + 1}列{j + 1}：" + string.Concat(Enumerable.Repeat("QCM-8538 / SSR-098 / 100 ms，边界和版本需要保留。", 4)))).ToArray())).ToArray());
        data["actions"] = new JsonArray(new JsonObject { ["task"] = "核对方案条件。", ["owner"] = "", ["due"] = "" }, new JsonObject { ["task"] = "补充版本信息。", ["owner"] = "", ["due"] = "" });
        data["flow"] = new JsonObject { ["caption"] = "仅用于布局验收", ["steps"] = new JsonArray(
            new JsonObject { ["title"] = "输入", ["items"] = new JsonArray("核对来源。") },
            new JsonObject { ["title"] = "整理", ["items"] = new JsonArray("保留边界。") }) };
        window.Navigate(AppPage.Minutes); window.Minutes.MeetingTitle.Text = longTitle;
        window.Minutes.Metadata.Visibility = Visibility.Collapsed;
        window.Minutes.HtmlReaderHost.Visibility = Visibility.Hidden;
        window.Minutes.MinutesReader.Visibility = Visibility.Visible;
        foreach (var size in new[] { (960, 640), (1050, 700), (1320, 880) })
        {
            window.WindowState = WindowState.Normal;
            window.Width = size.Item1; window.Height = size.Item2;
            window.Minutes.MinutesReader.Document = MeetingAudioAgent.App.Presentation.MinutesDocumentRenderer.Render(data.ToJsonString());
            await IdleAsync(window);
            var document = window.Minutes.MinutesReader.Document;
            document.Blocks.FirstBlock?.BringIntoView(); await IdleAsync(window);
            var text = new System.Windows.Documents.TextRange(document.ContentStart, document.ContentEnd).Text;
            Require(text.Contains("a. 核对方案条件") && text.Contains("b. 补充版本信息") && text.Contains("金句时刻"), "长内容或alpha行动在原生正文中丢失");
            Require(document.Blocks.OfType<System.Windows.Documents.Table>().Single().RowGroups[0].Rows.Count == 4,
                "长表格行数或表头丢失");
            Require(window.Minutes.MinutesReader.ActualHeight >= 200 && window.Minutes.MinutesReader.ActualWidth > 600,
                "长标题后正文阅读区不足");
            var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120) { RoutedEvent = UIElement.PreviewMouseWheelEvent };
            window.Minutes.MinutesReader.RaiseEvent(wheel);
            Require(wheel.Handled, "原生纪要未处理阅读区的加速滚动");
            await IdleAsync(window);
            Capture(window, directory, $"minutes-long-{size.Item1}x{size.Item2}");
            document.Blocks.OfType<System.Windows.Documents.Table>().Single().BringIntoView();
            await IdleAsync(window); Capture(window, directory, $"minutes-table-{size.Item1}x{size.Item2}");
        }
    }
    private static void Require(bool success, string message) { if (!success) throw new InvalidOperationException(message); }
    private static void Capture(MainWindow window, string directory, string name)
    {
        window.UpdateLayout(); var content = (FrameworkElement)window.Content;
        Require(window.WindowState == WindowState.Normal && Math.Abs(window.ActualWidth - window.Width) < 2 && Math.Abs(window.ActualHeight - window.Height) < 2,
            $"截图实际窗口尺寸不匹配：{name} {window.ActualWidth}×{window.ActualHeight} / {window.WindowState}。");
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var file = File.Create(Path.Combine(directory, name + ".png")); encoder.Save(file);
    }
    private static void WriteWave(string path, int seconds)
    {
        var samples = 16000 * seconds; using var writer = new BinaryWriter(File.Create(path), Encoding.ASCII);
        writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + samples * 2); writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(samples * 2);
        for (var i = 0; i < samples; i++) writer.Write((short)(Math.Sin(2 * Math.PI * 220 * i / 16000) * 1500));
    }
    private sealed class FixtureAsr : IAsrClient
    {
        internal int Calls;
        public Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new AsrResponse(200, JsonSerializer.Serialize(new { output = new { sentences = new[]
            { new { text = request.Chunk.Index == 0 ? "我后天给你输出接口清单。先评估接口方案，目前没有决定实施。" : "负责人和期限尚未明确，需要继续确认。", speaker_id = "0", begin_time = 0, end_time = 1000 } } } })));
        }
    }
    private sealed class FixtureGenerator : IMinutesGenerator
    {
        public string TemplateVersion => ApprovedMinutesTemplate.Version;
        internal int Calls, ExtractCalls, DayCalls;
        internal bool FailBody = true;
        internal TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<MinutesArtifact> GenerateAsync(MeetingTranscript source, TextApiConfiguration configuration,
            IGenerationCheckpoint checkpoint, IProgress<string>? progress = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls); progress?.Report("提取测试原文（内存响应）");
            await checkpoint.GetOrRequestAsync("fixture-extract", "fixture-1", _ => { Interlocked.Increment(ref ExtractCalls); return Task.FromResult("saved"); }, ct);
            Entered.TrySetResult(); await Release.Task.WaitAsync(ct);
            await checkpoint.GetOrRequestAsync("fixture-body", "fixture-2", _ => FailBody
                ? Task.FromException<string>(new GenerationFailureException("合成的请求中断，无外部请求", uncertain: true)) : Task.FromResult("body"), ct);
            var data = JsonNode.Parse("""
                {"title":"接口方案评审","date":"","meta":"","board":{"title":"方案状态","summary":["接口方案仍待评估。"],"cardsTitle":"","cards":[],"tableTitle":"","columns":[],"rows":[]},"lead":"当前仅提出接口评估方向，尚未形成正式决策。","topics":[{"title":"接口方案","groups":[{"title":"当前状态","items":[{"label":"边界","text":"负责人和期限尚未明确。"}]}]}],"flow":null,"chapters":[],"decisions":[],"actions":[],"quotes":[]}
                """)!.ToJsonString();
            var first = source.Lines[0];
            var aux = new MeetingAuxiliary("接口方案评审", "方案仍待评估。", [new("I1", "接口方案尚未决定实施。", [first.Id])], [])
            {
                DecisionEvidence = [new("D1", "接口方案尚未决定实施。", [first.Id])],
                ActionEvidence = first.Identity == "Manual"
                    ? [new("输出接口清单", first.Speaker, null, null, null, "后天", null, "firm", "assigned", [first.Id])
                        { OwnerIdentity = first.SpeakerIdentity }]
                    : null
            };
            return ApprovedMinutesTemplate.Rebuild(data, source, aux);
        }
        public Task<DayDigest> GenerateDayAsync(DateOnly day, string timeZoneId, IReadOnlyList<DayMeetingInput> meetings,
            TextApiConfiguration configuration, IGenerationCheckpoint checkpoint, IProgress<string>? progress = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref DayCalls);
            var sources = meetings.Select(m => m.MeetingId).ToArray();
            return Task.FromResult(new DayDigest([
                new("D1", "接口方案仍待评估。", sources),
                new("D2", "负责人和期限需要确认。", sources)
            ]));
        }
    }
    private sealed class FollowUpSmokeClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }
}
