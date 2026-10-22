using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Omi.Shell;

namespace Omi.Desktop;

/// <summary>
/// The OMI Core. It is a native WPF translation of the layered arc-reactor drawing: concentric orbital rings and calibration
/// tracks, a mechanical back housing, a sweeping radar blade, ten compact embedded star modules, a counter-rotating astrolabe ring
/// with micro ticks, a toothed inner iris, and a volumetric plasma reactor with flare rays and a luminous core.
///
/// Nothing here is a picture and nothing here is an HTML page: every layer is WPF geometry, every glow is a gradient, and every
/// motion is a WPF animation on a transform. The Core never decides what it shows. It draws the state the runtime reports
/// (<see cref="CoreVisualState"/>), and the state only ever changes the colours, the speeds and the pulse.
///
/// Clicking it (or pressing Enter/Space on it) runs <see cref="Command"/>, which the view-model maps to the current voice mode.
/// </summary>
public sealed class OmiCoreControl : Grid
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State), typeof(CoreVisualState), typeof(OmiCoreControl), new PropertyMetadata(CoreVisualState.Idle, (d, _) => ((OmiCoreControl)d).Apply()));

    public static readonly DependencyProperty ReducedProperty = DependencyProperty.Register(
        nameof(Reduced), typeof(bool), typeof(OmiCoreControl), new PropertyMetadata(false, (d, _) => ((OmiCoreControl)d).Apply()));

    public static readonly DependencyProperty PausedProperty = DependencyProperty.Register(
        nameof(Paused), typeof(bool), typeof(OmiCoreControl), new PropertyMetadata(false, (d, _) => ((OmiCoreControl)d).Apply()));

    public static readonly DependencyProperty CommandProperty = DependencyProperty.Register(
        nameof(Command), typeof(ICommand), typeof(OmiCoreControl), new PropertyMetadata(null));

    /// <summary>The drawing is authored on a 500 unit square; the ambient glow is the 580 unit halo behind it.</summary>
    private const double Art = 500;

    private const double Mid = Art / 2;

    private const double Glow = 580;

    /// <summary>The one colour family per state: primary, secondary, depth, star ink and the warm centre.</summary>
    internal readonly record struct CorePalette(
        Color Primary,
        Color Secondary,
        Color Deep,
        Color StarBorder,
        Color StarFill,
        Color Dock,
        Color Center,
        Color Warm,
        double Ambient,
        double PulseSeconds,
        double PulseAmplitude,
        double OuterSeconds,
        double MidSeconds,
        double CounterSeconds,
        double InnerSeconds);

    /// <summary>The accent colour of a core state. The whole shell draws from this one palette, so nothing can drift.</summary>
    internal static Color AccentOf(CoreVisualState state) => PaletteOf(state).Primary;

    internal static CorePalette PaletteOf(CoreVisualState state) => state switch
    {
        CoreVisualState.Listening => new(
            Color.FromRgb(0x00, 0xF0, 0xFF), Color.FromRgb(0x7D, 0xF4, 0xFF), Color.FromRgb(0x00, 0x66, 0xFF),
            Color.FromRgb(0x7D, 0xF4, 0xFF), Color.FromRgb(0x00, 0x37, 0x4D), Color.FromRgb(0x7D, 0xF4, 0xFF),
            Color.FromRgb(0xE8, 0xFD, 0xFF), Color.FromRgb(0xFF, 0xFF, 0xFF),
            0.28, 1.2, 1.055, 20, 14, 7, 10),
        CoreVisualState.Thinking => new(
            Color.FromRgb(0x4D, 0x7C, 0xFF), Color.FromRgb(0x7B, 0x5C, 0xFF), Color.FromRgb(0x2B, 0x3F, 0x9E),
            Color.FromRgb(0x7B, 0x5C, 0xFF), Color.FromRgb(0x17, 0x1A, 0x45), Color.FromRgb(0x4D, 0x7C, 0xFF),
            Color.FromRgb(0xDC, 0xE2, 0xFF), Color.FromRgb(0xFF, 0xFF, 0xFF),
            0.25, 2.0, 1.035, 10, 6, 3.5, 5),
        CoreVisualState.Executing => new(
            Color.FromRgb(0x00, 0xD8, 0xFF), Color.FromRgb(0x4D, 0x7C, 0xFF), Color.FromRgb(0x00, 0x66, 0xFF),
            Color.FromRgb(0x00, 0xD8, 0xFF), Color.FromRgb(0x00, 0x2E, 0x4D), Color.FromRgb(0x4D, 0x7C, 0xFF),
            Color.FromRgb(0xDB, 0xFC, 0xFF), Color.FromRgb(0xFF, 0xFF, 0xFF),
            0.25, 1.2, 1.040, 8, 5, 3, 4),
        CoreVisualState.Speaking => new(
            Color.FromRgb(0x38, 0xD9, 0xFF), Color.FromRgb(0x9D, 0x80, 0xFF), Color.FromRgb(0x00, 0x66, 0xFF),
            Color.FromRgb(0x38, 0xD9, 0xFF), Color.FromRgb(0x0E, 0x24, 0x40), Color.FromRgb(0x9D, 0x80, 0xFF),
            Color.FromRgb(0xE6, 0xF7, 0xFF), Color.FromRgb(0xFF, 0xFF, 0xFF),
            0.25, 1.4, 1.065, 16, 12, 5.5, 8),
        CoreVisualState.WaitingApproval => new(
            Color.FromRgb(0xFF, 0x99, 0x00), Color.FromRgb(0xFF, 0xAA, 0x22), Color.FromRgb(0x8A, 0x4D, 0x00),
            Color.FromRgb(0xFF, 0xAA, 0x22), Color.FromRgb(0x3B, 0x22, 0x00), Color.FromRgb(0xFF, 0x99, 0x00),
            Color.FromRgb(0xFF, 0xF0, 0xD2), Color.FromRgb(0xFF, 0xF4, 0xE0),
            0.22, 2.8, 1.030, 50, 35, 18, 25),
        CoreVisualState.Error => new(
            Color.FromRgb(0xFF, 0x33, 0x44), Color.FromRgb(0xFF, 0x4D, 0x5A), Color.FromRgb(0x8A, 0x10, 0x20),
            Color.FromRgb(0xFF, 0x4D, 0x5A), Color.FromRgb(0x3B, 0x06, 0x0B), Color.FromRgb(0xFF, 0x33, 0x44),
            Color.FromRgb(0xFF, 0xE2, 0xE4), Color.FromRgb(0xFF, 0xEF, 0xF0),
            0.22, 2.2, 1.025, 35, 22, 12, 15),
        CoreVisualState.Offline => new(
            Color.FromRgb(0x3A, 0x4A, 0x5A), Color.FromRgb(0x56, 0x69, 0x7C), Color.FromRgb(0x1E, 0x2A, 0x36),
            Color.FromRgb(0x56, 0x69, 0x7C), Color.FromRgb(0x10, 0x17, 0x1E), Color.FromRgb(0x3A, 0x4A, 0x5A),
            Color.FromRgb(0xC9, 0xD4, 0xDE), Color.FromRgb(0xE8, 0xED, 0xF2),
            0.10, 6.0, 1.010, 90, 70, 40, 50),
        _ => new(
            Color.FromRgb(0x00, 0xF0, 0xFF), Color.FromRgb(0x7B, 0xD0, 0xFF), Color.FromRgb(0x00, 0x66, 0xFF),
            Color.FromRgb(0x00, 0xF0, 0xFF), Color.FromRgb(0x00, 0x2B, 0x3D), Color.FromRgb(0x00, 0xF0, 0xFF),
            Color.FromRgb(0xDB, 0xFC, 0xFF), Color.FromRgb(0xFF, 0xFF, 0xFF),
            0.10, 4.0, 1.025, 60, 45, 22, 30),
    };

    // ---- drawing layers -------------------------------------------------------------------------------

    private readonly Canvas _stage = new() { Width = Glow, Height = Glow };
    private readonly Canvas _core = new() { Width = Art, Height = Art };
    private readonly Canvas _outer = new() { Width = Art, Height = Art };
    private readonly Canvas _housing = new() { Width = Art, Height = Art };
    private readonly Canvas _radar = new() { Width = Art, Height = Art };
    private readonly Canvas _mid = new() { Width = Art, Height = Art };
    private readonly Canvas _counter = new() { Width = Art, Height = Art };
    private readonly Canvas _inner = new() { Width = Art, Height = Art };
    private readonly Canvas _reactor = new() { Width = Art, Height = Art };
    private readonly Canvas _flare = new() { Width = Art, Height = Art };

    private readonly RadialGradientBrush _ambient = new();
    private readonly RadialGradientBrush _backPlate = new();
    private readonly RadialGradientBrush _outerPlasma = new();
    private readonly RadialGradientBrush _coreDense = new();
    private readonly RadialGradientBrush _starNucleus = new();
    private readonly RadialGradientBrush _centerBloom = new();
    private readonly RadialGradientBrush _centerHot = new();
    private readonly LinearGradientBrush _radarSweep = new();

    private readonly RotateTransform _spinOuter = new(0, Mid, Mid);
    private readonly RotateTransform _spinRadar = new(0, Mid, Mid);
    private readonly RotateTransform _spinMid = new(0, Mid, Mid);
    private readonly RotateTransform _spinCounter = new(0, Mid, Mid);
    private readonly RotateTransform _spinInner = new(0, Mid, Mid);
    private readonly ScaleTransform _breathe = new(1, 1);
    private readonly ScaleTransform _flareScale = new(1, 1);

    private readonly Dictionary<string, List<(SolidColorBrush Brush, double Alpha)>> _ink = [];

    private readonly Dictionary<string, Color> _roleColors = [];

    public OmiCoreControl()
    {
        BuildAmbient();
        BuildBackPlate();
        BuildOuter();
        BuildHousing();
        BuildRadar();
        BuildMid();
        BuildCounter();
        BuildInner();
        BuildReactor();

        _outer.RenderTransform = _spinOuter;
        _radar.RenderTransform = _spinRadar;
        _mid.RenderTransform = _spinMid;
        _counter.RenderTransform = _spinCounter;
        _inner.RenderTransform = _spinInner;
        _core.RenderTransformOrigin = new Point(0.5, 0.5);
        _core.RenderTransform = _breathe;
        _flare.RenderTransformOrigin = new Point(0.5, 0.5);
        _flare.RenderTransform = _flareScale;

        // The rotating layers never change their own contents, so each one is rasterised once and then only transformed.
        foreach (UIElement layer in new UIElement[] { _outer, _mid, _counter, _inner, _housing })
        {
            layer.CacheMode = new BitmapCache(1.5);
            layer.IsHitTestVisible = false;
        }

        _radar.IsHitTestVisible = false;
        _reactor.IsHitTestVisible = false;
        _core.IsHitTestVisible = false;

        Canvas.SetLeft(_core, (Glow - Art) / 2);
        Canvas.SetTop(_core, (Glow - Art) / 2);
        _core.Children.Add(_outer);
        _core.Children.Add(_housing);
        _core.Children.Add(_radar);
        _core.Children.Add(_mid);
        _core.Children.Add(_counter);
        _core.Children.Add(_inner);
        _core.Children.Add(_reactor);

        var glow = new Ellipse { Width = Glow, Height = Glow, Fill = _ambient, IsHitTestVisible = false };
        Canvas.SetLeft(glow, 0);
        Canvas.SetTop(glow, 0);
        _stage.Children.Add(glow);
        _stage.Children.Add(_core);

        // Every drawn layer is skipped by hit testing, so without this the Core would never receive a click. It is the one
        // hit-testable surface: an invisible disc the size of the drawing, so only the circle (not its square corners) is clickable.
        var hit = new Ellipse { Width = Art, Height = Art, Fill = Brushes.Transparent };
        Canvas.SetLeft(hit, (Glow - Art) / 2);
        Canvas.SetTop(hit, (Glow - Art) / 2);
        _stage.Children.Add(hit);

        var box = new Viewbox { Stretch = Stretch.Uniform, Child = _stage };
        Children.Add(box);

        Focusable = true;
        Cursor = Cursors.Hand;
        IsVisibleChanged += (_, _) => Apply();
        Apply();
    }

    public CoreVisualState State
    {
        get => (CoreVisualState)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    /// <summary>True when the owner asked for less motion: the Core still draws, but it stops moving.</summary>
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

    public ICommand? Command
    {
        get => (ICommand?)GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        Focus();
        Run();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is Key.Enter or Key.Space)
        {
            Run();
            e.Handled = true;
        }
    }

    private void Run()
    {
        if (Command is { } command && command.CanExecute(null))
        {
            command.Execute(null);
        }
    }

    // ---- colour plumbing -------------------------------------------------------------------------------

    /// <summary>A stroke or fill in one of the palette roles at a given alpha. The colour is repainted when the state changes.</summary>
    private SolidColorBrush Ink(string role, double alpha)
    {
        if (!_ink.TryGetValue(role, out var list))
        {
            list = [];
            _ink[role] = list;
        }

        var brush = new SolidColorBrush(Colors.Transparent);
        if (_roleColors.TryGetValue(role, out var known))
        {
            brush.Color = alpha >= 1 ? known : Color.FromArgb((byte)Math.Round(alpha * 255), known.R, known.G, known.B);
        }

        list.Add((brush, alpha));
        return brush;
    }

    private void PaintRole(string role, Color color)
    {
        _roleColors[role] = color;
        if (!_ink.TryGetValue(role, out var list))
        {
            return;
        }

        foreach (var (brush, alpha) in list)
        {
            brush.Color = alpha >= 1 ? color : Color.FromArgb((byte)Math.Round(alpha * 255), color.R, color.G, color.B);
        }
    }

    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + ((b.R - a.R) * t)),
        (byte)Math.Round(a.G + ((b.G - a.G) * t)),
        (byte)Math.Round(a.B + ((b.B - a.B) * t)));

    private static Color Darken(Color c, double t) => Color.FromRgb(
        (byte)Math.Round(c.R * (1 - t)),
        (byte)Math.Round(c.G * (1 - t)),
        (byte)Math.Round(c.B * (1 - t)));

    private static Color Fade(Color c, double alpha) => Color.FromArgb((byte)Math.Round(alpha * 255), c.R, c.G, c.B);

    // ---- layers -----------------------------------------------------------------------------------------

    private void BuildAmbient()
    {
        _ambient.Center = new Point(0.5, 0.5);
        _ambient.RadiusX = 0.5;
        _ambient.RadiusY = 0.5;
        _ambient.GradientStops =
        [
            new GradientStop(Colors.Transparent, 0.0),
            new GradientStop(Colors.Transparent, 0.55),
            new GradientStop(Colors.Transparent, 0.78),
            new GradientStop(Colors.Transparent, 1.0),
        ];
    }

    private void BuildBackPlate()
    {
        _backPlate.Center = new Point(0.5, 0.5);
        _backPlate.RadiusX = 0.5;
        _backPlate.RadiusY = 0.5;
        _backPlate.GradientStops =
        [
            new GradientStop(Color.FromArgb(242, 0x05, 0x14, 0x1C), 0.0),
            new GradientStop(Color.FromArgb(250, 0x03, 0x08, 0x0E), 0.7),
            new GradientStop(Color.FromArgb(255, 0x05, 0x07, 0x0A), 1.0),
        ];
    }

    /// <summary>Layer 0: the outer orbital rings, the cardinal markers and the diagonal pips.</summary>
    private void BuildOuter()
    {
        _outer.Children.Add(Ring(236, Ink("primary", 0.18), 1.2));
        _outer.Children.Add(Ring(222, Ink("primary", 0.32), 1.0, "14,18,3,18"));
        _outer.Children.Add(Ring(195, Ink("secondary", 0.30), 1.2, "6,22"));
        _outer.Children.Add(Ring(178, Ink("primary", 0.22), 1.0, "2,12"));

        Marker(250, 8, 250, 22, "primary");
        Marker(492, 250, 478, 250, "secondary");
        Marker(250, 492, 250, 478, "primary");
        Marker(8, 250, 22, 250, "secondary");

        foreach (var (x, y) in new[] { (79.0, 79.0), (421.0, 79.0), (421.0, 421.0), (79.0, 421.0) })
        {
            _outer.Children.Add(Dot(x, y, 2.5, Ink("primary", 0.5)));
        }
    }

    /// <summary>A cardinal cross-tick: a crisp line over a soft bloom of the same ink.</summary>
    private void Marker(double x1, double y1, double x2, double y2, string role)
    {
        _outer.Children.Add(Line(x1, y1, x2, y2, Ink(role, 0.18), 6));
        _outer.Children.Add(Line(x1, y1, x2, y2, Ink(role, 1.0), 2));
    }

    /// <summary>Layer 1: the back housing and the mechanical aperture the plasma sits inside.</summary>
    private void BuildHousing()
    {
        var plate = new Ellipse { Width = 324, Height = 324, Fill = _backPlate, IsHitTestVisible = false };
        Canvas.SetLeft(plate, Mid - 162);
        Canvas.SetTop(plate, Mid - 162);
        _housing.Children.Add(plate);
        _housing.Children.Add(Ring(162, Ink("primary", 0.4), 1.5));
        _housing.Children.Add(Ring(148, Ink("aperture", 0.9), 14));
        PaintRole("aperture", Color.FromRgb(0x04, 0x12, 0x1D));
    }

    /// <summary>Layer 1b: the radar blade that sweeps while the runtime is thinking.</summary>
    private void BuildRadar()
    {
        _radarSweep.MappingMode = BrushMappingMode.Absolute;
        _radarSweep.StartPoint = new Point(250, 96);
        _radarSweep.EndPoint = new Point(390, 190);
        _radarSweep.GradientStops =
        [
            new GradientStop(Colors.Transparent, 0.0),
            new GradientStop(Colors.Transparent, 0.5),
            new GradientStop(Colors.Transparent, 1.0),
        ];

        var figure = new PathFigure { StartPoint = new Point(250, 250), IsClosed = true };
        figure.Segments.Add(new LineSegment(new Point(250, 96), true));
        figure.Segments.Add(new ArcSegment(new Point(390, 190), new Size(154, 154), 0, false, SweepDirection.Clockwise, true));
        var blade = new Path { Data = new PathGeometry([figure]), Fill = _radarSweep, IsHitTestVisible = false };
        _radar.Children.Add(blade);
        _radar.Opacity = 0;
    }

    /// <summary>Layer 2: the channel guide rings and the ten embedded star modules.</summary>
    private void BuildMid()
    {
        _mid.Children.Add(Ring(154, Ink("primary", 0.3), 1.0, "4,8"));
        _mid.Children.Add(Ring(120, Ink("secondary", 0.4), 1.0, "2,4"));

        for (var i = 0; i < 10; i++)
        {
            var module = new Canvas { Width = Art, Height = Art, IsHitTestVisible = false };
            module.RenderTransform = new RotateTransform(i * 36, Mid, Mid);

            var dock = new Ellipse
            {
                Width = 30,
                Height = 30,
                Fill = Ink("dockbg", 1.0),
                Stroke = Ink("dock", 0.35),
                StrokeThickness = 1,
            };
            Canvas.SetLeft(dock, 250 - 15);
            Canvas.SetTop(dock, 137 - 15);
            module.Children.Add(dock);

            var geometry = StarGeometry();
            var bloom = new Path { Data = geometry, Stroke = Ink("star", 0.16), StrokeThickness = 6, Fill = null, IsHitTestVisible = false };
            module.Children.Add(bloom);

            var poly = new Path
            {
                Data = geometry,
                Fill = Ink("starfill", 1.0),
                Stroke = Ink("star", 1.0),
                StrokeThickness = 1.3,
                StrokeLineJoin = PenLineJoin.Round,
            };
            module.Children.Add(poly);

            var nucleus = new Ellipse { Width = 9, Height = 9, Fill = _starNucleus };
            Canvas.SetLeft(nucleus, 250 - 4.5);
            Canvas.SetTop(nucleus, 137 - 4.5);
            module.Children.Add(nucleus);

            var cell = new Ellipse { Width = 3.6, Height = 3.6, Fill = Ink("white", 1.0) };
            Canvas.SetLeft(cell, 250 - 1.8);
            Canvas.SetTop(cell, 137 - 1.8);
            module.Children.Add(cell);

            _mid.Children.Add(module);
        }

        PaintRole("dockbg", Color.FromRgb(0x02, 0x0A, 0x12));
        PaintRole("white", Colors.White);
        _starNucleus.Center = new Point(0.5, 0.5);
        _starNucleus.RadiusX = 0.5;
        _starNucleus.RadiusY = 0.5;
        _starNucleus.GradientStops =
        [
            new GradientStop(Colors.White, 0.0),
            new GradientStop(Colors.Transparent, 0.40),
            new GradientStop(Colors.Transparent, 0.80),
            new GradientStop(Colors.Transparent, 1.0),
        ];
    }

    /// <summary>The compact four-point star: a cross of tapered points around the module centre.</summary>
    private static Geometry StarGeometry()
    {
        var figure = new PathFigure { StartPoint = new Point(250, 122), IsClosed = true };
        figure.Segments.Add(new LineSegment(new Point(252.5, 134.5), true));
        figure.Segments.Add(new LineSegment(new Point(265, 137), true));
        figure.Segments.Add(new LineSegment(new Point(252.5, 139.5), true));
        figure.Segments.Add(new LineSegment(new Point(250, 152), true));
        figure.Segments.Add(new LineSegment(new Point(247.5, 139.5), true));
        figure.Segments.Add(new LineSegment(new Point(235, 137), true));
        figure.Segments.Add(new LineSegment(new Point(247.5, 134.5), true));
        return new PathGeometry([figure]);
    }

    /// <summary>Layer 2.5: the counter-rotating astrolabe ring and its micro ticks.</summary>
    private void BuildCounter()
    {
        _counter.Children.Add(Ring(114, Ink("primary", 0.7), 1.0, "2,6,8,6"));
        _counter.Children.Add(Ring(102, Ink("secondary", 0.5), 0.8, "1,3"));

        (double X, double Y, double R)[] ticks =
        [
            (250, 138, 1.5), (270, 141, 1), (289, 148, 1.5), (307, 159, 1),
            (323, 173, 1.5), (337, 190, 1), (347, 210, 1.5), (352, 230, 1),
            (354, 250, 2), (352, 270, 1), (347, 290, 1.5), (337, 310, 1),
            (323, 327, 1.5), (307, 341, 1), (289, 352, 1.5), (270, 359, 1),
            (250, 362, 2), (230, 359, 1), (211, 352, 1.5), (193, 341, 1),
            (177, 327, 1.5), (163, 310, 1), (153, 290, 1.5), (148, 270, 1),
            (146, 250, 2), (148, 230, 1), (153, 210, 1.5), (163, 190, 1),
            (177, 173, 1.5), (193, 159, 1), (211, 148, 1.5), (230, 141, 1),
        ];

        foreach (var tick in ticks)
        {
            _counter.Children.Add(Dot(tick.X, tick.Y, tick.R, Ink("primary", 0.75)));
        }
    }

    /// <summary>Layer 3: the inner iris track and its mechanical radial teeth.</summary>
    private void BuildInner()
    {
        _inner.Children.Add(Ring(94, Ink("primary", 0.65), 1.5));
        _inner.Children.Add(Ring(84, Ink("secondary", 0.85), 2.0, "6,4"));

        for (var i = 0; i < 15; i++)
        {
            var tooth = new Rectangle
            {
                Width = 2.5,
                Height = 10,
                RadiusX = 0.5,
                RadiusY = 0.5,
                Fill = Ink("primary", 0.85),
            };
            tooth.RenderTransform = new RotateTransform(i * 24, Mid, Mid);
            Canvas.SetLeft(tooth, 248.75);
            Canvas.SetTop(tooth, 156);
            _inner.Children.Add(tooth);
        }
    }

    /// <summary>Layer 4: the volumetric reactor, the flare rays and the luminous centre.</summary>
    private void BuildReactor()
    {
        var well = new Ellipse
        {
            Width = 164,
            Height = 164,
            Fill = Ink("well", 1.0),
            Stroke = Ink("wellstroke", 1.0),
            StrokeThickness = 2,
        };
        Canvas.SetLeft(well, Mid - 82);
        Canvas.SetTop(well, Mid - 82);
        _reactor.Children.Add(well);

        var wellBloom = Ring(82, Ink("primary", 0.14), 8);
        _reactor.Children.Add(wellBloom);

        var plasma = new Ellipse { Width = 156, Height = 156, Fill = _outerPlasma };
        Canvas.SetLeft(plasma, Mid - 78);
        Canvas.SetTop(plasma, Mid - 78);
        _reactor.Children.Add(plasma);

        _reactor.Children.Add(Ring(68, Ink("primary", 0.35), 1.0, "5,7"));
        _reactor.Children.Add(Ring(56, Ink("white", 0.45), 0.8, "2,4"));

        var dense = new Ellipse { Width = 96, Height = 96, Fill = _coreDense };
        Canvas.SetLeft(dense, Mid - 48);
        Canvas.SetTop(dense, Mid - 48);
        _reactor.Children.Add(dense);

        _flare.Children.Add(Line(250, 205, 250, 295, Ink("white", 0.9), 2));
        _flare.Children.Add(Line(205, 250, 295, 250, Ink("white", 0.9), 2));
        _flare.Children.Add(Line(218, 218, 282, 282, Ink("primary", 0.6), 1.2));
        _flare.Children.Add(Line(282, 218, 218, 282, Ink("primary", 0.6), 1.2));
        _reactor.Children.Add(_flare);

        var bloom = new Ellipse { Width = 48, Height = 48, Fill = _centerBloom };
        Canvas.SetLeft(bloom, Mid - 24);
        Canvas.SetTop(bloom, Mid - 24);
        _reactor.Children.Add(bloom);

        var hot = new Ellipse { Width = 28, Height = 28, Fill = _centerHot };
        Canvas.SetLeft(hot, Mid - 14);
        Canvas.SetTop(hot, Mid - 14);
        _reactor.Children.Add(hot);

        var highlight = new Ellipse { Width = 10, Height = 10, Fill = Ink("center", 1.0) };
        Canvas.SetLeft(highlight, Mid - 5);
        Canvas.SetTop(highlight, Mid - 5);
        _reactor.Children.Add(highlight);

        PaintRole("well", Color.FromRgb(0x02, 0x10, 0x1A));
        PaintRole("wellstroke", Color.FromRgb(0x00, 0x44, 0x88));

        _outerPlasma.Center = new Point(0.5, 0.5);
        _outerPlasma.RadiusX = 0.5;
        _outerPlasma.RadiusY = 0.5;
        _outerPlasma.GradientStops =
        [
            new GradientStop(Colors.White, 0.0),
            new GradientStop(Colors.White, 0.22),
            new GradientStop(Colors.White, 0.45),
            new GradientStop(Colors.Transparent, 0.70),
            new GradientStop(Colors.Transparent, 0.90),
            new GradientStop(Colors.Transparent, 1.0),
        ];

        _coreDense.Center = new Point(0.5, 0.5);
        _coreDense.RadiusX = 0.5;
        _coreDense.RadiusY = 0.5;
        _coreDense.GradientStops =
        [
            new GradientStop(Colors.White, 0.0),
            new GradientStop(Colors.White, 0.35),
            new GradientStop(Colors.White, 0.60),
            new GradientStop(Colors.White, 0.82),
            new GradientStop(Colors.White, 1.0),
        ];

        _centerBloom.Center = new Point(0.5, 0.5);
        _centerBloom.RadiusX = 0.5;
        _centerBloom.RadiusY = 0.5;
        _centerBloom.GradientStops =
        [
            new GradientStop(Colors.White, 0.0),
            new GradientStop(Colors.White, 0.35),
            new GradientStop(Colors.Transparent, 0.72),
            new GradientStop(Colors.Transparent, 1.0),
        ];

        _centerHot.Center = new Point(0.5, 0.5);
        _centerHot.RadiusX = 0.5;
        _centerHot.RadiusY = 0.5;
        _centerHot.GradientStops =
        [
            new GradientStop(Colors.White, 0.0),
            new GradientStop(Colors.White, 0.60),
            new GradientStop(Colors.White, 1.0),
        ];
    }

    // ---- shape helpers ---------------------------------------------------------------------------------

    private static Ellipse Ring(double radius, Brush stroke, double thickness, string? dash = null)
    {
        var ellipse = new Ellipse
        {
            Width = radius * 2,
            Height = radius * 2,
            Stroke = stroke,
            StrokeThickness = thickness,
            IsHitTestVisible = false,
        };
        if (dash is not null)
        {
            ellipse.StrokeDashArray = ParseDash(dash);
        }

        Canvas.SetLeft(ellipse, Mid - radius);
        Canvas.SetTop(ellipse, Mid - radius);
        return ellipse;
    }

    private static DoubleCollection ParseDash(string dash)
    {
        var values = new DoubleCollection();
        foreach (var part in dash.Split(','))
        {
            values.Add(double.Parse(part, CultureInfo.InvariantCulture));
        }

        return values;
    }

    private static Ellipse Dot(double cx, double cy, double radius, Brush fill)
    {
        var dot = new Ellipse { Width = radius * 2, Height = radius * 2, Fill = fill, IsHitTestVisible = false };
        Canvas.SetLeft(dot, cx - radius);
        Canvas.SetTop(dot, cy - radius);
        return dot;
    }

    private static Line Line(double x1, double y1, double x2, double y2, Brush stroke, double thickness)
    {
        var line = new Line
        {
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            Stroke = stroke,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(line, 0);
        Canvas.SetTop(line, 0);
        return line;
    }

    // ---- state ------------------------------------------------------------------------------------------

    private void Apply()
    {
        var state = State;
        var palette = PaletteOf(state);
        PaintPalette(palette);

        // A new state starts clean.
        Stop();
        if (Reduced || Paused || !IsVisible)
        {
            return;
        }

        Spin(_spinOuter, palette.OuterSeconds, 24);
        Spin(_spinMid, palette.MidSeconds, 24);
        Spin(_spinCounter, palette.CounterSeconds, 24, reverse: true);
        Spin(_spinInner, palette.InnerSeconds, 24, reverse: true);

        if (state == CoreVisualState.Thinking)
        {
            _radar.Opacity = 0.8;
            Spin(_spinRadar, 3.0, 24);
        }

        var pulse = Pulse(palette.PulseSeconds, palette.PulseAmplitude, 15);
        _breathe.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        _breathe.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);

        var flare = Pulse(3.0, 1.08, 12);
        _flareScale.BeginAnimation(ScaleTransform.ScaleXProperty, flare);
        _flareScale.BeginAnimation(ScaleTransform.ScaleYProperty, flare);
        _flare.BeginAnimation(OpacityProperty, OpacityPulse(3.0, 0.75, 1.0, 12));
    }

    private void PaintPalette(CorePalette palette)
    {
        PaintRole("primary", palette.Primary);
        PaintRole("secondary", palette.Secondary);
        PaintRole("star", palette.StarBorder);
        PaintRole("dock", palette.Dock);
        PaintRole("center", palette.Center);
        PaintRole("starfill", palette.StarFill);

        _ambient.GradientStops[0].Color = Fade(palette.Primary, palette.Ambient * 0.9);
        _ambient.GradientStops[1].Color = Fade(palette.Primary, palette.Ambient * 0.55);
        _ambient.GradientStops[2].Color = Fade(palette.Primary, palette.Ambient * 0.22);
        _ambient.GradientStops[3].Color = Fade(palette.Primary, 0);

        _outerPlasma.GradientStops[0].Color = palette.Warm;
        _outerPlasma.GradientStops[1].Color = Fade(Mix(palette.Primary, Colors.White, 0.78), 0.95);
        _outerPlasma.GradientStops[2].Color = Fade(palette.Primary, 0.85);
        _outerPlasma.GradientStops[3].Color = Fade(palette.Deep, 0.55);
        _outerPlasma.GradientStops[4].Color = Fade(Darken(palette.Deep, 0.45), 0.25);
        _outerPlasma.GradientStops[5].Color = Fade(palette.Deep, 0);

        _coreDense.GradientStops[0].Color = palette.Warm;
        _coreDense.GradientStops[1].Color = Mix(palette.Primary, Colors.White, 0.85);
        _coreDense.GradientStops[2].Color = Fade(palette.Secondary, 0.9);
        _coreDense.GradientStops[3].Color = Fade(palette.Primary, 0.8);
        _coreDense.GradientStops[4].Color = Fade(palette.Deep, 0.5);

        _starNucleus.GradientStops[0].Color = Colors.White;
        _starNucleus.GradientStops[1].Color = Fade(palette.Secondary, 0.85);
        _starNucleus.GradientStops[2].Color = Fade(palette.Primary, 0.4);
        _starNucleus.GradientStops[3].Color = Fade(palette.Primary, 0);

        _radarSweep.GradientStops[0].Color = Fade(palette.Primary, 0.5);
        _radarSweep.GradientStops[1].Color = Fade(palette.Primary, 0.08);
        _radarSweep.GradientStops[2].Color = Fade(palette.Primary, 0);

        _centerBloom.GradientStops[0].Color = Colors.White;
        _centerBloom.GradientStops[1].Color = Fade(palette.Center, 0.95);
        _centerBloom.GradientStops[2].Color = Fade(palette.Center, 0.55);
        _centerBloom.GradientStops[3].Color = Fade(palette.Center, 0);

        _centerHot.GradientStops[0].Color = Colors.White;
        _centerHot.GradientStops[1].Color = Mix(palette.Center, Colors.White, 0.4);
        _centerHot.GradientStops[2].Color = palette.Center;
    }

    private void Stop()
    {
        _spinOuter.BeginAnimation(RotateTransform.AngleProperty, null);
        _spinRadar.BeginAnimation(RotateTransform.AngleProperty, null);
        _spinMid.BeginAnimation(RotateTransform.AngleProperty, null);
        _spinCounter.BeginAnimation(RotateTransform.AngleProperty, null);
        _spinInner.BeginAnimation(RotateTransform.AngleProperty, null);
        _breathe.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _breathe.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _flareScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _flareScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _flare.BeginAnimation(OpacityProperty, null);
        _radar.Opacity = 0;
        _flare.Opacity = 0.8;
    }

    private static DoubleAnimation Pulse(double seconds, double amplitude, int frameRate)
    {
        var animation = new DoubleAnimation(1, amplitude, TimeSpan.FromSeconds(seconds))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase(),
        };
        Timeline.SetDesiredFrameRate(animation, frameRate);
        return animation;
    }

    private static DoubleAnimation OpacityPulse(double seconds, double from, double to, int frameRate)
    {
        var animation = new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase(),
        };
        Timeline.SetDesiredFrameRate(animation, frameRate);
        return animation;
    }

    private static void Spin(RotateTransform target, double seconds, int frameRate, bool reverse = false)
    {
        var animation = new DoubleAnimation(reverse ? 360 : 0, reverse ? 0 : 360, TimeSpan.FromSeconds(seconds))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        };
        Timeline.SetDesiredFrameRate(animation, frameRate);
        target.BeginAnimation(RotateTransform.AngleProperty, animation);
    }
}
