using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.Core.Assistant;
using Point = System.Windows.Point;
using UserControl = System.Windows.Controls.UserControl;

namespace MeetingAudioAgent.App.Views;

public partial class PipRig : UserControl
{
    private static readonly KeySpline EaseOut = new(0.2, 0, 0, 1);
    private readonly HashSet<(IAnimatable Target, DependencyProperty Property)> clocks = [];
    private const double RestArmAngle = 9;
    /// <summary>How far the eyes stay open at rest: fully, or half-lidded late at night.</summary>
    private double restEyes = 1;
    private bool concerned;

    public PipRig() => InitializeComponent();

    internal void Pose(PipFloatState state, bool animate, bool dockLeft, RecordingLevel level = default)
    {
        var quiet = state == PipFloatState.Quiet;
        var recording = state == PipFloatState.Recording;
        var ready = state == PipFloatState.Ready;
        var attention = state == PipFloatState.Attention;
        Move(Peek, TranslateTransform.XProperty, 0, animate && ready ? 320 : 0, from: dockLeft ? -32 : 32);
        Move(Tilt, RotateTransform.AngleProperty, attention ? -7 : 0, animate ? 260 : 0);
        Move(Nod, TranslateTransform.YProperty, state == PipFloatState.Processing ? 9 : 0, animate ? 240 : 0);
        Move(HeadsetPosition, TranslateTransform.YProperty, quiet ? -25 : 0, animate ? 280 : 0,
            from: animate && recording ? -25 : null);
        Move(Headset, OpacityProperty, quiet ? 0 : 1, animate ? 280 : 0, from: animate && recording ? 0.2 : null);
        Move(HeadsetLight, OpacityProperty, recording ? Brightness(level) : 0, animate ? 140 : 0, delay: recording ? 220 : 0);
        Move(BlinkScale, ScaleTransform.ScaleYProperty, quiet ? 0 : RestEyesFor(state), animate && quiet ? 210 : 0);
        Move(Brows, OpacityProperty, concerned && state is PipFloatState.Idle or PipFloatState.Attention ? 1 : 0, animate ? 220 : 0);
        Move(Body, OpacityProperty, quiet ? 0.55 : 1, animate && quiet ? 280 : 0);
        Move(BookLift, TranslateTransform.YProperty, ready ? -13 : 0, animate ? 260 : 0, delay: ready ? 100 : 0,
            from: ready && animate ? 0 : null);
        Move(Question, OpacityProperty, attention ? 1 : 0, animate ? 220 : 0);
        listening = false;
        if (!recording) SetMeetingLength(TimeSpan.Zero, animate);
        Look(null, false);
        ClearMark();
        ClearCompletion();
    }

    internal bool EyesClosed => BlinkScale.ScaleY == 0;
    /// <summary>Recolors the headset (unlockable outfits); the default is the coral brand color.</summary>
    internal void SetHeadsetColor(System.Windows.Media.Color color)
    {
        var brush = new System.Windows.Media.SolidColorBrush(color); brush.Freeze();
        foreach (var child in Headset.Children)
        {
            if (child is System.Windows.Shapes.Shape shape && shape.Name.Length == 0)
            {
                if (shape.Stroke is System.Windows.Media.SolidColorBrush) shape.Stroke = brush;
                if (shape.Fill is System.Windows.Media.SolidColorBrush) shape.Fill = brush;
            }
        }
    }

    internal void SetEyesClosed(bool closed) => BlinkScale.ScaleY = closed ? 0 : restEyes;

    private double RestEyesFor(PipFloatState state) => state == PipFloatState.Idle ? restEyes : 1;

    /// <summary>
    /// Quiet moods with no words: half-lidded eyes late at night while idle, and raised brows when
    /// follow-ups pile up. Applied on the next pose or blink, so they never interrupt a motion.
    /// </summary>
    internal void SetMood(bool drowsy, bool concernedNow, PipFloatState state, bool animate)
    {
        restEyes = drowsy ? 0.55 : 1;
        concerned = concernedNow;
        if (!EyesClosed) Move(BlinkScale, ScaleTransform.ScaleYProperty, RestEyesFor(state), animate ? 320 : 0);
        Move(Brows, OpacityProperty, concerned && state is PipFloatState.Idle or PipFloatState.Attention ? 1 : 0, animate ? 220 : 0);
    }

