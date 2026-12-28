using System.Windows;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.App.Views;

public partial class SettingsView
{
    private sealed class ModelListState
    {
        public IReadOnlyList<string> Options { get; set; } = [];
        public IReadOnlyList<string> Labels { get; set; } = [];
        public string Message { get; set; } = "";
        public StatusTone Tone { get; set; }
        public int Revision { get; set; }
        public CancellationTokenSource? Request { get; set; }

        public object ToWebState() => new
        {
            options = Options,
            labels = Labels,
            message = Message,
            tone = Tone switch { StatusTone.Success => "ok", StatusTone.Error => "error", _ => "" },
            revision = Revision,
            loading = Request is not null
        };
    }

    private readonly ModelListState _speechModelList = new();
    private readonly ModelListState _textModelList = new();
#if UI_TESTS
    internal ApiModelCatalog? ModelCatalogForCheck { get; set; }
#endif

    private ModelListState ModelList(bool speech) => speech ? _speechModelList : _textModelList;

    private void UpdateModelListActions(bool canEdit)
    {
        FetchSpeechModels.IsEnabled = canEdit && _speechModelList.Request is null;
        FetchTextModels.IsEnabled = canEdit && _textModelList.Request is null;
    }

    private void ModelListInputChanged(bool speech)
    {
        if (!_loading && _vm is not null) ResetModelList(speech);
    }

    private void ResetModelList(bool speech)
    {
        var list = ModelList(speech);
        var previousRequest = list.Request;
        list.Request = null;
        previousRequest?.Cancel();
        ShowModelList(speech, [], "", StatusTone.Info);
    }

    private sealed record ModelOption(string Id, string Label)
    {
        public override string ToString() => Id;
    }

    private static string ChoiceLabel(TextModelChoice choice)
    {
        var source = choice.Source switch
        {
            TextModelSource.Directory => "账号目录",
            TextModelSource.Inference => "上次推理返回文字",
            TextModelSource.ConnectionTest => "上次连接测试通过",
            TextModelSource.Backup => "已配置备用，未验证",
            _ => "已配置，未验证"
        };
        var time = choice.ObservedUtc is { } at ? $" {at.ToLocalTime():yyyy-MM-dd HH:mm}" : "";
        return $"{choice.Id} · {source}{time}";
    }

