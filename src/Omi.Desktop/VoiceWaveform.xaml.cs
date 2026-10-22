using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Omi.Shell;

namespace Omi.Desktop;

/// <summary>
/// The small waveform under the Core. It shows the voice state as a rhythm: the bars are high while the microphone is open or
/// speech is being emitted, and still otherwise. It is deliberately not an audio level: the runtime does not publish microphone
/// amplitude to the Desktop, so none is shown and none is invented. The motion is a WPF storyboard, and it stops when the
/// window is hidden, when motion is reduced, and when it is offline.
/// </summary>
public partial class VoiceWaveform : UserControl
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State), typeof(CoreVisualState), typeof(VoiceWaveform), new PropertyMetadata(CoreVisualState.Idle, (d, _) => ((VoiceWaveform)d).Apply()));

    public static readonly DependencyProperty ReducedProperty = DependencyProperty.Register(
        nameof(Reduced), typeof(bool), typeof(VoiceWaveform), new PropertyMetadata(false, (d, _) => ((VoiceWaveform)d).Apply()));

    public static readonly DependencyProperty PausedProperty = DependencyProperty.Register(
        nameof(Paused), typeof(bool), typeof(VoiceWaveform), new PropertyMetadata(false, (d, _) => ((VoiceWaveform)d).Apply()));

    private readonly Border[] _bars;

    private Storyboard? _rhythm;

    public VoiceWaveform()
    {
        InitializeComponent();
        _bars = [Bar0, Bar1, Bar2, Bar3, Bar4, Bar5];
        IsVisibleChanged += (_, _) => Apply();
        Apply();
    }

    public CoreVisualState State
    {
        get => (CoreVisualState)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public bool Reduced
    {
        get => (bool)GetValue(ReducedProperty);
        set => SetValue(ReducedProperty, value);
    }

    public bool Paused
    {
        get => (bool)GetValue(PausedProperty);
        set => SetValue(PausedProperty, value);
    }

    /// <summary>The resting shape of the bars for a state. These are fixed heights, not readings.</summary>
    private static double[] ShapeOf(CoreVisualState state) => state switch
    {
        CoreVisualState.Listening => [14, 26, 28, 24, 22, 16],
        CoreVisualState.Thinking => [10, 18, 14, 22, 16, 12],
        CoreVisualState.Executing => [12, 20, 16, 24, 18, 14],
        CoreVisualState.Speaking => [20, 28, 26, 28, 20, 14],
        CoreVisualState.WaitingApproval => [10, 12, 14, 12, 10, 8],
        CoreVisualState.Error => [6, 8, 6, 8, 6, 8],
        CoreVisualState.Offline => [4, 4, 4, 4, 4, 4],
        _ => [8, 16, 24, 20, 12, 8],
    };

    private void Apply()
    {
        var state = State;
        var shape = ShapeOf(state);
        _rhythm?.Stop();
        _rhythm = null;

        // The bars wear the Core's own colour for the state, so the whole shell draws from one palette.
        var ink = new SolidColorBrush(OmiCoreControl.AccentOf(state));
        ink.Freeze();
        for (var i = 0; i < _bars.Length; i++)
        {
            _bars[i].BeginAnimation(FrameworkElement.HeightProperty, null);
            _bars[i].Height = shape[i];
            _bars[i].Background = ink;
        }

        if (Reduced || Paused || !IsVisible)
        {
            return;
        }

        if (state is not (CoreVisualState.Listening or CoreVisualState.Speaking))
        {
            return;
        }

        // A rhythm, not a level: the bars travel between two heights on a cycle, each one a fraction behind the last.
        var period = state == CoreVisualState.Listening ? 0.52 : 0.66;
        var storyboard = new Storyboard();
        for (var i = 0; i < _bars.Length; i++)
        {
            var high = Math.Min(28, shape[i] + (i % 2 == 0 ? 10 : 6));
            var low = Math.Max(4, shape[i] / 3);
            var animation = new DoubleAnimation(low, high, TimeSpan.FromSeconds(period))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                BeginTime = TimeSpan.FromSeconds(i * (period / 8)),
                EasingFunction = new SineEase(),
            };
            Timeline.SetDesiredFrameRate(animation, 12);
            Storyboard.SetTarget(animation, _bars[i]);
            Storyboard.SetTargetProperty(animation, new PropertyPath(FrameworkElement.HeightProperty));
            storyboard.Children.Add(animation);
        }

        _rhythm = storyboard;
        storyboard.Begin(this, isControllable: true);
    }
}
