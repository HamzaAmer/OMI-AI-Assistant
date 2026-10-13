using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Jarvis.Shell;

namespace Jarvis.Desktop;

/// <summary>
/// The JARVIS core: an original layered orb that shows what the runtime is doing. It is presentation only (it reflects a state and
/// never implies that anything finished). Every layer is bitmap-cached and animated through its transform at a low frame rate, and
/// nothing runs while the orb is hidden, minimized or under reduced motion, so an idle orb costs almost nothing.
/// </summary>
public sealed class OrbControl : Viewbox
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State), typeof(OrbState), typeof(OrbControl), new PropertyMetadata(OrbState.Idle, (d, _) => ((OrbControl)d).Apply()));

    public static readonly DependencyProperty ReducedProperty = DependencyProperty.Register(
        nameof(Reduced), typeof(bool), typeof(OrbControl), new PropertyMetadata(false, (d, _) => ((OrbControl)d).Apply()));

    public static readonly DependencyProperty PausedProperty = DependencyProperty.Register(
        nameof(Paused), typeof(bool), typeof(OrbControl), new PropertyMetadata(false, (d, _) => ((OrbControl)d).Apply()));

    private readonly Ellipse _halo = new() { Width = 200, Height = 200 };
    private readonly Ellipse _ringOuter = new() { Width = 176, Height = 176, StrokeThickness = 1.5 };
    private readonly Ellipse _ringMiddle = new() { Width = 142, Height = 142, StrokeThickness = 2, StrokeDashArray = [2, 5] };
    private readonly Ellipse _ringInner = new() { Width = 108, Height = 108, StrokeThickness = 1.5, StrokeDashArray = [8, 6] };
    private readonly Ellipse _core = new() { Width = 70, Height = 70 };
    private readonly RotateTransform _spinMiddle = new(0, 71, 71);
    private readonly RotateTransform _spinInner = new(0, 54, 54);
    private readonly ScaleTransform _breathe = new(1, 1, 35, 35);
    private readonly SolidColorBrush _color = new(Colors.Cyan);

    public OrbControl()
    {
        var canvas = new Canvas { Width = 200, Height = 200 };
        Place(canvas, _halo, 0, 0);
        Place(canvas, _ringOuter, 12, 12);
        Place(canvas, _ringMiddle, 29, 29);
        Place(canvas, _ringInner, 46, 46);
        Place(canvas, _core, 65, 65);
        _ringOuter.Stroke = _color;
        _ringMiddle.Stroke = _color;
        _ringInner.Stroke = _color;
        _ringMiddle.RenderTransform = _spinMiddle;
        _ringInner.RenderTransform = _spinInner;
        _core.RenderTransform = _breathe;
        foreach (var layer in new[] { _halo, _ringOuter, _ringMiddle, _ringInner, _core })
        {
            // Rendered once and composed: a rotating or scaling layer never re-tessellates its dashes or gradient.
            layer.CacheMode = new BitmapCache(1.5);
            layer.IsHitTestVisible = false;
        }

        Child = canvas;
        Stretch = Stretch.Uniform;
        IsVisibleChanged += (_, _) => Apply();
        Apply();
    }

    public OrbState State
    {
        get => (OrbState)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public bool Reduced
    {
        get => (bool)GetValue(ReducedProperty);
        set => SetValue(ReducedProperty, value);
    }

    /// <summary>True while the window is minimized or hidden: no animation runs at all.</summary>
    public bool Paused
    {
        get => (bool)GetValue(PausedProperty);
        set => SetValue(PausedProperty, value);
    }

    private static void Place(Canvas canvas, UIElement element, double left, double top)
    {
        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
        canvas.Children.Add(element);
    }

    private static Color ColorOf(OrbState state) => state switch
    {
        OrbState.Thinking => Color.FromRgb(0x5A, 0xA8, 0xFF),
        OrbState.Executing => Color.FromRgb(0x4A, 0xF0, 0xD0),
        OrbState.WaitingApproval => Color.FromRgb(0xFF, 0xB5, 0x47),
        OrbState.Error => Color.FromRgb(0xFF, 0x5C, 0x70),
        OrbState.Offline => Color.FromRgb(0x4A, 0x55, 0x68),
        OrbState.Listening or OrbState.Transcribing or OrbState.Speaking => Color.FromRgb(0xA8, 0x8B, 0xFF),
        _ => Color.FromRgb(0x3D, 0xD6, 0xFF),
    };

    private static DoubleAnimation Slow(double from, double to, double seconds, int frameRate, bool autoReverse = true, RepeatBehavior? repeat = null)
    {
        var animation = new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
        {
            AutoReverse = autoReverse,
            RepeatBehavior = repeat ?? RepeatBehavior.Forever,
            EasingFunction = autoReverse ? new SineEase() : null,
        };
        Timeline.SetDesiredFrameRate(animation, frameRate);
        return animation;
    }

    private void Apply()
    {
        var state = State;
        var color = ColorOf(state);
        _color.Color = color;
        var dim = state == OrbState.Offline;
        _halo.Fill = new RadialGradientBrush(
            [new GradientStop(Color.FromArgb(dim ? (byte)18 : (byte)60, color.R, color.G, color.B), 0.45), new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1)]);
        _core.Fill = new RadialGradientBrush(
            [new GradientStop(Color.FromArgb(255, 255, 255, 255), 0), new GradientStop(color, 0.55), new GradientStop(Color.FromArgb(200, color.R, color.G, color.B), 1)]);
        _ringMiddle.Opacity = dim ? 0.2 : 0.7;
        _ringInner.Opacity = dim ? 0.2 : 0.8;
        _core.Opacity = dim ? 0.45 : 1;

        // A new state starts clean. Nothing animates while hidden, minimized, offline or under reduced motion.
        _spinMiddle.BeginAnimation(RotateTransform.AngleProperty, null);
        _spinInner.BeginAnimation(RotateTransform.AngleProperty, null);
        _breathe.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _breathe.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _ringOuter.BeginAnimation(OpacityProperty, null);
        _ringOuter.Opacity = dim ? 0.25 : 0.55;
        if (Reduced || Paused || dim || !IsVisible)
        {
            return;
        }

        switch (state)
        {
            case OrbState.Thinking:
                Breathe(1.1, 20);
                Spin(3.0, 24);
                break;
            case OrbState.Executing:
                Breathe(0.7, 24);
                Spin(1.6, 30);
                break;
            case OrbState.WaitingApproval:
                Breathe(1.6, 15);
                _ringOuter.BeginAnimation(OpacityProperty, Slow(0.25, 1, 0.9, 15));
                break;
            case OrbState.Error:
                var shake = Slow(0.93, 1.07, 0.25, 20, repeat: new RepeatBehavior(3));
                _breathe.BeginAnimation(ScaleTransform.ScaleXProperty, shake);
                _breathe.BeginAnimation(ScaleTransform.ScaleYProperty, shake);
                break;
            default:
                // Idle: a very slow breath at a very low frame rate. It is felt rather than seen, and costs close to nothing.
                Breathe(3.6, 8);
                break;
        }
    }

    private void Breathe(double seconds, int frameRate)
    {
        var pulse = Slow(0.94, 1.06, seconds, frameRate);
        _breathe.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        _breathe.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
    }

    private void Spin(double seconds, int frameRate)
    {
        _spinMiddle.BeginAnimation(RotateTransform.AngleProperty, Slow(0, 360, seconds, frameRate, autoReverse: false));
        _spinInner.BeginAnimation(RotateTransform.AngleProperty, Slow(360, 0, seconds * 0.7, frameRate, autoReverse: false));
    }
}
