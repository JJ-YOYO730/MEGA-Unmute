using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Audio;
using System.Windows;
using System.Windows.Controls;
using MeetingAudioAgent.App.Presentation;
using ComboBox = System.Windows.Controls.ComboBox;
using CheckBox = System.Windows.Controls.CheckBox;
using TextBox = System.Windows.Controls.TextBox;

namespace MeetingAudioAgent.App.Views;

public partial class SettingsView
{
    private static readonly string[] ServiceFields =
    [
        "InputDirectories", "OutputDirectory", "RecordingMinimumSeconds", "RecordingSpeechMinimumSeconds",
        "Recursive", "Extensions", "CompletionPolicy", "StableSeconds", "MarkerSuffix", "KeepOnlySelf",
        "ApiBaseUrl", "ApiKey", "AutoProcess", "Workspace", "AsrModel", "Concurrency", "TimeoutSeconds", "RateRetries",
        "TextApiBaseUrl", "TextApiModel", "TextApiKey", "AutoGenerateMinutes", "TextConcurrency", "MeetingsTimeZone",
        "TextTimeout", "TextRetries", "TextInputLimit", "TextOutputLimit", "TextReasoningEffort", "TextUseMaxCompletion",
        "FfmpegPath", "ModelPath", "MatchThreshold", "MatchMargin"
    ];
    private static readonly string[] CompanionFields =
    [
        "CompanionAfterMeetingEnabled", "CompanionAfterMeetingLimit", "CompanionQuestionEnabled", "CompanionQuestionLimit",
        "CompanionWrapUpEnabled", "CompanionWrapUpTime", "CompanionWeekdaysOnly", "CompanionHabitsEnabled", "CompanionPersonMemoryEnabled",
        "CompanionWeeklyPraiseEnabled", "CompanionWeeklyReviewEnabled", "CompanionWeeklyReviewTime", "CompanionFloatingPipEnabled",
        "CompanionQuietEnabled", "CompanionQuietStart", "CompanionQuietEnd"
    ];
    private static readonly string[] SpeechFields = ["ApiBaseUrl", "Workspace", "AsrModel", "ApiKey"];
    private static readonly string[] TextFields = ["TextApiBaseUrl", "TextApiModel", "TextReasoningEffort", "TextUseMaxCompletion"];
    private sealed record ConnectionCheck(string Stamp, bool Connected, DateTimeOffset? LastSuccess);
    private readonly Dictionary<bool, ConnectionCheck?> _connectionChecks = [];
    private ConnectionCheck? _draftTextCheck;
    private string? _textTestStamp;
    private int _draftTextRevision;
    internal event EventHandler? WebFormChanged;
    private static string LicensesPath => Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.md");

    private object ReadWebFlags() => new
    {
        dirtyCount = CountChangedFields(_savedForm) + CountChangedFields(_savedCompanionForm),
        speech = CheckStatus(speech: true),
        text = CheckStatus(speech: false),
        speechModels = _speechModelList.ToWebState(),
        textModels = _textModelList.ToWebState(),
        testSpeech = CanTestSpeech(),
        licenses = File.Exists(LicensesPath),
        editable = SaveSettings.IsEnabled,
        companionEditable = SaveSettings.IsEnabled && CompanionOptions.IsEnabled,
        preview = _services.IsReviewOnly,
        install = InstallComponent.IsEnabled,
        cancelInstall = CancelInstall.IsEnabled,
        exportIssueLog = CanExportIssueLog,
        test = TestTextConnection.IsEnabled,
        invalid = _invalidField?.Name
    };

    private object ReadSettingField(string name) => FindName(name) switch
    {
        PasswordBox key => HasDraftKey(key),
        TextBox text => text.Text,
        CheckBox toggle => toggle.IsChecked == true,
        ComboBox { IsEditable: true } editable => editable.Text,
        ComboBox selection => selection.SelectedIndex,
        _ => throw new InvalidOperationException("未知设置字段。")
    };

    private Dictionary<string, object> SnapshotFields(IEnumerable<string> fields) => fields.ToDictionary(name => name, ReadSettingField);
    private int CountChangedFields(Dictionary<string, object>? saved) => saved?.Count(item => !Equals(item.Value, ReadSettingField(item.Key))) ?? 0;

    internal object ReadWebForm() => new
    {
            fields = SnapshotFields(ServiceFields.Concat(CompanionFields)),
            flags = ReadWebFlags(),
            keyStatus = KeyStatus.Text,
            textKeyStatus = TextKeyStatus.Text,
            componentStatus = ComponentStatus.Text,
            dataDirectory = DataDirectory.Text,
            version = ProductVersion.Text,
            notice = Notice.Text,
            issueExportStatus = IssueExportStatus.Text,
            issueExportTone = _issueExportTone
    };

