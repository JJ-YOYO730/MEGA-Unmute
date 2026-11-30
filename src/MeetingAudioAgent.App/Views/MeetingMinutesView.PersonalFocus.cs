using System.Windows;
using System.Windows.Controls;
using MeetingAudioAgent.Core.Assistant;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App.Views;

public partial class MeetingMinutesView
{
    private CancellationTokenSource? _focusRequest;
    private (Guid Version, string Source)? _focusKey;
    private IReadOnlyList<PersonalFocusItem> _focusItems = [];

    private void UpdatePersonalFocus()
    {
        if (!ReadingPane.IsVisible || _editor is not null || _services is not { } services
            || _detail is not { CurrentVersion: { } version } detail || _preview?.Id != version.Id)
        {
            _focusRequest?.Cancel();
            _focusRequest = null;
            _focusKey = null;
            RenderPersonalFocus([]);
            return;
        }

        var key = (version.Id, detail.Source.InputVersion);
        if (_focusKey == key && _focusRequest is not null) return;
        _focusRequest?.Cancel();
        if (_focusKey != key) RenderPersonalFocus([]);
        _focusKey = key;
        var request = _focusRequest = new CancellationTokenSource();
        _ = ReadPersonalFocusAsync(services.Profiles, detail, request);
    }

    private async Task ReadPersonalFocusAsync(ProfileService profile, Core.Meetings.MeetingDetail detail, CancellationTokenSource request)
    {
        try
        {
            var items = await Task.Run(async () =>
            {
                var focus = await profile.GetMinutesFocusAsync(request.Token).ConfigureAwait(false);
                return focus.ForMeeting(detail);
            }, request.Token);
            if (ReferenceEquals(_focusRequest, request) && !request.IsCancellationRequested) RenderPersonalFocus(items);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException
            or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            if (ReferenceEquals(_focusRequest, request)) RenderPersonalFocus([]);
        }
        finally
        {
            if (ReferenceEquals(_focusRequest, request)) _focusRequest = null;
            request.Dispose();
        }
    }

    private void RenderPersonalFocus(IReadOnlyList<PersonalFocusItem> items)
    {
        if (_focusItems.SequenceEqual(items)) return;
        _focusItems = items;
        PersonalFocusRows.Children.Clear();
        PersonalFocusCard.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var id = _detail?.Meeting.Id;
        foreach (var item in items)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6), LastChildFill = true };
            if (id is { } meeting && item.LineId is { } line)
            {
                var source = new Button { Content = "查看原文", VerticalAlignment = VerticalAlignment.Top };
                source.SetResourceReference(StyleProperty, "Quiet");
                DockPanel.SetDock(source, Dock.Right);
                source.Click += async (_, _) =>
                {
                    if (Window.GetWindow(this) is MainWindow main) await _run(() => main.OpenTranscriptAtAsync(meeting, line));
                };
                row.Children.Add(source);
            }
            var label = item.Due is { Length: > 0 } due ? $"{item.Label} · {due}" : item.Label;
            var text = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
                LineHeight = 22, MaxHeight = 44, ToolTip = item.Text
            };
            text.Inlines.Add(new System.Windows.Documents.Run(label) { FontWeight = FontWeights.SemiBold });
            text.Inlines.Add(new System.Windows.Documents.Run("  " + item.Text));
            row.Children.Add(text);
            PersonalFocusRows.Children.Add(row);
        }
    }
}