    internal bool Drowsy => restEyes < 1;
    private bool listening;
    internal bool Listening => listening;

    /// <summary>Long meetings show on the character: lines fill the notebook after an hour, the headset slips after two.</summary>
    internal void SetMeetingLength(TimeSpan elapsed, bool animate)
    {
        Move(NotebookLines, OpacityProperty, elapsed >= TimeSpan.FromHours(1) ? 1 : 0, animate ? 400 : 0);
        Move(HeadsetTilt, RotateTransform.AngleProperty, elapsed >= TimeSpan.FromHours(2) ? 6 : 0, animate ? 500 : 0);
    }

    /// <summary>Head tilted and eyes to the side: nothing has been heard for a while during a recording.</summary>
    internal void SetListening(bool on, bool animate)
    {
        if (listening == on) return;
        listening = on;
        Move(Tilt, RotateTransform.AngleProperty, on ? 10 : 0, animate ? 320 : 0);
        Move(Gaze, TranslateTransform.XProperty, on ? 5 : 0, animate ? 320 : 0);
    }

    /// <summary>Morning stretch: arms wide and a small rise, once a day.</summary>
    internal void Stretch(bool animate)
    {
        if (!animate) return;
        Move(LeftArm, RotateTransform.AngleProperty, -32, 420, pulse: true);
        Move(RightArm, RotateTransform.AngleProperty, 32, 420, pulse: true);
        Move(Nod, TranslateTransform.YProperty, -8, 420, pulse: true, from: 0);
    }