    private void ShowModelList(bool speech, IReadOnlyList<string> options, string message, StatusTone tone,
        IReadOnlyList<string>? labels = null)
    {
        var list = ModelList(speech);
        list.Options = options;
        list.Labels = labels ?? [];
        list.Message = message;
        list.Tone = tone;
        list.Revision++;

        var field = speech ? AsrModel : TextApiModel;
        if (!ReferenceEquals(field.ItemsSource, options))
        {
            var draft = field.Text;
            var wasLoading = _loading;
            _loading = true;
            try
            {
                field.IsDropDownOpen = false;
                field.ItemsSource = null;
                field.DisplayMemberPath = labels is null ? "" : nameof(ModelOption.Label);
                System.Windows.Controls.TextSearch.SetTextPath(field, labels is null ? "" : nameof(ModelOption.Id));
                field.ItemsSource = labels is null ? options : options.Zip(labels, (id, label) => new ModelOption(id, label)).ToArray();
                field.SelectedIndex = -1;
                if (field.Text != draft) field.Text = draft;
            }
            finally { _loading = wasLoading; }
        }

        var status = speech ? SpeechModelStatus : TextModelStatus;
        status.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        UiFeedback.Show(status, message, tone);
        UpdateModelListActions(SaveSettings.IsEnabled);
        WebFormChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task FetchModelListAsync(bool speech, int? expectedRevision = null)
    {
        var list = ModelList(speech);
        if (_services is not { IsReviewOnly: false } || !SaveSettings.IsEnabled ||
            list.Request is not null || expectedRevision is { } revision && revision != list.Revision) return;

        using var request = new CancellationTokenSource();
        list.Request = request;
        ShowModelList(speech, [], "正在获取模型列表…", StatusTone.Info);
        IReadOnlyList<string> options = [];
        IReadOnlyList<string>? labels = null;
        var message = "";
        var tone = StatusTone.Info;
        try
        {
            var catalog =
#if UI_TESTS
                ModelCatalogForCheck ??
#endif
                new ApiModelCatalog(_vm.Settings, _vm.SettingsService);
            if (speech)
            {
                options = await catalog.ListSpeechModelsAsync(ApiBaseUrl.Text, Workspace.Text, ApiKey.Password, request.Token);
                message = options.Count == 0 ? "服务未返回可用模型，可手动输入。" : $"已获取 {options.Count} 个模型，可从下拉列表选择。";
                tone = options.Count == 0 ? StatusTone.Info : StatusTone.Success;
            }
            else
            {
                var previous = IsTextConnectionDraft() ? null : LastCheck(false, ConnectionStamp(false), false)?.LastSuccess;
                var result = await catalog.DiscoverTextModelsAsync(TextApiBaseUrl.Text, TextApiKey.Password, request.Token, previous);
                options = result.Models.Select(x => x.Id).ToArray();
                labels = result.Models.Select(ChoiceLabel).ToArray();
                message = result.DirectoryProblem is null
                    ? $"已读取账号目录的 {options.Count} 个模型。本次未验证推理或纪要生成。"
                    : result.DirectoryProblem + (options.Count == 0
                        ? "当前服务和密钥暂无本地候选。"
                        : $"下拉列表为当前服务和密钥的 {options.Count} 条本地记录。") + "本次未发送推理请求。";
                tone = result.DirectoryProblem is null ? StatusTone.Success : options.Count == 0 ? StatusTone.Error : StatusTone.Info;
            }
        }
        catch (ApiModelCatalogException error)
        {
            message = error.Message;
            tone = StatusTone.Error;
        }
        catch (OperationCanceledException)
        {
            message = "获取模型列表超时，可重试或手动输入。";
            tone = StatusTone.Error;
        }
        finally
        {
            if (ReferenceEquals(list.Request, request))
            {
                list.Request = null;
                ShowModelList(speech, options, message, tone, labels);
            }
        }
    }

    private (string Scope, TextServicePause Pause)? CurrentTextPause()
    {
        if (_services is not { IsReviewOnly: false } || _vm is null || HasDraftKey(TextApiKey)) return null;
        var history = TextServiceHistory.For(_vm.SettingsService);
        if (!history.HasPauses) return null;
        try
        {
            if (TextApiEndpoint.Resolve(TextApiBaseUrl.Text) != TextApiEndpoint.Resolve(_vm.Settings.TextApiBaseUrl)) return null;
        }
        catch (ArgumentException) { return null; }
        var scope = TextServiceHistory.SavedScope(_vm.SettingsService, TextApiBaseUrl.Text);
        return scope is not null && history.Paused(scope) is { } pause ? (scope, pause) : null;
    }

    internal bool TextRequestsPaused => CurrentTextPause() is not null;
    internal string? TextPauseReason => CurrentTextPause() is { Pause: var pause }
        ? $"文字请求已暂停 · {(pause.PaymentRequired ? "余额或额度不足" : "额度已用尽")}（HTTP {pause.HttpStatus}）{pause.ResetHint}".TrimEnd('。')
        : null;

    internal Task ResumeTextRequestsAsync()
    {
        if (!SaveSettings.IsEnabled || CurrentTextPause() is not { } current) return Task.CompletedTask;
        var history = TextServiceHistory.For(_vm.SettingsService);
        var resumed = history.Resume(current.Scope, current.Pause);
        var message = !resumed ? "文字服务状态已变化，请刷新后再试。"
            : "已恢复当前文字服务的新请求，未发送连接测试或重发失败项。" + (history.SessionOnly ? "状态未能写入磁盘，仅本次运行有效。" : "");
        UiFeedback.Show(Notice, message, resumed && !history.SessionOnly ? StatusTone.Success : StatusTone.Warning);
        UpdateActionAvailability();
        WebFormChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    private async void ResumeTextRequests_Click(object sender, RoutedEventArgs e) => await _run(ResumeTextRequestsAsync);

    private async void FetchSpeechModels_Click(object sender, RoutedEventArgs e) =>
        await _run(() => FetchModelListAsync(speech: true));

    private async void FetchTextModels_Click(object sender, RoutedEventArgs e) =>
        await _run(() => FetchModelListAsync(speech: false));
}