    private static string MaskSavedKey(Func<string?> read)
    {
        try
        {
            var key = read();
            return string.IsNullOrEmpty(key) ? "尚未保存密钥" : key.Length > 4 ? $"已保存 · ••••{key[^4..]}" : "已保存 · ••••";
        }
        catch (Exception error) when (error is CryptographicException or IOException or UnauthorizedAccessException or JsonException)
        { return "无法读取已保存的密钥"; }
    }

    private bool CanTestSpeech() => _vm.SettingsService.HasApiKey && !string.IsNullOrWhiteSpace(ApiBaseUrl.Text) &&
        !string.IsNullOrWhiteSpace(AsrModel.Text) && SpeechFields.All(name => Equals(_savedForm[name], ReadSettingField(name)));

    private bool IsTextConnectionDraft() => HasDraftKey(TextApiKey) ||
        TextFields.Any(name => !Equals(_savedForm[name], ReadSettingField(name)));

    private string CheckPath(bool speech) => Path.Combine(_vm.Paths.DataRoot, speech ? "speech-connection.json" : "text-connection.json");
    private string ConnectionStamp(bool speech)
    {
        var paths = _vm.SettingsService.Paths;
        var credential = speech ? paths.CredentialPath : paths.TextCredentialPath;
        var form = (speech ? SpeechFields : TextFields).Select(ReadSettingField).Append(File.GetLastWriteTimeUtc(credential).Ticks);
        if (!speech && HasDraftKey(TextApiKey)) form = form.Append(_draftTextRevision);
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(form)));
    }

    private ConnectionCheck? LastCheck(bool speech, string stamp, bool draft)
    {
        if (draft) return _draftTextCheck?.Stamp == stamp ? _draftTextCheck : null;
        if (!_connectionChecks.TryGetValue(speech, out var check))
        {
            try { check = JsonSerializer.Deserialize<ConnectionCheck>(File.ReadAllText(CheckPath(speech))); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { check = null; }
            _connectionChecks[speech] = check;
        }
        return check?.Stamp == stamp ? check : null;
    }

    private void RememberConnection(bool speech, string stamp, bool connected, bool draft = false)
    {
        var check = new ConnectionCheck(stamp, connected, connected ? DateTimeOffset.UtcNow : LastCheck(speech, stamp, draft)?.LastSuccess);
        if (draft) { _draftTextCheck = check; return; }
        _connectionChecks[speech] = check;
        try { AtomicFile.WriteAllText(CheckPath(speech), JsonSerializer.Serialize(check)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* This session can still show the result. */ }
    }

    private object CheckStatus(bool speech)
    {
        var draft = !speech && IsTextConnectionDraft();
        var configured = speech ? _vm.SettingsService.HasApiKey && !string.IsNullOrWhiteSpace(ApiBaseUrl.Text) && !string.IsNullOrWhiteSpace(AsrModel.Text)
            : (HasDraftKey(TextApiKey) || _vm.SettingsService.HasTextApiKey) && !string.IsNullOrWhiteSpace(TextApiBaseUrl.Text) && !string.IsNullOrWhiteSpace(TextApiModel.Text);
        var stamp = ConnectionStamp(speech);
        var check = configured ? LastCheck(speech, stamp, draft) : null;
        var label = !configured ? "未配置" : check?.Connected switch { true => "已连接", false => "连接失败", _ => "已配置 · 尚未测试" };
        if (check?.LastSuccess is { } last) label += $" · 上次成功 {last.ToLocalTime():yyyy-MM-dd HH:mm}";
        return new { label, tone = check?.Connected switch { true => "ok", false => "error", _ => "" },
            detail = !speech && _textTestStamp == stamp ? TextTestStatus.Text : "" };
    }

    private async Task TestSpeechAsync()
    {
        if (!CanTestSpeech()) return;
        var stamp = ConnectionStamp(speech: true);
        var path = Path.Combine(Path.GetTempPath(), $"unmute-connection-{Guid.NewGuid():N}.wav");
        var connected = false;
        try
        {
            // A one-second soft tone: some speech models reject pure silence as invalid input.
            var pcm = new byte[32000];
            for (var i = 0; i < 16000; i++)
            {
                var sample = (short)(Math.Sin(2 * Math.PI * 440 * i / 16000) * 3000);
                pcm[2 * i] = (byte)sample; pcm[2 * i + 1] = (byte)(sample >> 8);
            }
            WavePcm.Write(path, new(16000, 1, 16, pcm));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var response = await _services.Asr.TranscribeAsync(new(new(Guid.NewGuid(), Guid.Empty, 0, "", path, 0, 16000, 16000, "")), timeout.Token);
            if (response.StatusCode is >= 200 and < 300)
            {
                using var json = JsonDocument.Parse(response.RawJson);
                connected = json.RootElement.ValueKind == JsonValueKind.Object &&
                    (json.RootElement.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Object
                     || json.RootElement.TryGetProperty("choices", out _));
            }
            // The service answered with a business error about the test audio: address and key are working.
            else if (response.StatusCode is >= 400 and < 500 and not (401 or 403 or 404)) connected = true;
            if (!connected) AppLog.Write("SpeechTest", $"HTTP {response.StatusCode}: {response.RawJson[..Math.Min(400, response.RawJson.Length)]}");
        }
        catch (Exception error) when (error is AsrConfigurationException or HttpRequestException or OperationCanceledException
            or IOException or UnauthorizedAccessException or CryptographicException or JsonException or FormatException or ArgumentException)
        { AppLog.Write("SpeechTest", error); }
        finally { File.Delete(path); }
        RememberConnection(true, stamp, connected);
    }

    private static bool HasDraftKey(PasswordBox field)
    {
        using var value = field.SecurePassword;
        return value.Length != 0;
    }

    internal object ApplyWebEdit(string name, JsonElement value)
    {
        var companion = CompanionFields.Contains(name);
        if (!(companion || ServiceFields.Contains(name)))
            throw new InvalidOperationException("未知设置字段。");
        if (!SaveSettings.IsEnabled || companion && !CompanionOptions.IsEnabled)
            return ReadWebFlags();

        switch (FindName(name))
        {
            case PasswordBox key: key.Password = value.GetString() ?? ""; break;
            case TextBox text: text.Text = value.GetString() ?? ""; break;
            case CheckBox toggle: toggle.IsChecked = value.GetBoolean(); break;
            case ComboBox { IsEditable: true } editable: editable.Text = value.GetString() ?? ""; break;
            case ComboBox selection: selection.SelectedIndex = value.GetInt32() is 1 ? 1 : 0; break;
        }
        MarkChanged();
        return ReadWebFlags();
    }

    internal async Task RunWebActionAsync(string action)
    {
        if (action is "speech-usage" or "text-usage")
        {
            ShowUsage(action == "speech-usage" ? 1 : 2);
            return;
        }
        if (action == "open-data") { OpenSettingsLink(_vm.Paths.DataRoot); return; }
        if (action == "export-issue-log") { await ExportIssueLogAsync(); return; }
        if (action == "licenses" && File.Exists(LicensesPath))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe") { ArgumentList = { LicensesPath } });
            return;
        }
        if (_services.IsReviewOnly) return;
        if (action == "cancel-install") { _installCancellation?.Cancel(); return; }
        if (!SaveSettings.IsEnabled) return;
        var parts = action.Split(' ', 2);
        if (parts is [var kind, var version] && kind is "list-speech-models" or "list-text-models")
        {
            if (int.TryParse(version, out var revision))
                await FetchModelListAsync(kind == "list-speech-models", revision);
            return;
        }
        switch (action)
        {
            case "save":
                if (!HasUnsavedChanges) return;
                try { await SaveCurrentAsync(); }
                catch (ArgumentException error) { UiFeedback.Show(Notice, error.Message, StatusTone.Error); }
                break;
            case "cancel": DiscardChanges(); break;
            case "input-folder": InputBrowse_Click(this, new RoutedEventArgs()); break;
            case "output-folder": OutputBrowse_Click(this, new RoutedEventArgs()); break;
            case "ffmpeg-file": FfmpegBrowse_Click(this, new RoutedEventArgs()); break;
            case "model-file": ModelBrowse_Click(this, new RoutedEventArgs()); break;
            case "hotwords": await ManageHotwordsAsync(); break;
            case "clear-asr-key": await DeleteKeyAsync(); break;
            case "clear-text-key": await DeleteTextKeyAsync(); break;
            case "test": await TestTextFromFormAsync(); break;
            case "test-speech": await TestSpeechAsync(); break;
            case "install": await InstallComponentAsync(); break;
            case "clear-memories":
                if (ClearCompanionMemories.IsEnabled) await ConfirmClearCompanionAsync();
                break;
            case "ffmpeg-source": OpenSettingsLink("https://github.com/imageio/imageio-ffmpeg"); break;
            case "ffmpeg-build": OpenSettingsLink("https://www.gyan.dev/ffmpeg/builds/"); break;
            case "ffmpeg-license": OpenSettingsLink("https://www.gnu.org/licenses/gpl-3.0.html"); break;
            default: throw new InvalidOperationException("未知设置操作。");
        }
    }
}