    /// <summary>A short wave with the right arm, used once when the day ends.</summary>
    internal void Wave(bool animate)
    {
        if (!animate || !IsVisible) return;
        var wave = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        double[] angles = [RestArmAngle, 34, 14, 34, 14, RestArmAngle];
        for (var i = 0; i < angles.Length; i++)
            wave.KeyFrames.Add(new SplineDoubleKeyFrame(angles[i], KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(i * 180)), EaseOut));
        clocks.Add((RightArm, RotateTransform.AngleProperty));
        RightArm.BeginAnimation(RotateTransform.AngleProperty, wave);
    }

    /// <summary>The notebook turns a page: on the first day of each month.</summary>
    internal void FlipPage(bool animate)
    {
        if (!animate) return;
        Move(BookLift, TranslateTransform.YProperty, -10, 260, pulse: true, from: 0);
        Move(BookFlash, OpacityProperty, 0.7, 260, pulse: true, from: 0);
    }

    /// <summary>Notebook cover: plain (default), grid print, or leather with stitching.</summary>
    internal void SetCover(string key)
    {
        CoverGrid.Visibility = key == "grid" ? Visibility.Visible : Visibility.Collapsed;
        CoverStitch.Visibility = key == "leather" ? Visibility.Visible : Visibility.Collapsed;
        Cover.Fill = Frozen(key switch { "grid" => "#4A5568", "leather" => "#7A4E2D", _ => "#3A4556" });
        CoverBand.Fill = Frozen(key switch { "leather" => "#8E5D38", _ => "#4E5969" });
    }

    internal string CoverKey => CoverStitch.Visibility == Visibility.Visible ? "leather" : CoverGrid.Visibility == Visibility.Visible ? "grid" : "plain";

    private static SolidColorBrush Frozen(string color)
    {
        var brush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
    internal bool Concerned => Brows.Opacity > 0;

    /// <summary>One small nod, used when every due follow-up has been cleared.</summary>
    internal void NodOnce(bool animate)
    {
        if (animate) Move(Nod, TranslateTransform.YProperty, 10, 220, pulse: true, from: 0);
    }

    /// <summary>Shows the seasonal accessories for the day; they never change the character's colors.</summary>
    internal void SetAccessories(PipAccessory accessories)
    {
        Scarf.Visibility = accessories.HasFlag(PipAccessory.Scarf) ? Visibility.Visible : Visibility.Collapsed;
        Hat.Visibility = accessories.HasFlag(PipAccessory.Hat) ? Visibility.Visible : Visibility.Collapsed;
        PartyHat.Visibility = accessories.HasFlag(PipAccessory.PartyHat) ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void SetLevel(RecordingLevel level)
    {
        var opacity = Brightness(level);
        if (!Equals(HeadsetLight.GetAnimationBaseValue(OpacityProperty), opacity))
            Move(HeadsetLight, OpacityProperty, opacity, 200, delay: HeadsetPosition.Y < -0.25 ? 100 : 0);
    }

    private static double Brightness(RecordingLevel level) => level switch { RecordingLevel.High => 1, RecordingLevel.Medium => 0.62, _ => 0.28 };

    internal void RevealBubble(UIElement bubble, bool animate) => Move(bubble, OpacityProperty, 1, animate ? 180 : 0, from: 0, delay: 200);

    internal void Look(Point? point, bool animate)
    {
        var delta = point is { } cursor ? cursor - new Point(128, 118) : default;
        if (delta.Length > 46) delta *= 46 / delta.Length;
        // The master has the pupils +3/+5 from the eye centers. Keep the moving gaze inside the eyes.
        var x = point is null ? 0 : Math.Round(delta.X / 11.5) - 3;
        var y = point is null ? 0 : Math.Round(delta.Y / 11.5) - 5;
        if (!Equals(Gaze.GetAnimationBaseValue(TranslateTransform.XProperty), x))
            Move(Gaze, TranslateTransform.XProperty, x, animate ? 160 : 0);
        if (!Equals(Gaze.GetAnimationBaseValue(TranslateTransform.YProperty), y))
            Move(Gaze, TranslateTransform.YProperty, y, animate ? 160 : 0);
    }

    internal void Jot(bool animate)
    {
        if (animate)
        {
            Move(Nod, TranslateTransform.YProperty, 9, 170, pulse: true, from: 0);
            Move(BookFlash, OpacityProperty, 0.56, 150, pulse: true, from: 0);
            Move(CountRise, TranslateTransform.YProperty, -39, 340, from: 0);
        }
        Move(Count, OpacityProperty, 1, animate ? 174 : 0, pulse: animate, from: 0);
    }

    internal void ClearMark()
    {
        Move(BookFlash, OpacityProperty, 0);
        Move(Count, OpacityProperty, 0);
        Move(CountRise, TranslateTransform.YProperty, 0);
    }

    internal void Celebrate(bool animate)
    {
        if (animate)
        {
            Move(LeftArm, RotateTransform.AngleProperty, 8, 200, pulse: true);
            Move(RightArm, RotateTransform.AngleProperty, -8, 200, pulse: true);
        }
        Move(Badge, OpacityProperty, 1, animate ? 180 : 0, delay: 100);
    }

    internal void ClearCompletion()
    {
        Move(LeftArm, RotateTransform.AngleProperty, -RestArmAngle);
        Move(RightArm, RotateTransform.AngleProperty, RestArmAngle);
        Move(Badge, OpacityProperty, 0);
    }

    internal void Stop()
    {
        foreach (var (target, property) in clocks) target.BeginAnimation(property, null);
        clocks.Clear();
    }

    private void Move(DependencyObject target, DependencyProperty property, double to, int duration = 0,
        bool pulse = false, double? from = null, int delay = 0)
    {
        var value = from ?? (double)target.GetValue(property);
        var animatable = (IAnimatable)target;
        if (clocks.Remove((animatable, property))) animatable.BeginAnimation(property, null);
        if (!pulse) target.SetValue(property, to);
        if (duration == 0 || !IsVisible || value == to) return;

        var motion = new DoubleAnimationUsingKeyFrames { AutoReverse = pulse, FillBehavior = FillBehavior.Stop };
        motion.KeyFrames.Add(new DiscreteDoubleKeyFrame(value, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        if (delay > 0) motion.KeyFrames.Add(new DiscreteDoubleKeyFrame(value, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay))));
        motion.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay + duration)), EaseOut));
        clocks.Add((animatable, property));
        animatable.BeginAnimation(property, motion);
    }
}
