using System.Windows;
using System.Windows.Threading;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Views;

public partial class EstimatedProgressView : System.Windows.Controls.UserControl
{
    public static readonly DependencyProperty EstimateProperty = DependencyProperty.Register(nameof(Estimate),
        typeof(ProcessingEstimate), typeof(EstimatedProgressView),
        new PropertyMetadata(null, (owner, _) => ((EstimatedProgressView)owner).Refresh()));

    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };

    public EstimatedProgressView()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => RenderEstimate();
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) => _timer.Stop();
        IsVisibleChanged += (_, _) => UpdateTimer();
        Visibility = Visibility.Collapsed;
    }

    public ProcessingEstimate? Estimate
    {
        get => (ProcessingEstimate?)GetValue(EstimateProperty);
        set => SetValue(EstimateProperty, value);
    }

    private void Refresh()
    {
        Visibility = Estimate is null ? Visibility.Collapsed : Visibility.Visible;
        ToolTip = Estimate is { } estimate ? estimate.Stage + " · 根据已完成阶段与等待时间估算" : null;
        RenderEstimate();
        UpdateTimer();
    }

    private void RenderEstimate()
    {
        if (Estimate is not { } estimate) return;
        var percent = estimate.PercentAt(DateTimeOffset.UtcNow);
        EstimateLabel.Text = $"预计 {percent}%";
        EstimateBar.Value = percent;
    }

    private void UpdateTimer()
    {
        _timer.IsEnabled = IsLoaded && IsVisible && Estimate is { StartedAtUtc: not null, ExpectedSeconds: > 0 };
    }
}
