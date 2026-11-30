using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using Brush = System.Windows.Media.Brush;

namespace MeetingAudioAgent.App.Views;

public sealed class RecordingWaveform : FrameworkElement
{
    public static readonly DependencyProperty FillProperty = Shape.FillProperty.AddOwner(typeof(RecordingWaveform),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush? Fill
    {
        get => (Brush?)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public bool FadeHistory { get; set; }

    private readonly float[] _levels = new float[36];
    private int _next;
    internal bool IsLive { get; private set; }
    internal bool HasSignal => Array.Exists(_levels, level => level > 0);

    internal void SetLive(bool live)
    {
        if (IsLive == live) return;
        IsLive = live;
        if (live) return;
        Array.Clear(_levels);
        _next = 0;
        InvalidateVisual();
    }

    internal void AddPeak(int peak)
    {
        _levels[_next] = MathF.Sqrt(peak / 32768f);
        _next = (_next + 1) % _levels.Length;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Fill is not { } brush) return;
        var count = Math.Min(_levels.Length, (int)(ActualWidth / 3));
        for (var i = 0; i < count; i++)
        {
            var level = _levels[(_next + _levels.Length - count + i) % _levels.Length];
            var height = 2 + level * (ActualHeight - 4);
            var x = Math.Round((i + 0.5) * ActualWidth / count) - 0.5;
            if (FadeHistory) drawingContext.PushOpacity(0.35 + 0.65 * (i + 1) / count);
            drawingContext.DrawRoundedRectangle(brush, null, new Rect(x, (ActualHeight - height) / 2, 1, height), 0.5, 0.5);
            if (FadeHistory) drawingContext.Pop();
        }
    }
}
