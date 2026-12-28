using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MeetingAudioAgent.Core.Assistant;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace MeetingAudioAgent.App.Views;

internal sealed record CommandPaletteText(string Text, string Query);

internal sealed record CommandPaletteItem(string Group, string Title, string Description, Func<Task> Execute,
    Guid? MeetingId = null, AppPage? Page = null, string? Key = null)
{
    public bool IsActionable { get; init; } = true;
    internal string Query { get; init; } = "";
    internal string? Question { get; init; }
    internal string? Recall { get; init; }
    public CommandPaletteText TitleText => new(Title, Query);
    public CommandPaletteText DescriptionText => new(Description, Query);
}

public partial class CommandPaletteWindow : Window
{
    private readonly Func<string, IEnumerable<CommandPaletteItem>> _search;
    private readonly Func<CommandPaletteItem, Task> _execute;
    internal IReadOnlyList<CommandPaletteItem> Entries { get; private set; } = [];
    internal bool RestoreOwnerFocus { get; private set; }

    internal CommandPaletteWindow(Window owner, Func<string, IEnumerable<CommandPaletteItem>> search,
        Func<CommandPaletteItem, Task> execute, Func<string, CancellationToken, Task<FollowUpAnswer?>> ask,
        Func<FollowUpEvidence, Task> openEvidence, Action openSettings, Func<bool>? offerTextSetup = null)
    {
        _search = search;
        _execute = execute;
        _ask = ask;
        _openQuestionEvidence = openEvidence;
        _openQuestionSettings = openSettings;
        _offerTextSetup = offerTextSetup;
        InitializeComponent();
        Loaded += AnimateEntrance;
        Closed += (_, _) => CancelQuestion();
        Owner = owner;
        Width = Math.Min(608, owner.ActualWidth - 32);
        var offset = Math.Clamp(owner.ActualHeight * 0.11, 30, 80);
        MaxHeight = Math.Min(562, owner.ActualHeight - offset - 20);
        Left = owner.Left + (owner.ActualWidth - Width) / 2;
        Top = owner.Top + offset;
        RefreshEntries();
    }

    private void AnimateEntrance(object sender, RoutedEventArgs e)
    {
        if (FindResource("Motion.Enabled") is not true) return;
        DoubleAnimationUsingKeyFrames Animate(double from) => new() { FillBehavior = FillBehavior.Stop, KeyFrames =
        {
            new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)),
            new SplineDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160)), new KeySpline(0.2, 0, 0, 1))
        } };
        PaletteSurface.BeginAnimation(OpacityProperty, Animate(0));
        PaletteScale.BeginAnimation(ScaleTransform.ScaleXProperty, Animate(0.98));
        PaletteScale.BeginAnimation(ScaleTransform.ScaleYProperty, Animate(0.98));
    }

    internal void FocusQuery()
    {
        Activate();
        Query.Focus();
    }

    internal void RefreshEntries(bool preserveSelection = false)
    {
        var previous = preserveSelection ? Results.SelectedItem as CommandPaletteItem : null;
        var query = Query.Text.Trim();
        var entries = _search(query).Select(item => item with { Query = query }).ToArray();
        Entries = entries;
        var view = CollectionViewSource.GetDefaultView(Entries);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(CommandPaletteItem.Group)));
        Results.ItemsSource = view;
        NoResults.Visibility = Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Select(previous is null ? 0 : Math.Max(0, Array.FindIndex(entries, item =>
            item.Group == previous.Group && item.Key == previous.Key && item.Page == previous.Page && item.MeetingId == previous.MeetingId)));
    }

    private void Query_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (NoResults is null) return;
        CancelQuestion();
        ShowPaletteResults();
        RefreshEntries();
    }

    private void Select(int index)
    {
        if (Entries.Count == 0) return;
        var direction = index < Results.SelectedIndex ? -1 : 1;
        for (var i = 0; i < Entries.Count; i++, index += direction)
        {
            var next = (index + Entries.Count) % Entries.Count;
            if (next < 0) next += Entries.Count;
            if (!Entries[next].IsActionable) continue;
            Results.SelectedIndex = next;
            Results.ScrollIntoView(Results.SelectedItem);
            return;
        }
        Results.SelectedIndex = -1;
    }

    private void Palette_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            if (!e.IsRepeat) { FocusQuery(); Query.SelectAll(); }
        }
        else if (e.Key == Key.Enter && DismissButton.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            HandleKey(Key.Escape);
        }
        else if (QuestionPanel.IsVisible && QuestionPanel.IsKeyboardFocusWithin && e.Key != Key.Escape) return;
        else e.Handled = HandleKey(e.Key);
    }

    internal bool HandleKey(Key key)
    {
        switch (key)
        {
            case Key.Escape:
                if (QuestionPanel.Visibility == Visibility.Visible) { CancelQuestion(); ShowPaletteResults(); FocusQuery(); }
                else Dismiss();
                return true;
            case Key.Down:
                if (QuestionPanel.Visibility != Visibility.Visible) { Query.Focus(); Select(Results.SelectedIndex + 1); }
                return true;
            case Key.Up:
                if (QuestionPanel.Visibility != Visibility.Visible) { Query.Focus(); Select(Results.SelectedIndex - 1); }
                return true;
            case Key.Enter when !QuestionPanel.IsVisible:
                if (Results.SelectedItem is CommandPaletteItem { Question: { } question }) _ = AskAsync(question);
                else if (Results.SelectedItem is CommandPaletteItem item) Execute(item);
                return true;
            default: return false;
        }
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e) => HandleKey(Key.Escape);

    private void Dismiss()
    {
        RestoreOwnerFocus = true;
        Close();
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (IsVisible && !IsActive) Close();
        }));
    }

    private void Results_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(Results, source) is not ListBoxItem { DataContext: CommandPaletteItem item }) return;
        e.Handled = true;
        if (item.Question is not null) { Results.SelectedItem = item; FocusQuery(); }
        else Execute(item);
    }

    private async void Execute(CommandPaletteItem item)
    {
        // A pending/error row is a live status announcement, never a command.
        if (!item.IsActionable || !Entries.Any(current => ReferenceEquals(current, item))) return;
        if (item.Recall is { } query)
        {
            Query.Text = query;
            FocusQuery();
            Query.SelectAll();
            return;
        }
        Close();
        await _execute(item);
    }

    public static readonly DependencyProperty HighlightProperty = DependencyProperty.RegisterAttached(
        "Highlight", typeof(CommandPaletteText), typeof(CommandPaletteWindow), new PropertyMetadata(null, OnHighlightChanged));

    public static object? GetHighlight(DependencyObject element) => element.GetValue(HighlightProperty);
    public static void SetHighlight(DependencyObject element, object? value) => element.SetValue(HighlightProperty, value);

    private static void OnHighlightChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not TextBlock block) return;
        block.Inlines.Clear();
        if (e.NewValue is not CommandPaletteText { Text: var text, Query: var query }) return;
        var position = 0;
        while (query.Length > 0 && text.IndexOf(query, position, StringComparison.OrdinalIgnoreCase) is var match && match >= 0)
        {
            if (match > position) block.Inlines.Add(new Run(text[position..match]));
            position = match + query.Length;
            block.Inlines.Add(new Bold(new Run(text[match..position])));
        }
        if (position < text.Length) block.Inlines.Add(new Run(text[position..]));
    }
}
