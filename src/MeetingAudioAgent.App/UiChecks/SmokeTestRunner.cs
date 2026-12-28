using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Voice;

namespace MeetingAudioAgent.App;

public static class SmokeTestRunner
{
    public static async Task<int> RunAsync(App app, bool requireBundledAudio = false, bool scanOnly = false)
    {
        var baseDirectory = Path.Combine(Path.GetTempPath(), "MeetingAudioAgent-Smoke");
        var directory = Path.Combine(baseDirectory, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        var reportPath = Path.Combine(directory, "smoke-report.json");
        var checks = new List<string>(); MainWindow? window = null; AppServices? services = null; var fake = new SmokeAsrClient();
        try
        {
            if (requireBundledAudio)
            {
                await BundledAudioSmoke.VerifyAsync(directory);
                checks.Add("全新配置无自定义组件路径：使用随附FFmpeg完成合成音频转换，源文件保持不变");
                using var bundledVoice = new LocalVoiceService(AppPaths.CreateDefault(Path.Combine(directory, "bundled-person-check")), new AppSettings());
                if (!(await bundledVoice.GetStatusAsync()).Available) throw new InvalidOperationException("全新配置没有找到随附人物模型。");
                checks.Add("全新配置无自定义模型路径：随附人物模型可用，无需下载或配置");
            }
            var input = Path.Combine(directory, "input"); Directory.CreateDirectory(input);
            var output = Path.Combine(directory, "exports"); Directory.CreateDirectory(output);
            var audioPath = Path.Combine(input, "合成测试音.wav"); WriteWave(audioPath);
            File.SetLastWriteTimeUtc(audioPath, DateTime.UtcNow.Date.AddDays(-3).AddHours(8));
            var settings = new AppSettings { InputDirectories = [input], OutputDirectory = output, AutoProcessNewRecordings = false, CompletionPolicy = CompletionPolicy.Strict, StableSeconds = 120, ScanIntervalSeconds = 3600, ApiBaseUrl = "https://smoke.invalid", ModelPath = Path.Combine(directory, "not-installed.onnx"),
                RecordingMinimumSeconds = 0, RecordingSpeechMinimumSeconds = 0 };
            var broadRoot = Path.GetPathRoot(input)!;
            var olderSettings = JsonSerializer.Deserialize<AppSettings>("{}")!;
            if (olderSettings.IsRecursiveInputDirectory(broadRoot) || !olderSettings.IsRecursiveInputDirectory(input))
                throw new InvalidOperationException("旧设置加载后，磁盘根目录必须默认只扫当前层，普通目录仍可递归。");
            olderSettings.InputDirectoryRecursion[broadRoot] = true;
            var optedIn = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(olderSettings))!;
            if (!optedIn.IsRecursiveInputDirectory(broadRoot))
                throw new InvalidOperationException("扫描磁盘根目录子目录的选择未保留。");
            optedIn.Recursive = false;
            if (optedIn.IsRecursiveInputDirectory(broadRoot))
                throw new InvalidOperationException("全局关闭扫描子目录后，仍启用了磁盘子目录扫描。");
            checks.Add("旧配置的磁盘根目录默认只扫当前层；明确递归选择持久化并受全局递归开关控制");
            var paths = AppPaths.CreateDefault(Path.Combine(directory, "data"));
            if (App.GetInstanceIdentity(paths.DataRoot) != App.GetInstanceIdentity(paths.DataRoot + Path.DirectorySeparatorChar) || App.NormalizeDataDirectory(Path.GetPathRoot(paths.DataRoot)!) != Path.GetPathRoot(paths.DataRoot)) throw new InvalidOperationException("目录末尾分隔符改变了实例标识或损坏了Windows根路径。");
            checks.Add("数据目录末尾分隔符不改变单实例标识，Windows根路径保留");
            var voice = new SmokeVoiceService(new LocalVoiceService(paths, settings));
            services = new AppServices(paths, settings, fake, voice); services.SettingsService.Save(settings);
            window = new MainWindow(services, true); app.MainWindow = window; window.Show();
            if (scanOnly)
            {
                window.SelectPage(0);
                await services.Engine.InitializeAsync(startScanner: false);
                await window.ScanLocalAsync();
                if (!window.ScanSummary.Text.Contains("上次手动扫描发现 1 个音频")
                    || (await services.Engine.GetRecordingsAsync()).Single().State != RecordingState.WaitingConfirmation
                    || fake.RequestCount != 0)
                    throw new InvalidOperationException("手动扫描没有回报结果，或未保留严格确认状态。");
                checks.Add("手动扫描报告发现数量，严格确认录音在确认前保持等待");
                await VerifyScanCancellationAsync(app, window, services, voice, directory, checks);
                await WriteSuccessAsync();
                return 0;
            }
            for (var page = 0; page < 4; page++) { window.SelectPage(page); await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); CaptureWindow(window, Path.Combine(directory, $"page-{page}.png")); }
            checks.Add("主窗口与录音、转写、人物、设置四个页面已加载");
            await UiSmokeChecks.VerifyEmptyAsync(app, window, directory, checks);
            await services.Engine.InitializeAsync(); await window.ViewModel.RefreshAsync(); await window.RefreshModelAsync();
            var beforeCollapsedSave = JsonSerializer.Serialize(settings);
            window.Settings.SaveValues();
            if (JsonSerializer.Serialize(settings) != beforeCollapsedSave) throw new InvalidOperationException("高级设置折叠保存时改变了已有配置值。");
            if (services.SettingsService.HasApiKey) throw new InvalidOperationException("冒烟不得保存个人密钥。");
            checks.Add("独立临时目录设置已保存，折叠高级设置保留全部配置，未加载或保存真实密钥");
            var savedAddress = window.Settings.ApiBaseUrl.Text;
            window.Settings.ApiBaseUrl.Text = "http://invalid.example";
            await window.Settings.SaveCurrentAsync();
            if (window.Settings.ApiError.Visibility != Visibility.Visible || !window.Settings.HasUnsavedChanges || settings.ApiBaseUrl != savedAddress)
                throw new InvalidOperationException("无效设置没有保留草稿/就近错误，或意外改写配置。");
            window.Settings.ApiBaseUrl.Text = savedAddress; await window.Settings.SaveCurrentAsync();
            if (window.Settings.ApiError.Visibility != Visibility.Collapsed || window.Settings.HasUnsavedChanges)
                throw new InvalidOperationException("修正保存后仍残留错误或未保存状态。");
            checks.Add("设置无效地址显示就近错误并保留草稿，修正后保存清除错误与脏状态，无外部连接请求");
            var savedConcurrency = settings.TextConcurrency;
            window.Settings.TextConcurrency.Text = "3";
            await window.Settings.SaveCurrentAsync();
            if (settings.TextConcurrency != 3 || services.SettingsService.Load().TextConcurrency != 3 || window.Settings.CancelSettings.IsEnabled)
                throw new InvalidOperationException("文字整理的同时处理数量未保存到本机设置。");
            window.Settings.TextConcurrency.Text = (AppSettings.MaxTextConcurrency + 1).ToString();
            await window.Settings.SaveCurrentAsync();
            if (settings.TextConcurrency != 3 || !window.Settings.CancelSettings.IsEnabled)
                throw new InvalidOperationException("不在范围内的文字并发数影响了已保存的设置。");
            var savedForm = await File.ReadAllTextAsync(paths.SettingsPath);
            window.Settings.TextConcurrency.Text = "4";
            window.Settings.TextApiBaseUrl.Text = "https://text.smoke.invalid/v1";
            window.Settings.TextApiModel.Text = "fixture-model";
            window.Settings.TextApiKey.Password = "invalid key with spaces";
            await window.Settings.SaveCurrentAsync();
            if (!window.Settings.TextApiError.Text.Contains("密钥") || settings.TextConcurrency != 3
                || await File.ReadAllTextAsync(paths.SettingsPath) != savedForm)
                throw new InvalidOperationException("无效纪要密钥导致设置部分保存，或没有显示密钥错误。");
            window.Settings.CancelSettings.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (window.Settings.TextConcurrency.Text != "3" || window.Settings.TextApiKey.Password.Length != 0 || window.Settings.HasUnsavedChanges
                || window.Settings.CancelSettings.IsEnabled || window.Settings.TextApiError.Visibility != Visibility.Collapsed
                || await File.ReadAllTextAsync(paths.SettingsPath) != savedForm
                || services.SettingsService.HasTextApiKey)
                throw new InvalidOperationException("取消修改未恢复表单，或改动了磁盘设置/密钥。");
            window.Settings.TextConcurrency.Text = savedConcurrency.ToString();
            await window.Settings.SaveCurrentAsync();
            checks.Add("文字整理并发可保存，超范围草稿可取消，已保存设置完整保留");
            var settingsEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var settingsRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Settings.Connect(window.ViewModel, services, window.RunAsync, async () => { settingsEntered.TrySetResult(); await settingsRelease.Task; });
            var savingSettings = window.Settings.SaveCurrentAsync(); await settingsEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            window.Settings.Workspace.Text = "保存等待期间的新设置草稿"; settingsRelease.TrySetResult(); await savingSettings;
            if (!window.Settings.HasUnsavedChanges || !window.Settings.Notice.Text.Contains("尚未保存"))
                throw new InvalidOperationException("设置保存期间的新输入被误报为已保存。");
            window.Settings.Connect(window.ViewModel, services, window.RunAsync, window.RefreshModelAsync);
            checks.Add("受控延迟设置保存：完成期间新增输入保持未保存状态和准确提示");
            var voiceStatus = await services.Voice.GetStatusAsync(); if (voiceStatus.Available) throw new InvalidOperationException("缺模型场景未保持未知。");
            checks.Add("缺模型明确不可用，转写仍可继续");
            await window.ScanLocalAsync();
            var recordings = await services.Engine.GetRecordingsAsync();
            var recording = recordings.Single();
            if (fake.RequestCount != 0) throw new InvalidOperationException("扫描意外发送了请求。");
            var scanReceipt = window.ScanSummary.Text;
            if (recording.State != RecordingState.WaitingConfirmation || window.ViewModel.Recordings.Any(MainWindow.CanStartRow) ||
                !scanReceipt.Contains("上次手动扫描发现 1 个音频") || scanReceipt.Contains("等待") || scanReceipt.Contains("可开始"))
                throw new InvalidOperationException("手动扫描结果与录音库的实时状态未清晰区分。");
            await services.Engine.ConfirmCompletedAsync(recording.Id);
            await window.ViewModel.RefreshAsync();
            if (window.ScanSummary.Text != scanReceipt || !window.ViewModel.Recordings.Any(row => row.Id == recording.Id && MainWindow.CanStartRow(row)))
                throw new InvalidOperationException("录音确认后录音库未更新可转写状态，或覆盖了最近的扫描结果。");
            checks.Add("录音确认完成后可以开始转写，最近手动扫描结果保持原记录");
            window.RecordingSearch.Text = "folder-import-no-matching-name"; window.RecordingFilter.SelectedIndex = 3;
            await window.ImportFolderAsync(input);
            await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            if (window.RecordingSearch.Text.Length != 0 || window.RecordingFilter.SelectedIndex != 0 ||
                window.Recordings.Items.Count != 1 || (window.Recordings.SelectedItem as RecordingRow)?.Id != recording.Id ||
                !window.StartButton.IsEnabled || services.Engine.IsPaused || fake.RequestCount != 0 ||
                !window.ScanSummary.Text.Contains("已有录音 1 条") || !window.ScanSummary.Text.Contains("可开始 1 条"))
                throw new InvalidOperationException("已有可开始录音导入后仍被筛选隐藏，或队列/导入计数不正确。");
            CaptureWindow(window, Path.Combine(directory, "folder-import-ready.png"));
            checks.Add("真实WPF目录导入：未匹配搜索和已完成筛选被清除，已有可开始录音显示并选中；可开始按钮启用，队列状态未变，未发ASR请求");
            await services.Engine.EnqueueAsync([recording.Id]);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
            while (DateTimeOffset.UtcNow < deadline)
            {
                recording = (await services.Engine.GetRecordingsAsync()).Single();
                if (recording.State is RecordingState.Completed or RecordingState.Partial or RecordingState.Failed or RecordingState.Uncertain) break;
                await Task.Delay(100);
            }
            if (recording.State != RecordingState.Completed) throw new InvalidOperationException("合成音频转写未完成：" + recording.State + " / " + recording.Error);
            if (fake.RequestCount != 1) throw new InvalidOperationException("合成音频请求数异常。");
            checks.Add("首次扫描未自动发送，显式选中后完成一次内存转写");
            await window.ViewModel.RefreshAsync(); await window.Detail.LoadAsync(recording.Id); window.SelectPage(1);
            var transcript = await services.Engine.GetTranscriptAsync(recording.Id);
            if (transcript.Utterances.Count != 2 || transcript.Utterances.Any(x => x.PersonId.HasValue)) throw new InvalidOperationException("缺模型应保留两句文字及未知人物。");
            var sentence = transcript.Utterances[0];
            window.Detail.SelectUtterance(sentence.Id); window.Detail.EditedText = "这是一句本机修订后的冒烟测试文字。"; await window.Detail.SaveEditorAsync();
            var otherAudioPath = Path.Combine(input, "第二条合成测试音.wav");
            WriteWave(otherAudioPath, 440);
            File.SetLastWriteTimeUtc(otherAudioPath, DateTime.UtcNow.Date.AddDays(-2).AddHours(8));
            await services.Engine.ScanAsync();
            var otherRecording = (await services.Engine.GetRecordingsAsync()).Single(x => x.Id != recording.Id);
            await services.Engine.ConfirmCompletedAsync(otherRecording.Id); await services.Engine.EnqueueAsync([otherRecording.Id]);
            deadline = DateTimeOffset.UtcNow.AddSeconds(30);
            while (DateTimeOffset.UtcNow < deadline)
            {
                otherRecording = (await services.Engine.GetRecordingsAsync()).Single(x => x.Id == otherRecording.Id);
                if (otherRecording.State is RecordingState.Completed or RecordingState.Partial or RecordingState.Failed or RecordingState.Uncertain) break;
                await Task.Delay(100);
            }
            if (otherRecording.State != RecordingState.Completed || fake.RequestCount != 2) throw new InvalidOperationException("第二条合成录音未完成内存转写。");
            await VerifyRepeatedFolderImportAsync(app, window, services, fake, voice, input, directory, checks);
            var otherSentence = (await services.Engine.GetTranscriptAsync(otherRecording.Id)).Utterances[0];
            await window.Detail.LoadAsync(recording.Id); window.Detail.SelectUtterance(sentence.Id);
            window.Detail.EditedText = "A句跨切换的未保存草稿";
            if (window.Detail.SaveAllTextButton.Visibility != Visibility.Visible || !window.Detail.SaveAllTextButton.IsEnabled)
                throw new InvalidOperationException("仅一条草稿时也必须提供保存全部入口。");
            window.Detail.SelectUtterance(transcript.Utterances[1].Id); window.Detail.EditedText = "B句跨刷新的未保存草稿";
            await window.Detail.LoadAsync(recording.Id);
            if ((window.Detail.Sentences.SelectedItem as UtteranceRow)?.Model.Id != transcript.Utterances[1].Id || window.Detail.EditedText != "B句跨刷新的未保存草稿")
                throw new InvalidOperationException("刷新未保留当前句与草稿。");
            window.Detail.SelectUtterance(sentence.Id);
            if (window.Detail.EditedText != "A句跨切换的未保存草稿") throw new InvalidOperationException("切句丢失A草稿。");
            await window.Detail.LoadAsync(otherRecording.Id); await window.Detail.LoadAsync(recording.Id);
            if (window.Detail.EditedText != "A句跨切换的未保存草稿" || !window.Detail.HasUnsavedTextEdits)
                throw new InvalidOperationException("切换录音丢失草稿或未保存状态。");
            if ((await services.Engine.GetTranscriptAsync(recording.Id)).Utterances[0].DisplayText == "A句跨切换的未保存草稿")
                throw new InvalidOperationException("导航不应偷偷保存草稿。");
            await window.Detail.SaveAllTextAsync();
            if (window.Detail.HasUnsavedTextEdits || (await services.Engine.GetTranscriptAsync(recording.Id)).Utterances[1].DisplayText != "B句跨刷新的未保存草稿")
                throw new InvalidOperationException("保存全部修订未持久化或未清除脏状态。");
            checks.Add("转写A/B切句、手动刷新、跨录音返回均保留未保存草稿和选中项；导航不自动写入，保存全部后持久化并清除脏状态");
            async Task VerifyPendingSaveAsync(string scenario, Guid expectedRecording, Guid expectedSentence, string expectedDraft, Func<Task> editWhileSaving)
            {
                await window.Detail.LoadAsync(recording.Id); window.Detail.SelectUtterance(sentence.Id);
                var submitted = "保存起点A：" + scenario; window.Detail.EditedText = submitted;
                var read = voice.DelayNextPersonsRead(); var saving = window.Detail.SaveEditorAsync();
                try { await read.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); if (saving.IsCompleted) throw new InvalidOperationException("延迟保存未进入等待。"); await editWhileSaving(); }
                finally { read.Release.TrySetResult(); }
                await saving.WaitAsync(TimeSpan.FromSeconds(5)); await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                var selected = (window.Detail.Sentences.SelectedItem as UtteranceRow)?.Model;
                if (selected?.RecordingId != expectedRecording || selected.Id != expectedSentence || window.Detail.EditedText != expectedDraft || window.Detail.ScopeChoice.SelectedIndex != 0 || window.Detail.LockIdentity.IsChecked != false) throw new InvalidOperationException("保存完成覆盖了期间的新草稿、选择或人物归属选项。" + scenario);
                if ((await services.Engine.GetTranscriptAsync(recording.Id)).Utterances.First(x => x.Id == sentence.Id).EditedText != submitted) throw new InvalidOperationException("保存起点A的文字未正确持久化：" + scenario);
            }
            await VerifyPendingSaveAsync("A继续输入", recording.Id, sentence.Id, "A保存期间追加的草稿", () => { window.Detail.EditedText = "A保存期间追加的草稿"; window.Detail.ScopeChoice.SelectedIndex = 0; window.Detail.LockIdentity.IsChecked = false; return Task.CompletedTask; });
            await VerifyPendingSaveAsync("切换B句", recording.Id, transcript.Utterances[1].Id, "B句未保存的新草稿", () => { window.Detail.SelectUtterance(transcript.Utterances[1].Id); window.Detail.EditedText = "B句未保存的新草稿"; window.Detail.ScopeChoice.SelectedIndex = 0; window.Detail.LockIdentity.IsChecked = false; return Task.CompletedTask; });
            await VerifyPendingSaveAsync("切换录音", otherRecording.Id, otherSentence.Id, "另一录音未保存的新草稿", async () => { await window.Detail.LoadAsync(otherRecording.Id); window.Detail.SelectUtterance(otherSentence.Id); window.Detail.EditedText = "另一录音未保存的新草稿"; window.Detail.ScopeChoice.SelectedIndex = 0; window.Detail.LockIdentity.IsChecked = false; });
            checks.Add("受控延迟保存期间继续编辑或切换，保留当前草稿、选中项和人物归属选项");
            foreach (var editAgain in new[] { false, true })
            {
                await window.Detail.LoadAsync(recording.Id); window.Detail.SelectUtterance(sentence.Id);
                window.Detail.EditedText = "准备恢复原文的旧修订"; await window.Detail.SaveEditorAsync();
                var restoreRead = voice.DelayNextPersonsRead(); var restoring = window.Detail.RestoreOriginalAsync();
                try
                {
                    await restoreRead.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    if (restoring.IsCompleted) throw new InvalidOperationException("恢复原文未进入受控等待。");
                    window.Detail.SelectUtterance(transcript.Utterances[1].Id);
                    if (editAgain) { window.Detail.SelectUtterance(sentence.Id); window.Detail.EditedText = "恢复期间继续输入的新草稿"; }
                }
                finally { restoreRead.Release.TrySetResult(); }
                await restoring.WaitAsync(TimeSpan.FromSeconds(5)); window.Detail.SelectUtterance(sentence.Id);
                var expected = editAgain ? "恢复期间继续输入的新草稿" : sentence.OriginalText;
                if (window.Detail.EditedText != expected) throw new InvalidOperationException("恢复原文后离开/新输入的草稿缓存不正确。");
                if ((await services.Engine.GetTranscriptAsync(recording.Id)).Utterances[0].EditedText is not null)
                    throw new InvalidOperationException("恢复原文没有正确持久化。");
            }
            checks.Add("受控延迟恢复原文：切句返回显示原文，等待期间再次输入的新草稿保持未保存，不被旧缓存覆盖");
            async Task VerifyPendingRematchAsync(string scenario, Guid expectedRecording, Guid expectedSentence, string expectedDraft, Func<Task> editWhileMatching)
            {
                await window.Detail.LoadAsync(recording.Id); window.Detail.SelectUtterance(sentence.Id);
                var match = voice.DelayNextMatch(); var matching = window.Detail.RematchCurrentAsync();
                try { await match.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); if (matching.IsCompleted) throw new InvalidOperationException("重匹配未进入受控等待。"); await editWhileMatching(); }
                finally { match.Release.TrySetResult(); }
                await matching.WaitAsync(TimeSpan.FromSeconds(5)); await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                var selected = (window.Detail.Sentences.SelectedItem as UtteranceRow)?.Model;
                if (selected?.RecordingId != expectedRecording || selected.Id != expectedSentence || window.Detail.EditedText != expectedDraft || window.Detail.ScopeChoice.SelectedIndex != 0 || window.Detail.LockIdentity.IsChecked != false) throw new InvalidOperationException("重匹配完成覆盖了新草稿、选择或人物归属选项。" + scenario);
            }
            await VerifyPendingRematchAsync("切换B句", recording.Id, transcript.Utterances[1].Id, "重匹配期间B句的新草稿", () => { window.Detail.SelectUtterance(transcript.Utterances[1].Id); window.Detail.EditedText = "重匹配期间B句的新草稿"; window.Detail.ScopeChoice.SelectedIndex = 0; window.Detail.LockIdentity.IsChecked = false; return Task.CompletedTask; });
            await VerifyPendingRematchAsync("切换录音", otherRecording.Id, otherSentence.Id, "重匹配期间另一录音的新草稿", async () => { await window.Detail.LoadAsync(otherRecording.Id); window.Detail.SelectUtterance(otherSentence.Id); window.Detail.EditedText = "重匹配期间另一录音的新草稿"; window.Detail.ScopeChoice.SelectedIndex = 0; window.Detail.LockIdentity.IsChecked = false; });
            checks.Add("受控延迟重匹配期间切句或切换录音，保留当前草稿、选中项和人物归属选项");
            await window.Detail.LoadAsync(recording.Id); window.Detail.SelectUtterance(sentence.Id); window.Detail.EditedText = "这是一句本机修订后的冒烟测试文字。"; await window.Detail.SaveEditorAsync();
            var person = await services.Voice.CreatePersonAsync("冒烟测试人物");
            await services.Engine.AssignPersonAsync([sentence.Id], person.Id, true);
            await services.Voice.RenamePersonAsync(person.Id, "已改名的测试人物");
            await services.Engine.RefreshExportsAsync();
            await services.Engine.RematchAsync(recording.Id);
            transcript = await services.Engine.GetTranscriptAsync(recording.Id);
            var updated = transcript.Utterances.First(x => x.Id == sentence.Id);
            if (updated.EditedText != "这是一句本机修订后的冒烟测试文字。" || !updated.IsLocked || updated.ManualPersonId != person.Id) throw new InvalidOperationException("本机编辑或锁定人物判断未保留。");
            await window.ViewModel.RefreshAsync(); await window.Detail.LoadAsync(recording.Id); await window.Persons.ReloadAsync();
            var mergeTarget = await services.Voice.CreatePersonAsync("合并目标测试人物");
            await window.ViewModel.RefreshAsync(); window.SelectPage(2); window.Persons.SelectPerson(person.Id);
            await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var originalPersonName = window.Persons.NameDraft;
            window.Persons.NameDraft = "通过界面新建的独立人物";
            await window.Persons.CreatePersonAsync();
            window.Persons.SelectPerson(person.Id);
            if (window.Persons.NameDraft != originalPersonName || window.Persons.HasUnsavedNameChanges || !window.ViewModel.Persons.Any(x => x.Name == "通过界面新建的独立人物"))
                throw new InvalidOperationException("新建人物将提交文字残留为原人物的改名草稿。");
            window.Persons.NameDraft = "创建等待中的人物";
            var createRead = voice.DelayNextPersonsRead(); var creating = window.Persons.CreatePersonAsync();
            try
            {
                await createRead.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                window.Persons.NameDraft = "创建期间继续编辑原人物";
            }
            finally { createRead.Release.TrySetResult(); }
            await creating.WaitAsync(TimeSpan.FromSeconds(5));
            if (window.Persons.NameDraft != "创建期间继续编辑原人物" || !window.Persons.HasUnsavedNameChanges)
                throw new InvalidOperationException("新建人物等待期间的新输入被覆盖。");
            window.Persons.NameDraft = originalPersonName;
            checks.Add("人物新建消耗原提交姓名草稿，返回原人物不会误改名；受控延迟创建期间新增输入保持未保存");
            const string nameDraft = "后台刷新后仍可保存的人名";
            window.Persons.NameDraft = nameDraft; window.Persons.MergeTargetId = mergeTarget.Id;
            window.Detail.SelectUtterance(sentence.Id); window.Detail.EditedText = "尚未保存的正文草稿"; window.Settings.Workspace.Text = "尚未保存的设置草稿";
            var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler refreshedHandler = (_, _) => refreshed.TrySetResult(); window.ViewModel.Refreshed += refreshedHandler;
            try { await Task.Run(services.Engine.Pause); await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5)); await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); }
            finally { window.ViewModel.Refreshed -= refreshedHandler; services.Engine.Resume(); }
            if (window.Persons.NameDraft != nameDraft || window.Persons.MergeTargetId != mergeTarget.Id) throw new InvalidOperationException("后台刷新覆盖了未保存的人名草稿或合并目标。");
            if (window.Detail.EditedText != "尚未保存的正文草稿" || window.Settings.Workspace.Text != "尚未保存的设置草稿") throw new InvalidOperationException("后台刷新覆盖了正文或设置草稿。");
            await window.Persons.SaveNameAsync();
            if ((await services.Voice.GetPersonsAsync()).First(x => x.Id == person.Id).Name != nameDraft || window.Persons.NameDraft != nameDraft) throw new InvalidOperationException("后台刷新后姓名未正确保存。");
            window.Detail.EditedText = updated.EditedText!; window.Settings.Workspace.Text = services.Settings.Workspace;
            checks.Add("后台状态刷新保留未保存姓名、合并目标、正文与设置草稿，随后姓名保存成功");
            window.SelectPage(1); window.Detail.SelectUtterance(sentence.Id); await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); CaptureWindow(window, Path.Combine(directory, "transcript-edited.png"));
            checks.Add("正文修订、人工人物归属、改名和锁定后的本地重新匹配已保存");
            foreach (var format in Enum.GetValues<ExportFormat>())
            {
                var path = Path.Combine(output, "测试导出." + format.ToString().ToLowerInvariant());
                var result = await window.Detail.ExportToAsync(format, path);
                if (!File.Exists(result.Path) || new FileInfo(result.Path).Length == 0) throw new InvalidOperationException("导出为空：" + format);
            }
            if (fake.RequestCount != 2) throw new InvalidOperationException("本机编辑导出导致了额外云端请求。");
            checks.Add("TXT、Markdown、SRT、JSON均有内容；本地操作未增加转写请求");
            services.Engine.Pause(); if (!services.Engine.IsPaused) throw new InvalidOperationException("暂停未生效。"); services.Engine.Resume();
            checks.Add("暂停与恢复队列可用");
            await UiSmokeChecks.VerifyPopulatedAsync(app, window, directory, checks);
            window.SelectPage(3);
            var usageWindow = new Views.ApiUsageWindow(services.Usage);
            await usageWindow.RefreshAsync();
            if (!window.Settings.OpenUsage.IsEnabled || usageWindow.UsageTable.Items.Count < 6
                || usageWindow.HistoryTable.Items.Count != fake.RequestCount || services.Usage.GetReport().Speech.Responses != fake.RequestCount)
                throw new InvalidOperationException("接口用量二级页未展示累计用量与转写请求明细。");
            usageWindow.UsageTabs.SelectedIndex = 1;
            usageWindow.HistoryTable.SelectedIndex = 0;
            var usageHeaders = usageWindow.HistoryTable.Columns.Select(column => column.Header?.ToString()).ToArray();
            if (!new[] { "模型", "输入 Token", "输出 Token", "缓存命中" }.All(header => usageHeaders.Contains(header))
                || usageWindow.RequestDetails.Visibility != Visibility.Visible || !usageWindow.RequestInfo.Text.Contains("HTTP 200")
                || !usageWindow.RequestInfo.Text.Contains(settings.Model) || !usageWindow.RequestTokens.Text.Contains("缓存命中 5"))
                throw new InvalidOperationException("选中请求后未显示该笔请求的状态与用量。");
            usageWindow.Close();
            checks.Add("设置的二级用量页显示按用途汇总，逐笔列出模型、输入、输出和缓存命中");
            if (requireBundledAudio)
            {
                await CaptureFreshSetupAsync(directory, fake);
                if (fake.RequestCount != 2) throw new InvalidOperationException("全新用户设置检查意外增加了转写请求。");
                checks.Add("全新配置打开今日页，音频和人物模型就绪，两项自动处理沿用默认值，无密钥时等待配置且没有提交请求");
            }
            await TranscriptEditingSmokeChecks.VerifyAsync(window, services, directory, checks);
            await WriteSuccessAsync();
            return 0;
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new { success = false, utc = DateTimeOffset.UtcNow, dataDirectory = directory, asrRequests = fake.RequestCount, checks, error = ex.ToString() }, new JsonSerializerOptions { WriteIndented = true }));
            return 1;
        }
        finally
        {
            window?.PrepareForExit(); window?.Close();
            if (services is not null) await services.DisposeAsync();
            await File.WriteAllTextAsync(Path.Combine(baseDirectory, "latest-report.txt"), reportPath);
            Console.WriteLine("Smoke report: " + reportPath);
        }

        Task WriteSuccessAsync() => File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new
        {
            success = true, utc = DateTimeOffset.UtcNow, dataDirectory = directory, asrRequests = fake.RequestCount, externalNetworkRequests = 0, checks
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task VerifyScanCancellationAsync(App app, MainWindow window, AppServices services, SmokeVoiceService voice,
        string directory, List<string> checks)
    {
        var canceledDirectory = Path.Combine(directory, "canceled-folder-import");
        Directory.CreateDirectory(canceledDirectory);
        await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var canceledRead = voice.DelayNextPersonsRead();
        var canceledImport = window.ImportFolderAsync(canceledDirectory);
        try
        {
            await canceledRead.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (canceledImport.IsCompleted || window.ScanActivityBar.Visibility != Visibility.Visible ||
                !window.CancelScanButton.IsEnabled || window.ScanButton.IsEnabled || window.ImportFolder.IsEnabled)
                throw new InvalidOperationException("扫描进行时缺少反馈或未禁止重复扫描。");
            await window.ScanLocalAsync().WaitAsync(TimeSpan.FromSeconds(1));
            window.CancelScanButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await canceledImport.WaitAsync(TimeSpan.FromSeconds(5));
            if (window.ScanActivityBar.Visibility != Visibility.Collapsed || !window.ScanButton.IsEnabled ||
                !window.ImportFolder.IsEnabled || !window.Status.Text.Contains("已取消导入") ||
                services.Settings.InputDirectories.Contains(canceledDirectory) ||
                services.SettingsService.Load().InputDirectories.Contains(canceledDirectory))
                throw new InvalidOperationException("取消导入后未复位操作，或错误保存了已取消的文件夹。");
        }
        finally { canceledRead.Release.TrySetResult(); }
        checks.Add("导入进行时显示进度并阻止重复扫描，取消后恢复按钮且不保存已取消的目录");
    }
    private static async Task VerifyRepeatedFolderImportAsync(App app, MainWindow window, AppServices services, SmokeAsrClient fake, SmokeVoiceService voice,
        string input, string directory, List<string> checks)
    {
        var before = (await services.Engine.GetRecordingsAsync()).ToArray();
        if (before.Length != 2 || before.Any(x => x.State != RecordingState.Completed))
            throw new InvalidOperationException("重复导入检查应复用两条已完成的合成录音。");
        var beforeIds = before.Select(x => x.Id).Order().ToArray();
        var results = new Dictionary<Guid, string>();
        foreach (var recording in before) results[recording.Id] = JsonSerializer.Serialize(await services.Engine.GetTranscriptAsync(recording.Id));
        var requests = fake.RequestCount;
        var wasPaused = services.Engine.IsPaused;
        var savedAuto = services.Settings.AutoProcessNewRecordings;
        var savedWorkspace = services.Settings.Workspace;
        var savedMinutesAuto = services.Settings.AutoGenerateMinutes;
        var savedDirectories = services.Settings.InputDirectories.ToList();
        var savedPolicy = services.Settings.CompletionPolicy;
        var savedStableSeconds = services.Settings.StableSeconds;
        var draftAuto = window.Settings.AutoProcess.IsChecked;
        var draftWorkspace = window.Settings.Workspace.Text;
        var draftDirectories = window.Settings.InputDirectories.Text;
        var settingsBeforeInvalid = JsonSerializer.Serialize(services.Settings);
        try
        {
            try
            {
                await window.ImportFolderAsync(Path.Combine(directory, "nonexistent-import-folder"));
                throw new InvalidOperationException("不存在的导入目录应明确报错。");
            }
            catch (DirectoryNotFoundException ex) when (ex.Message.Contains("录音文件夹不存在")) { }
            if (JsonSerializer.Serialize(services.Settings) != settingsBeforeInvalid || services.Engine.IsPaused != wasPaused || fake.RequestCount != requests)
                throw new InvalidOperationException("无效导入目录改变了配置、队列或请求数量。");

            await VerifyScanCancellationAsync(app, window, services, voice, directory, checks);

            foreach (var automatic in new[] { true, false })
            {
                services.Settings.AutoProcessNewRecordings = automatic; services.SettingsService.Save(services.Settings);
                window.Settings.Workspace.Text = "目录导入期间保留的设置草稿";
                window.Settings.InputDirectories.Text = input + Environment.NewLine + Path.Combine(directory, "unsaved-directory-draft");
                window.Settings.AutoProcess.IsChecked = !automatic;
                window.RecordingSearch.Text = "repeat-import-no-matching-name"; window.RecordingFilter.SelectedIndex = 2;
                if (window.Recordings.Items.Count != 0) throw new InvalidOperationException("导入前的无结果筛选没有生效。");
                window.Navigate(AppPage.Settings);
                await window.ImportFolderAsync(input);
                await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

                var visible = window.Recordings.Items.Cast<RecordingRow>().Select(x => x.Id).Order().ToArray();
                var selected = window.Recordings.SelectedItems.Cast<RecordingRow>().Select(x => x.Id).Order().ToArray();
                if (window.Pages.SelectedIndex != (int)AppPage.Recordings || window.RecordingSearch.Text.Length != 0 || window.RecordingFilter.SelectedIndex != 0 ||
                    !visible.SequenceEqual(beforeIds) || !selected.SequenceEqual(beforeIds))
                    throw new InvalidOperationException("重复导入没有清除筛选、返回全部录音并选中已有记录。");
                if (window.Recordings.ItemContainerGenerator.ContainerFromItem(window.Recordings.SelectedItem) is not System.Windows.Controls.DataGridRow row ||
                    !row.TransformToAncestor(window.Recordings).TransformBounds(new Rect(0, 0, row.ActualWidth, row.ActualHeight))
                        .IntersectsWith(new Rect(0, 0, window.Recordings.ActualWidth, window.Recordings.ActualHeight)))
                    throw new InvalidOperationException("导入后选中录音没有滚入可见区域。");
                if (!window.ScanSummary.Text.Contains("所选文件夹找到 2 个音频") || !window.ScanSummary.Text.Contains("新增入库 0 条") ||
                    !window.ScanSummary.Text.Contains("已有录音 2 条") || !window.ScanSummary.Text.Contains("转写完成 2 条"))
                    throw new InvalidOperationException("重复导入提示没有显示所选目录音频和已有记录。");
                if (services.Engine.IsPaused != wasPaused || services.Settings.AutoProcessNewRecordings != automatic ||
                    services.SettingsService.Load().AutoProcessNewRecordings != automatic || services.Settings.AutoGenerateMinutes != savedMinutesAuto)
                    throw new InvalidOperationException("导入更改了队列暂停状态或自动处理设置。");
                if (!window.Settings.HasUnsavedChanges || window.Settings.Workspace.Text != "目录导入期间保留的设置草稿" ||
                    window.Settings.AutoProcess.IsChecked != !automatic || !window.Settings.InputDirectories.Text.Contains("unsaved-directory-draft"))
                    throw new InvalidOperationException("导入覆盖了尚未保存的设置草稿。");
                var after = await services.Engine.GetRecordingsAsync();
                if (!after.Select(x => x.Id).Order().SequenceEqual(beforeIds) || fake.RequestCount != requests)
                    throw new InvalidOperationException("重复导入新增了录音记录或转写请求。");
                foreach (var recording in after)
                    if (JsonSerializer.Serialize(await services.Engine.GetTranscriptAsync(recording.Id)) != results[recording.Id])
                        throw new InvalidOperationException("重复导入改变了已完成的片段、请求记录或修订正文。");
            }
            CaptureWindow(window, Path.Combine(directory, "folder-import-existing-results.png"));
            checks.Add("真实WPF重复目录导入：清除无结果搜索/问题筛选，显示并选中滚入两条已有录音，新增0与已有2明确区分；自动转写设置、队列暂停状态和设置草稿保留；记录ID、已完成片段/正文/请求不变，ASR仍为2次内存请求");
            checks.Add("不存在的导入目录明确报错，未改变设置、队列或请求数量");

            services.Settings.AutoProcessNewRecordings = true; services.SettingsService.Save(services.Settings);
            window.Settings.LoadValues();
            if (window.Settings.HasUnsavedChanges) throw new InvalidOperationException("导入期间新增草稿检查须从已保存设置开始。");
            await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var read = voice.DelayNextPersonsRead(); var importing = window.ImportFolderAsync(input);
            try
            {
                await read.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (importing.IsCompleted || !services.Settings.AutoProcessNewRecordings || services.Engine.IsPaused != wasPaused)
                    throw new InvalidOperationException("导入未在设置同步前进入受控等待。");
                window.Settings.Workspace.Text = "扫描开始后才输入的设置草稿";
                window.Settings.AutoProcess.IsChecked = false;
                var configurationDuringImport = JsonSerializer.Serialize(services.Settings);
                var savedDuringImport = JsonSerializer.Serialize(services.SettingsService.Load());
                await window.Settings.SaveCurrentAsync();
                if (window.Settings.SaveSettings.IsEnabled || !window.Settings.FormContent.IsEnabled ||
                    !window.Settings.Notice.Text.Contains("导入完成后再保存，输入已保留") ||
                    !window.Settings.HasUnsavedChanges || JsonSerializer.Serialize(services.Settings) != configurationDuringImport ||
                    JsonSerializer.Serialize(services.SettingsService.Load()) != savedDuringImport)
                    throw new InvalidOperationException("导入期间保存入口未被保护，或错误冻结输入/改变了服务配置。");
            }
            finally { read.Release.TrySetResult(); }
            await importing.WaitAsync(TimeSpan.FromSeconds(5));
            if (!window.Settings.HasUnsavedChanges || window.Settings.Workspace.Text != "扫描开始后才输入的设置草稿" ||
                window.Settings.AutoProcess.IsChecked != false || !services.Settings.AutoProcessNewRecordings ||
                services.Settings.Workspace == "扫描开始后才输入的设置草稿" || !window.Settings.SaveSettings.IsEnabled || services.Engine.IsPaused != wasPaused || fake.RequestCount != requests)
                throw new InvalidOperationException("扫描期间新增设置草稿被清除、偷偷保存，或改变了队列/自动处理设置。");
            await window.Settings.SaveCurrentAsync();
            if (window.Settings.HasUnsavedChanges || services.Settings.Workspace != "扫描开始后才输入的设置草稿" ||
                services.Settings.AutoProcessNewRecordings || services.SettingsService.Load().AutoProcessNewRecordings ||
                services.SettingsService.Load().Workspace != "扫描开始后才输入的设置草稿")
                throw new InvalidOperationException("导入结束后设置保存未恢复，或草稿未按新选择正确保存。");
            services.Settings.Workspace = savedWorkspace; services.Settings.AutoProcessNewRecordings = true;
            services.SettingsService.Save(services.Settings); window.Settings.LoadValues();
            checks.Add("受控延迟目录导入：开始时无草稿，在读取/刷新等待中新增设置输入，结束后仍为未保存草稿；自动转写与暂停设置始终保持原值且无新增请求");
            checks.Add("导入期间保存按钮禁用但表单可编辑；调用Ctrl+S共用保存入口明确提示且不改变服务/磁盘配置，结束后可保存保留的草稿与新的自动选项");

            var archive = Path.Combine(directory, "archive-copies"); Directory.CreateDirectory(archive);
            foreach (var source in before) File.Copy(source.SourcePath!, Path.Combine(archive, Path.GetFileName(source.SourcePath!)));
            // Ready archive copies exercise the normal content-deduplication path without adding a third fixture.
            services.Settings.CompletionPolicy = CompletionPolicy.Stable; services.Settings.StableSeconds = 0;
            window.RecordingSearch.Text = "archive-import-no-matching-name"; window.RecordingFilter.SelectedIndex = 2;
            await window.ImportFolderAsync(archive);
            await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var archived = await services.Engine.GetRecordingsAsync();
            if (!archived.Select(x => x.Id).Order().SequenceEqual(beforeIds) ||
                !window.Recordings.Items.Cast<RecordingRow>().Select(x => x.Id).Order().SequenceEqual(beforeIds) ||
                !window.Recordings.SelectedItems.Cast<RecordingRow>().Select(x => x.Id).Order().SequenceEqual(beforeIds) ||
                !window.ScanSummary.Text.Contains("所选文件夹找到 2 个音频") || !window.ScanSummary.Text.Contains("新增入库 0 条") ||
                !window.ScanSummary.Text.Contains("已有录音 2 条") ||
                services.Engine.IsPaused != wasPaused || fake.RequestCount != requests)
                throw new InvalidOperationException("归档副本导入没有沿用并显示两个已有ID，或误报音频/范围计数、改变了队列/请求。");
            foreach (var recording in archived)
                if (JsonSerializer.Serialize(await services.Engine.GetTranscriptAsync(recording.Id)) != results[recording.Id])
                    throw new InvalidOperationException("归档副本导入改变了主来源、已完成片段、请求记录或修订正文。");
            var archiveSources = await Task.Run(() => services.Engine.GetMeetingSourceSnapshotsAsync());
            if (archiveSources.Count != 2 || archiveSources.Any(x => !x.Recording.Sources.Any(source =>
                    string.Equals(Path.GetDirectoryName(source.Path), archive, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException("归档回归没有建立可定位的第二来源。");
            CaptureWindow(window, Path.Combine(directory, "folder-import-archive-results.png"));
            checks.Add("同内容归档副本回归：将两条合成音频复制到另一临时目录，按稳定完成规则导入后沿用两个原ID；任一来源可定位并选中，只核对所选目录的两条录音，原主来源、已完成结果和ASR请求数不变");
        }
        finally
        {
            services.Settings.AutoProcessNewRecordings = savedAuto; services.Settings.Workspace = savedWorkspace; services.Settings.InputDirectories = savedDirectories;
            services.Settings.CompletionPolicy = savedPolicy; services.Settings.StableSeconds = savedStableSeconds;
            services.SettingsService.Save(services.Settings); window.Settings.LoadValues();
            window.Settings.Workspace.Text = draftWorkspace; window.Settings.InputDirectories.Text = draftDirectories; window.Settings.AutoProcess.IsChecked = draftAuto;
            if (services.Engine.IsPaused != wasPaused) window.TogglePause();
        }
    }
    private static async Task CaptureFreshSetupAsync(string directory, SmokeAsrClient fake)
    {
        await using var services = new AppServices(AppPaths.CreateDefault(Path.Combine(directory, "fresh-setup")), asr: fake);
        var preview = new MainWindow(services, true);
        try
        {
            preview.Show();
            await preview.InitializeAsync();
            await preview.ComponentCheck.WaitAsync(TimeSpan.FromSeconds(30));
            // Since 0.31.21.10 both automatic switches start on. A fresh installation
            // has no saved credential or input directory and must not send a request.
            var state = AutomaticProcessing.Describe(services.Settings, services.SettingsService.HasApiKey,
                services.SettingsService.HasTextApiKey, services.Engine.IsPaused);
            if (!services.Settings.AutoProcessNewRecordings || !services.Settings.AutoGenerateMinutes ||
                !services.Settings.ArchiveImportedAudio || services.SettingsService.HasApiKey ||
                services.SettingsService.HasTextApiKey || state.Label != "等待配置" || !state.NeedsSetup)
                throw new InvalidOperationException("全新配置的自动处理、凭据或等待配置状态不符合预期。");
            if (preview.Pages.SelectedIndex != (int)AppPage.Today || services.Settings.InputDirectories.Count != 0 ||
                services.Settings.FfmpegPath is not null || services.Settings.ModelPath is not null ||
                preview.Settings.AdvancedSettings.IsExpanded || services.Settings.EnableLongMeetingSplit ||
                !string.IsNullOrWhiteSpace(services.Settings.MinutesGlossary) || !string.IsNullOrWhiteSpace(services.Settings.TextBackupModel))
                throw new InvalidOperationException("全新配置的首页、目录、备用模型或高级设置不符合预期。");
            if (!preview.Settings.ComponentStatus.Text.Contains("音频处理已就绪") ||
                !preview.Settings.ComponentStatus.Text.Contains("人物识别已就绪"))
                throw new InvalidOperationException("全新配置未发现随附音频组件或人物模型。");
            foreach (var (width, height) in new[] { (1320, 880), (1050, 700) })
            {
                preview.Width = width; preview.Height = height; preview.SelectPage(3);
                await preview.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                CaptureWindow(preview, Path.Combine(directory, $"fresh-settings-{width}x{height}.png"));
            }
        }
        finally { preview.PrepareForExit(); preview.Close(); }
    }

    private sealed class SmokeAsrClient : IAsrClient
    {
        public int RequestCount;
        public Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested(); Interlocked.Increment(ref RequestCount);
            return Task.FromResult(new AsrResponse(200, """
                {"request_id":"smoke-memory-only","output":{"sentences":[
                    {"text":"这是一句合成冒烟测试文字。","speaker_id":"0","begin_time":0,"end_time":2000},
                    {"text":"没有声纹模型时人物保持未知。","speaker_id":null,"begin_time":2000,"end_time":4000}]},
                 "usage":{"input_tokens":20,"output_tokens":10,"total_tokens":30,"input_tokens_details":{"cached_tokens":5}}}
                """));
        }
    }
    private static void WriteWave(string path, int frequency = 220)
    {
        const int samples = 16000 * 4; using var stream = File.Create(path); using var writer = new BinaryWriter(stream, Encoding.ASCII);
        writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + samples * 2); writer.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write((short)16); writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(samples * 2);
        for (var i = 0; i < samples; i++) writer.Write((short)(Math.Sin(2 * Math.PI * frequency * i / 16000) * 3500));
    }
    private static void CaptureWindow(MainWindow window, string path)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32); bitmap.Render(content);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var file = File.Create(path); encoder.Save(file);
    }
}
