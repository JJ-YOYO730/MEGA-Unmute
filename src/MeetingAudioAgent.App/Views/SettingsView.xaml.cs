using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using System.Windows.Navigation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;
using Control = System.Windows.Controls.Control;
using TextBox = System.Windows.Controls.TextBox;
using TextBoxBase = System.Windows.Controls.Primitives.TextBoxBase;

namespace MeetingAudioAgent.App.Views;

public partial class SettingsView : System.Windows.Controls.UserControl
{
    private MainViewModel _vm = null!;
    private AppServices _services = null!;
    private Func<Func<Task>, Task> _run = null!;
    private Func<Task> _refreshModel = null!;
    private CancellationTokenSource? _installCancellation;
    private bool _loading;
    private bool _saving;
    private bool _importInProgress;
    private Dictionary<string, object> _savedForm = [];
    private Control? _invalidField;
    public bool HasUnsavedChanges => !_loading && _vm is not null && (HasUnsavedServiceChanges || HasUnsavedCompanionChanges);
    private bool HasUnsavedServiceChanges => CountChangedFields(_savedForm) != 0;
    public SettingsView()
    {
        InitializeComponent();
        var version = typeof(App).Assembly.GetName().Version;
        ProductVersion.Text = $"版本 {version?.ToString(version.Revision > 0 ? 4 : 3)}";
        AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => MarkChanged()));
        AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, _) => MarkChanged()));
        AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler((_, _) => MarkChanged()));
        AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler((_, _) => MarkChanged()));
        ApiBaseUrl.TextChanged += (_, _) => ModelListInputChanged(speech: true);
        Workspace.TextChanged += (_, _) => ModelListInputChanged(speech: true);
        TextApiBaseUrl.TextChanged += (_, _) =>
        {
            if (!_loading && _vm is not null) TextBackupModel.Clear();
            ModelListInputChanged(speech: false);
        };
        ApiKey.PasswordChanged += (_, _) => { ModelListInputChanged(speech: true); MarkChanged(); };
        TextApiKey.PasswordChanged += (_, _) => { _draftTextRevision++; ModelListInputChanged(speech: false); MarkChanged(); };
        Unloaded += (_, _) => { ResetModelList(speech: true); ResetModelList(speech: false); };
    }
    private void MarkChanged()
    {
        if (_loading || _vm is null) return;
        UpdateActionAvailability();
        WebFormChanged?.Invoke(this, EventArgs.Empty);
        if (_importInProgress)
        {
            UiFeedback.Show(Notice, "正在导入录音 · 导入完成后再保存，输入已保留。", StatusTone.Warning, announce: false);
            return;
        }
        var dirty = HasUnsavedChanges;
        UiFeedback.Show(Notice, dirty ? (_saving ? "正在完成上次保存 · 新输入的更改尚未保存" : "有未保存的更改 · Ctrl+S 保存设置") : (_saving ? "正在完成保存…" : ""), dirty ? StatusTone.Warning : StatusTone.Info, announce: false);
    }
    public void SetImportInProgress(bool value)
    {
        _importInProgress = value;
        MarkChanged();
    }
    private void UpdateActionAvailability()
    {
        var canEdit = !_saving && !_importInProgress && _services is { IsReviewOnly: false };
        SaveSettings.IsEnabled = ManageHotwords.IsEnabled = canEdit;
        CancelSettings.IsEnabled = canEdit && HasUnsavedChanges;
        UpdateModelListActions(canEdit);
        UseTextBackup.IsEnabled = canEdit && CanUseTextBackup();
        var pauseReason = TextPauseReason;
        TextPausePanel.Visibility = pauseReason is null ? Visibility.Collapsed : Visibility.Visible;
        TextPauseStatus.Text = pauseReason is null ? "" : $"{pauseReason}。恢复后可发起新请求，失败项需手动重试。";
        ResumeTextRequests.IsEnabled = canEdit && pauseReason is not null;
        UpdateCompanionActionAvailability();
    }
    private static bool ValidBackupId(string value) => value.Length is > 0 and <= 512
        && !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));

    private bool CanUseTextBackup() => !string.IsNullOrWhiteSpace(TextApiBaseUrl.Text)
        && ValidBackupId(TextBackupModel.Text.Trim()) && ValidBackupId(TextApiModel.Text.Trim())
        && !string.Equals(TextApiModel.Text.Trim(), TextBackupModel.Text.Trim(), StringComparison.Ordinal);

    private void UseTextBackup_Click(object sender, RoutedEventArgs e) => SwapTextBackup();

    private void SwapTextBackup()
    {
        if (!SaveSettings.IsEnabled || !CanUseTextBackup()) return;
        var backup = TextBackupModel.Text.Trim();
        var primary = TextApiModel.Text.Trim();
        _loading = true;
        try
        {
            TextApiModel.SelectedIndex = -1;
            TextApiModel.Text = backup;
            TextBackupModel.Text = primary;
            _connectionDetails.Remove(false);
        }
        finally { _loading = false; }
        ClearValidation();
        MarkChanged();
        UiFeedback.Show(Notice, "已交换主、备用模型。保存后用于新任务，未发送请求。", StatusTone.Info);
    }
    public void SetComponentAvailability(string message)
    {
        ComponentStatus.Text = string.IsNullOrWhiteSpace(message) ? "正在检查随附组件…" : message;
        WebFormChanged?.Invoke(this, EventArgs.Empty);
    }
    public void Connect(MainViewModel vm, AppServices services, Func<Func<Task>, Task> run, Func<Task> refreshModel)
    {
        _vm = vm; _services = services; _run = run; _refreshModel = refreshModel; LoadValues();
        IsVisibleChanged += (_, _) => { if (IsVisible) RefreshCompanionPreferences(); };
        if (IsVisible) RefreshCompanionPreferences();
        if (services.IsReviewOnly)
        {
            FormContent.IsEnabled = false; SaveSettings.IsEnabled = false;
            UiFeedback.Show(Notice, "离线预览 · 服务设置不可修改，连接测试不会发送请求。");
        }
    }
    public void LoadValues()
    {
        _loading = true;
        ResetModelList(speech: true);
        ResetModelList(speech: false);
        var s = _vm.Settings;
        InputDirectories.Text = string.Join(Environment.NewLine, s.InputDirectories); OutputDirectory.Text = s.OutputDirectory;
        ArchiveImportedAudio.IsChecked = s.ArchiveImportedAudio;
        Recursive.IsChecked = s.Recursive; Extensions.Text = string.Join(", ", s.AudioExtensions); CompletionPolicy.SelectedIndex = s.CompletionPolicy == MeetingAudioAgent.Core.Domain.CompletionPolicy.Stable ? 0 : 1;
        StableSeconds.Text = s.StableSeconds.ToString(); MarkerSuffix.Text = s.CompletionMarkerSuffix; AutoProcess.IsChecked = s.AutoProcessNewRecordings;
        RecordingMinimumSeconds.Text = s.RecordingMinimumSeconds.ToString(CultureInfo.InvariantCulture);
        RecordingSpeechMinimumSeconds.Text = s.RecordingSpeechMinimumSeconds.ToString(CultureInfo.InvariantCulture);
        ApiBaseUrl.Text = s.ApiBaseUrl; Workspace.Text = s.Workspace; AsrModel.Text = s.Model; ApiKey.Clear();
        KeepOnlySelf.IsChecked = s.KeepOnlySelfOnMicrophone;
        TextApiBaseUrl.Text = s.TextApiBaseUrl; TextApiModel.Text = s.TextApiModel; TextApiKey.Clear(); AutoGenerateMinutes.IsChecked = s.AutoGenerateMinutes;
        MeetingsTimeZone.Text = s.MeetingsTimeZoneId; TextTimeout.Text = s.TextRequestTimeoutSeconds.ToString(); TextRetries.Text = s.TextMaxRateLimitRetries.ToString();
        EnableLongMeetingSplit.IsChecked = s.EnableLongMeetingSplit;
        MinutesGlossary.Text = s.MinutesGlossary ?? "";
        TextBackupModel.Text = s.TextBackupModel ?? "";
        TextInputLimit.Text = s.TextInputCharacterLimit.ToString(); TextOutputLimit.Text = s.TextOutputTokenLimit.ToString(); TextUseMaxCompletion.IsChecked = s.TextUseMaxCompletionTokens;
        TextReasoningEffort.Text = s.TextReasoningEffort; TextConcurrency.Text = s.TextConcurrency.ToString(CultureInfo.CurrentCulture);
        Concurrency.Text = s.AsrInFlightLimit.ToString(); TimeoutSeconds.Text = s.RequestTimeoutSeconds.ToString(); RateRetries.Text = s.MaxRateLimitRetries.ToString();
        FfmpegPath.Text = s.FfmpegPath ?? ""; ModelPath.Text = s.ModelPath ?? ""; MatchThreshold.Text = s.VoiceSimilarityThreshold.ToString(CultureInfo.InvariantCulture); MatchMargin.Text = s.VoiceMarginThreshold.ToString(CultureInfo.InvariantCulture);
        DataDirectory.Text = _vm.Paths.DataRoot; UpdateKeyStatus();
        RememberSavedForm(); _loading = false; ClearValidation(); MarkChanged();
    }
    private void RememberSavedForm() => _savedForm = SnapshotFields(ServiceFields);
    internal void ReconcileAutomaticRunSettings()
    {
        _loading = true;
        var voiceChanged = !Equals(ReadSettingField("AutoProcess"), _savedForm["AutoProcess"]);
        var textChanged = !Equals(ReadSettingField("AutoGenerateMinutes"), _savedForm["AutoGenerateMinutes"]);
        _savedForm["AutoProcess"] = _vm.Settings.AutoProcessNewRecordings;
        _savedForm["AutoGenerateMinutes"] = _vm.Settings.AutoGenerateMinutes;
        if (!voiceChanged) AutoProcess.IsChecked = _vm.Settings.AutoProcessNewRecordings;
        if (!textChanged) AutoGenerateMinutes.IsChecked = _vm.Settings.AutoGenerateMinutes;
        _loading = false;
        MarkChanged();
    }
    private void UpdateKeyStatus()
    {
        KeyStatus.Text = MaskSavedKey(() => _vm.SettingsService.LoadApiKey());
        TextKeyStatus.Text = MaskSavedKey(() => _vm.SettingsService.LoadTextApiKey());
    }
    private void OpenUsage_Click(object sender, RoutedEventArgs e) => ShowUsage(0);
    private void ShowUsage(int filter)
    {
        var usage = new ApiUsageWindow(_services.Usage, filter, pricingDirectory: _services.IsReviewOnly ? null : _vm.Paths.DataRoot) { Owner = Window.GetWindow(this) };
        usage.ShowDialog();
    }
    private static int IntValue(string text, int min, int max, string label) => int.TryParse(text, out var value) && value >= min && value <= max ? value : throw new InvalidOperationException($"{label}须在 {min}–{max} 之间。");
    private static float FloatValue(string text, float min, float max, string label) => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && float.IsFinite(value) && value >= min && value <= max ? value : throw new InvalidOperationException($"{label}须在 {min}–{max} 之间。");
    private sealed class FieldValidationException(Control field, string message) : InvalidOperationException(message) { public Control Field { get; } = field; }
    private static T FieldValue<T>(Control field, Func<T> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or IOException)
        { throw new FieldValidationException(field, ex.Message); }
    }
    private static int IntField(TextBox field, int min, int max, string label) => FieldValue(field, () => IntValue(field.Text, min, max, label));
    private static float FloatField(TextBox field, float min, float max, string label) => FieldValue(field, () => FloatValue(field.Text, min, max, label));
    private void ClearValidation()
    {
        _invalidField?.ClearValue(BorderBrushProperty); _invalidField = null;
        foreach (var message in new[] { InputError, OutputError, ApiError, SpeechModelError, TextApiError, TextModelError }) { message.Text = ""; message.Visibility = Visibility.Collapsed; }
    }
    private void ShowValidation(FieldValidationException error)
    {
        ClearValidation(); _invalidField = error.Field; error.Field.SetResourceReference(BorderBrushProperty, "Brush.Danger.Foreground");
        var message = error.Field == InputDirectories ? InputError : error.Field == OutputDirectory ? OutputError
            : error.Field == ApiBaseUrl || error.Field == ApiKey ? ApiError : error.Field == AsrModel ? SpeechModelError
            : error.Field == TextApiBaseUrl || error.Field == TextApiKey ? TextApiError : error.Field == TextApiModel || error.Field == TextBackupModel ? TextModelError : null;
        if (message is not null) { message.Text = error.Message; message.Visibility = Visibility.Visible; }
        if (message is null && error.Field != TextConcurrency && error.Field != MinutesGlossary) AdvancedSettings.IsExpanded = true;
        if (error.Field == TextApiBaseUrl || error.Field == TextApiModel || error.Field == TextBackupModel || error.Field == TextApiKey || error.Field == TextConcurrency || error.Field == MinutesGlossary) TextSettings.IsExpanded = true;
        UiFeedback.Show(Notice, "请检查设置：" + error.Message, StatusTone.Error);
        Dispatcher.BeginInvoke(() => { error.Field.BringIntoView(); error.Field.Focus(); }, DispatcherPriority.Loaded);
    }
    public void SaveValues()
    {
        if (_services.IsReviewOnly) throw new InvalidOperationException("离线预览不能修改服务设置。");
        if (_importInProgress) throw new InvalidOperationException("导入完成后再保存，输入已保留。");
        ClearValidation();
        var input = FieldValue(InputDirectories, () => InputDirectories.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        if (input.Any(x => !Directory.Exists(x))) throw new FieldValidationException(InputDirectories, "部分录音文件夹不存在，请重新选择或移除无效路径。");
        if (string.IsNullOrWhiteSpace(OutputDirectory.Text)) throw new FieldValidationException(OutputDirectory, "请选择会议归档文件夹。");
        var output = FieldValue(OutputDirectory, () => Path.GetFullPath(OutputDirectory.Text.Trim()));
        if (MeetingAudioAgent.Core.Intake.PathPolicy.IsWithin(output, _vm.Paths.DataRoot))
            throw new FieldValidationException(OutputDirectory, "请选择软件数据目录以外的会议归档文件夹。");
        var extensions = Extensions.Text.Split([',', '，', ';', '；', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => x.StartsWith('.') ? x.ToLowerInvariant() : "." + x.ToLowerInvariant()).Distinct().ToArray();
        if (extensions.Length == 0 || extensions.Any(x => x.Length < 2 || x.IndexOfAny(['/', '\\', '*', '?', ':']) >= 0)) throw new FieldValidationException(Extensions, "请填写有效音频后缀，例如 .mp3, .wav。");
        var api = ApiBaseUrl.Text.Trim();
        if (api.Length > 0 && (!Uri.TryCreate(api, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))) throw new FieldValidationException(ApiBaseUrl, "服务地址须为不含账号、查询或片段的 HTTPS 地址。");
        var concurrency = IntField(Concurrency, 1, AppSettings.AsrDefaultInFlightLimit, "转写同时在途请求数"); var stable = IntField(StableSeconds, 1, 86400, "稳定等待秒数");
        var recordingMinimum = IntField(RecordingMinimumSeconds, 0, AppSettings.MaxRecordingThresholdSeconds, "最短录音秒数");
        var speechMinimum = IntField(RecordingSpeechMinimumSeconds, 0, AppSettings.MaxRecordingThresholdSeconds, "最短有效人声秒数");
        var timeout = IntField(TimeoutSeconds, 10, 3600, "请求超时秒数"); var retries = IntField(RateRetries, 0, AppSettings.AsrMaximumRateLimitRetries, "转写重试次数");
        var threshold = FloatField(MatchThreshold, 0, 1, "匹配阈值"); var margin = FloatField(MatchMargin, 0, 1, "分差阈值");
        var ffmpeg = FfmpegPath.Text.Trim(); var model = ModelPath.Text.Trim();
        if (ffmpeg.Length > 0 && !File.Exists(ffmpeg)) throw new FieldValidationException(FfmpegPath, "音频组件路径不存在，请重新导入或安装。");
        if (string.IsNullOrWhiteSpace(AsrModel.Text)) throw new FieldValidationException(AsrModel, "请填写转写模型名称。");
        var voiceKey = ApiKey.Password;
        if (voiceKey.Length > 0) _ = FieldValue(ApiKey, () => SettingsService.ValidateSpeechApiKey(voiceKey));
        if (api.Length > 0 && voiceKey.Length == 0 && _vm.SettingsService.HasApiKey
            && (!ApiModelCatalog.IsSameSpeechEndpoint(_vm.Settings.ApiBaseUrl, api) || Workspace.Text.Trim() != _vm.Settings.Workspace.Trim()
                || !_vm.SettingsService.HasMatchingSpeechKey(_vm.Settings)))
            throw new FieldValidationException(ApiKey, "转写服务地址、工作空间或密钥已变更，请为当前配置重新填写 API 密钥。");
        if (api.Length == 0 && (voiceKey.Length > 0 || AutoProcess.IsChecked == true && _vm.SettingsService.HasApiKey))
            throw new FieldValidationException(ApiBaseUrl, "保存转写密钥前，请填写服务地址。");
        if (AutoProcess.IsChecked == true && api.Length > 0 && !_vm.SettingsService.HasApiKey && voiceKey.Length == 0)
            throw new FieldValidationException(ApiKey, "启用自动转写前，请填写 API Key。");
        var textApi = TextApiBaseUrl.Text.Trim(); var textModel = TextApiModel.Text.Trim();
        var backupModel = TextBackupModel.Text.Trim();
        if (backupModel.Length > 0 && (!ValidBackupId(backupModel) || textApi.Length == 0 || textModel.Length == 0))
            throw new FieldValidationException(TextBackupModel, "备用模型需要服务地址和主模型。请填写最多 512 个字符、不含空格的模型 ID。");
        if (backupModel.Length > 0 && backupModel == textModel)
            throw new FieldValidationException(TextBackupModel, "备用模型和主模型相同。请选择其他模型或留空。");
        var textKey = TextApiKey.Password;
        if (textApi.Length > 0) _ = FieldValue(TextApiBaseUrl, () => TextApiEndpoint.Resolve(textApi));
        if (textApi.Length == 0 && (textKey.Length > 0 || AutoGenerateMinutes.IsChecked == true && _vm.SettingsService.HasTextApiKey))
            throw new FieldValidationException(TextApiBaseUrl, "保存纪要密钥前，请填写服务地址。");
        if (textApi.Length > 0 && textModel.Length == 0) throw new FieldValidationException(TextApiModel, "请填写会议纪要的模型名称。");
        if (_vm.SettingsService.HasTextApiKey && textKey.Length == 0 && textApi.Length > 0 &&
            !_vm.SettingsService.HasMatchingTextKey(textApi))
            throw new FieldValidationException(TextApiKey, "纪要服务地址或密钥已改变，请为当前地址重新填写 API 密钥。");
        if (AutoGenerateMinutes.IsChecked == true && textApi.Length > 0 && !_vm.SettingsService.HasTextApiKey && textKey.Length == 0)
            throw new FieldValidationException(TextApiKey, "开启自动整理前，请填写会议纪要的 API Key。");
        if (textKey.Length > 0) textKey = FieldValue(TextApiKey, () => SettingsService.ValidateTextApiKey(textKey));
        var textTimeout = IntField(TextTimeout, 10, 3600, "文本请求超时秒数"); var textRetries = IntField(TextRetries, 0, 5, "文本限流重试次数");
        var glossary = MinutesGlossary.Text.ReplaceLineEndings("\n").Trim();
        if (MeetingGlossary.Validate(glossary) is { } glossaryError)
            throw new FieldValidationException(MinutesGlossary, glossaryError);
        var textConcurrency = IntField(TextConcurrency, AppSettings.MinTextConcurrency, AppSettings.MaxTextConcurrency, "文字整理初始并发");
        var textInput = IntField(TextInputLimit, 2000, 1000000, "文本输入字符上限"); var textOutput = IntField(TextOutputLimit, 256, 131072, "文本输出Token上限");
        var textReasoning = TextReasoningEffort.Text.Trim();
        if (textReasoning.Length > 64 || textReasoning.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) throw new FieldValidationException(TextReasoningEffort, "模型思考强度须为不超过 64 个字符且不含空白或控制字符的短标记。");
        var zone = MeetingsTimeZone.Text.Trim(); _ = FieldValue(MeetingsTimeZone, () => MeetingTime.GetTimeZone(zone));
        var normalizedInput = FieldValue(InputDirectories, () => input.Select(PathPolicy.Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase));
        var recursion = _vm.Settings.InputDirectoryRecursion.Where(choice => normalizedInput.Contains(choice.Key))
            .ToDictionary(choice => choice.Key, choice => choice.Value, StringComparer.OrdinalIgnoreCase);
        void ApplyForm(AppSettings s)
        {
            s.ArchiveImportedAudio = ArchiveImportedAudio.IsChecked == true;
            s.InputDirectories = input; s.OutputDirectory = output; s.Recursive = Recursive.IsChecked == true; s.AudioExtensions = extensions;
            s.InputDirectoryRecursion = recursion;
            s.CompletionPolicy = CompletionPolicy.SelectedIndex == 0 ? MeetingAudioAgent.Core.Domain.CompletionPolicy.Stable : MeetingAudioAgent.Core.Domain.CompletionPolicy.Strict;
            s.StableSeconds = stable; s.CompletionMarkerSuffix = MarkerSuffix.Text.Trim(); s.AutoProcessNewRecordings = AutoProcess.IsChecked == true;
            s.RecordingMinimumSeconds = recordingMinimum;
            s.RecordingSpeechMinimumSeconds = speechMinimum;
            s.ApiBaseUrl = api; s.Workspace = Workspace.Text.Trim(); s.Model = AsrModel.Text.Trim(); s.AsrInFlightLimit = concurrency;
            s.KeepOnlySelfOnMicrophone = KeepOnlySelf.IsChecked == true;
            s.RequestTimeoutSeconds = timeout; s.MaxRateLimitRetries = retries; s.FfmpegPath = ffmpeg.Length == 0 ? null : Path.GetFullPath(ffmpeg); s.ModelPath = model.Length == 0 ? null : Path.GetFullPath(model);
            s.VoiceSimilarityThreshold = threshold; s.VoiceMarginThreshold = margin;
            s.TextApiBaseUrl = textApi; s.TextApiModel = textModel; s.AutoGenerateMinutes = AutoGenerateMinutes.IsChecked == true; s.MeetingsTimeZoneId = string.IsNullOrEmpty(zone) ? "Asia/Shanghai" : zone;
            s.TextRequestTimeoutSeconds = textTimeout; s.TextMaxRateLimitRetries = textRetries; s.TextInputCharacterLimit = textInput; s.TextOutputTokenLimit = textOutput; s.TextUseMaxCompletionTokens = TextUseMaxCompletion.IsChecked == true;
            s.TextReasoningEffort = textReasoning; s.TextConcurrency = textConcurrency;
            s.EnableLongMeetingSplit = EnableLongMeetingSplit.IsChecked == true;
            s.MinutesGlossary = glossary.Length == 0 ? null : glossary;
            s.TextBackupModel = backupModel.Length == 0 ? null : backupModel;
        }
        var next = _vm.SettingsService.Load();
        ApplyForm(next);
        if (voiceKey.Length > 0) _vm.SettingsService.SaveWithSpeechApiKey(next, voiceKey);
        else _vm.SettingsService.Save(next);
        if (textKey.Length > 0) _vm.SettingsService.SaveTextApiKey(textKey, textApi);
        ApplyForm(_vm.Settings);
        _loading = true; ApiKey.Clear(); TextApiKey.Clear(); UpdateKeyStatus(); RememberSavedForm(); _loading = false;
        if (voiceKey.Length > 0) ResetModelList(speech: true);
        if (textKey.Length > 0) ResetModelList(speech: false);
        UpdateActionAvailability();
        _services.Meetings.NotifySettingsChanged();
    }
    private void CancelSettings_Click(object sender, RoutedEventArgs e)
    {
        if (CancelSettings.IsEnabled) DiscardChanges();
    }

    internal void DiscardChanges()
    {
        LoadValues();
        if (_savedCompanion is { } companion) ApplyCompanionForm(companion);
        // ApplyCompanionForm already removed the discarded edits. A fresh edit can
        // arrive before the asynchronous profile read returns and must take precedence.
        RefreshCompanionPreferences();
        UiFeedback.Show(Notice, "已恢复上次保存的设置。", StatusTone.Success);
    }

    // The word list is edited in a modal window. Do not run it through the busy runner: its
    // "处理中" indicator would stay on top of the window until the window closes.
    private void ManageHotwords_Click(object sender, RoutedEventArgs e) => ManageHotwords_Show();
    internal void ManageHotwords_Show()
    {
        if (!ManageHotwords.IsEnabled) return;
        var dialog = new HotwordsWindow(_vm.Settings.AsrHotwords) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        var saved = _vm.SettingsService.Load();
        saved.AsrHotwords = dialog.Terms.ToList();
        _vm.SettingsService.Save(saved);
        _vm.Settings.AsrHotwords = saved.AsrHotwords;
    }
    private async void Save_Click(object sender, RoutedEventArgs e) => await _run(SaveCurrentAsync);
    public async Task SaveCurrentAsync()
    {
        if (_importInProgress)
        {
            UiFeedback.Show(Notice, "导入完成后再保存，输入已保留。", StatusTone.Warning);
            return;
        }
        if (_saving || _services.IsReviewOnly) return;
        _saving = true; UpdateActionAvailability(); SaveSettings.Content = "正在保存…";
        try
        {
            var companion = HasUnsavedCompanionChanges ? ReadCompanionForm() : null;
            var saveService = HasUnsavedServiceChanges || companion is null;
            if (saveService) SaveValues();
            if (companion is not null) await SaveCompanionPreferencesAsync(companion, mergeDraft: true);
            if (saveService) await _refreshModel();
            UiFeedback.Show(Notice, HasUnsavedChanges ? "上次设置已保存；保存期间输入的新更改尚未保存，请再次保存。" : "设置已保存。新的处理任务将使用这些设置。", HasUnsavedChanges ? StatusTone.Warning : StatusTone.Success);
        }
        catch (FieldValidationException ex) { ShowValidation(ex); }
        finally { _saving = false; SaveSettings.Content = "保存设置"; UpdateActionAvailability(); }
    }
    private void View_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (VoiceServiceColumn is null) return;
        var compact = ActualWidth < 860;
        VoiceServiceColumn.Width = new GridLength(1, GridUnitType.Star);
        ServicesGap.Width = new GridLength(compact ? 0 : 32);
        TextServiceColumn.Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(TextSettings, compact ? 0 : 2); Grid.SetRow(TextSettings, compact ? 1 : 0);
        TextSettings.Margin = compact ? new Thickness(0, 24, 0, 0) : new Thickness(0);
    }
    private void InputBrowse_Click(object sender, RoutedEventArgs e) { var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择录音目录", Multiselect = true }; if (dialog.ShowDialog() != true) return; InputDirectories.Text = string.Join(Environment.NewLine, InputDirectories.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Concat(dialog.FolderNames).Distinct(StringComparer.OrdinalIgnoreCase)); }
    private void OutputBrowse_Click(object sender, RoutedEventArgs e) { var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择会议归档文件夹" }; if (dialog.ShowDialog() == true) OutputDirectory.Text = dialog.FolderName; }
    private void FfmpegBrowse_Click(object sender, RoutedEventArgs e) { var dialog = new Microsoft.Win32.OpenFileDialog { Title = "导入已有 FFmpeg 音频组件", Filter = "FFmpeg 程序 (ffmpeg*.exe)|ffmpeg*.exe|程序 (*.exe)|*.exe" }; if (dialog.ShowDialog() == true) FfmpegPath.Text = dialog.FileName; }
    private void ModelBrowse_Click(object sender, RoutedEventArgs e) { var dialog = new Microsoft.Win32.OpenFileDialog { Title = "导入固定版本 CAM++ 人物模型", Filter = "ONNX 人物模型 (*.onnx)|*.onnx" }; if (dialog.ShowDialog() == true) ModelPath.Text = dialog.FileName; }
    private async void DeleteKey_Click(object sender, RoutedEventArgs e) => await _run(DeleteKeyAsync);
    private async Task DeleteKeyAsync()
    {
        if (!await DangerConfirmationDialog.ConfirmAsync(this, "清除密钥会暂停转写队列", "重新填写转写密钥后可恢复队列。", "清除转写密钥")) return;
        _vm.Engine.Pause(); _vm.SettingsService.DeleteApiKey(); ApiKey.Clear(); UpdateKeyStatus();
        ResetModelList(speech: true);
        UiFeedback.Show(Notice, "已清除个人密钥，队列已暂停。", StatusTone.Warning);
    }
    private async void DeleteTextKey_Click(object sender, RoutedEventArgs e) => await _run(DeleteTextKeyAsync);
    private async Task DeleteTextKeyAsync()
    {
        if (!await DangerConfirmationDialog.ConfirmAsync(this, "清除密钥后将无法整理新纪要", "重新填写文字服务密钥后可继续整理。", "清除文字密钥")) return;
        _vm.SettingsService.DeleteTextApiKey(); TextApiKey.Clear(); UpdateKeyStatus(); _services.Meetings.NotifySettingsChanged();
        ResetModelList(speech: false);
        UiFeedback.Show(TextTestStatus, "已清除文本密钥。", StatusTone.Success);
    }
    private async void TestText_Click(object sender, RoutedEventArgs e) => await _run(TestTextConnectionAsync);
    public Task TestTextConnectionAsync() => TestServiceConnectionAsync(speech: false);
    private async Task<ConnectionTestResult> ProbeTextAsync()
    {
        _ = FieldValue(TextApiBaseUrl, () => TextApiEndpoint.Resolve(TextApiBaseUrl.Text));
        if (string.IsNullOrWhiteSpace(TextApiModel.Text)) throw new FieldValidationException(TextApiModel, "请填写会议纪要的模型名称。");
        var configuration = new TextApiConfiguration(TextApiBaseUrl.Text.Trim(), TextApiModel.Text.Trim(), IntField(TextTimeout, 10, 3600, "文本请求超时秒数"),
            IntField(TextRetries, 0, 5, "文本限流重试次数"), IntField(TextInputLimit, 2000, 1000000, "文本输入字符上限"), IntField(TextOutputLimit, 256, 131072, "文本输出Token上限"), TextUseMaxCompletion.IsChecked == true,
            string.IsNullOrWhiteSpace(TextReasoningEffort.Text) ? null : TextReasoningEffort.Text.Trim());
        var result = await _services.TextClient.TestConnectionAsync(configuration, string.IsNullOrWhiteSpace(TextApiKey.Password) ? null : TextApiKey.Password);
        return new(result.Success, result.Message);
    }
    private async void InstallComponent_Click(object sender, RoutedEventArgs e) => await _run(InstallComponentAsync);
    private async Task InstallComponentAsync()
    {
        if (_installCancellation is not null) return;
        if (!await DangerConfirmationDialog.ConfirmAsync(this, "安装音频组件",
            "从固定来源获取 FFmpeg 音频组件（GPL-3.0-or-later），校验后保存到本机数据目录。组件来源及许可可由页面链接查看。\n\n开始下载？", "开始下载", danger: false)) return;
        _installCancellation = new CancellationTokenSource(); InstallComponent.IsEnabled = false; CancelInstall.IsEnabled = true;
        WebFormChanged?.Invoke(this, EventArgs.Empty);
        try { var path = await ComponentInstaller.InstallFfmpegAsync(_vm.Paths, new Progress<string>(x => UiFeedback.Show(Notice, x, announce: false)), _installCancellation.Token); FfmpegPath.Text = path; _vm.Settings.FfmpegPath = path; _vm.SettingsService.Save(_vm.Settings); await _refreshModel(); UiFeedback.Show(Notice, "音频组件已安装并通过校验，可开始处理录音。", StatusTone.Success); }
        catch (OperationCanceledException) { UiFeedback.Show(Notice, "下载已取消，已安装的组件保持可用。"); }
        finally { _installCancellation.Dispose(); _installCancellation = null; InstallComponent.IsEnabled = true; CancelInstall.IsEnabled = false; WebFormChanged?.Invoke(this, EventArgs.Empty); }
    }
    private void CancelInstall_Click(object sender, RoutedEventArgs e) => _installCancellation?.Cancel();
    /// <summary>Opens the 「会议纪要」 folder under the export folder shown in the form, or the export folder itself.</summary>
    private void OpenArchiveFolder()
    {
        var typed = OutputDirectory.Text.Trim();
        string? root = null;
        try { root = typed.Length > 0 ? Path.GetFullPath(typed) : _vm.Settings.OutputDirectory; }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            UiFeedback.Show(Notice, "导出文件夹不存在，请先选择或保存导出文件夹。", StatusTone.Warning);
            return;
        }
        OpenSettingsLink(root);
    }

    private static void OpenSettingsLink(string address) => Process.Start(new ProcessStartInfo(address) { UseShellExecute = true });
    private void Link_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        if (e.Uri.Scheme == Uri.UriSchemeHttps) OpenSettingsLink(e.Uri.AbsoluteUri);
        e.Handled = true;
    }
}
