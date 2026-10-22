using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace Omi.Desktop;

/// <summary>A tiny line of real samples (0-100). It draws nothing for fewer than two points; the view-model hides it until enough exist.</summary>
public sealed class Sparkline : FrameworkElement
{
    public static readonly DependencyProperty HistoryProperty = DependencyProperty.Register(
        nameof(History), typeof(IEnumerable<double>), typeof(Sparkline), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(Sparkline), new FrameworkPropertyMetadata(Brushes.Cyan, FrameworkPropertyMetadataOptions.AffectsRender));

    public IEnumerable<double>? History
    {
        get => (IEnumerable<double>?)GetValue(HistoryProperty);
        set => SetValue(HistoryProperty, value);
    }

    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var samples = History?.ToList();
        if (samples is not { Count: >= 2 } || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var step = ActualWidth / (samples.Count - 1);
        Point At(int i) => new(i * step, ActualHeight - (Math.Clamp(samples[i], 0, 100) / 100 * (ActualHeight - 2)) - 1);
        var figure = new PathFigure { StartPoint = At(0), IsClosed = false };
        for (var i = 1; i < samples.Count; i++)
        {
            figure.Segments.Add(new LineSegment(At(i), true));
        }

        var pen = new Pen(Stroke, 1.2) { LineJoin = PenLineJoin.Round };
        drawingContext.DrawGeometry(null, pen, new PathGeometry([figure]));
    }
}
