using System.Windows;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.App.Views;

public partial class SettingsView
{
    private sealed class ModelListState
    {
        public IReadOnlyList<string> Options { get; set; } = [];
        public string Message { get; set; } = "";
        public StatusTone Tone { get; set; }
        public int Revision { get; set; }
        public CancellationTokenSource? Request { get; set; }

        public object ToWebState() => new
        {
            options = Options,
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

    private void ShowModelList(bool speech, IReadOnlyList<string> options, string message, StatusTone tone)
    {
        var list = ModelList(speech);
        list.Options = options;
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
                field.ItemsSource = options;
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
        var message = "";
        var tone = StatusTone.Info;
        try
        {
            var catalog =
#if UI_TESTS
                ModelCatalogForCheck ??
#endif
                new ApiModelCatalog(_vm.Settings, _vm.SettingsService);
            options = speech
                ? await catalog.ListSpeechModelsAsync(ApiBaseUrl.Text, Workspace.Text, ApiKey.Password, request.Token)
                : await catalog.ListTextModelsAsync(TextApiBaseUrl.Text, TextApiKey.Password, request.Token);
            message = options.Count == 0 ? "服务未返回可用模型，可手动输入。" : $"已获取 {options.Count} 个模型，可从下拉列表选择。";
            tone = options.Count == 0 ? StatusTone.Info : StatusTone.Success;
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
                ShowModelList(speech, options, message, tone);
            }
        }
    }

    private async void FetchSpeechModels_Click(object sender, RoutedEventArgs e) =>
        await _run(() => FetchModelListAsync(speech: true));

    private async void FetchTextModels_Click(object sender, RoutedEventArgs e) =>
        await _run(() => FetchModelListAsync(speech: false));
}
