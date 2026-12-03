using System.Windows;
using System.Windows.Media;

namespace VpnScanner.Controls;

public sealed class DashboardTrace : FrameworkElement
{
    private static readonly Brush Signal = Freeze(new SolidColorBrush(Color.FromRgb(118, 255, 40)));
    private static readonly Pen GridPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(48, 136, 153, 138)), 1));
    private static readonly Pen TracePen = Freeze(new Pen(Signal, 1.7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round });
    private static readonly Pen HaloPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(40, 118, 255, 40)), 5) { LineJoin = PenLineJoin.Round });
    private static readonly Brush Area = Freeze(new LinearGradientBrush(Color.FromArgb(93, 103, 235, 47), Colors.Transparent, 90));
    private readonly List<double> _samples = [];

    internal void Reset()
    {
        _samples.Clear();
        InvalidateVisual();
    }

    internal void AddSample(double value)
    {
        if (!double.IsFinite(value) || (_samples.Count > 0 && _samples[^1] == value)) return;
        _samples.Add(value);
        if (_samples.Count > 32) _samples.RemoveAt(0);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 12 || height < 12) return;
        var bottom = height - 5;
        for (var line = 0; line < 3; line++)
        {
            var ordinate = 4 + line * ((bottom - 4) / 2);
            drawingContext.DrawLine(GridPen, new Point(0, ordinate), new Point(width, ordinate));
        }

        if (_samples.Count == 0) return;
        var minimum = _samples.Min();
        var maximum = _samples.Max();
        var range = Math.Max(1, maximum - minimum);
        var samples = _samples.Select((value, index) => new Point(
            index * (width - 7) / Math.Max(1, _samples.Count - 1) + 3,
            maximum == minimum ? bottom - 6 : bottom - 4 - (value - minimum) / range * (bottom - 12))).ToList();
        if (samples.Count == 1) samples.Add(new Point(width - 4, samples[0].Y));

        var area = new StreamGeometry();
        using (var path = area.Open())
        {
            path.BeginFigure(new Point(samples[0].X, bottom), isFilled: true, isClosed: true);
            path.PolyLineTo(samples, isStroked: true, isSmoothJoin: false);
            path.LineTo(new Point(samples[^1].X, bottom), isStroked: true, isSmoothJoin: false);
        }
        var trace = new StreamGeometry();
        using (var path = trace.Open())
        {
            path.BeginFigure(samples[0], isFilled: false, isClosed: false);
            path.PolyLineTo(samples.Skip(1).ToList(), isStroked: true, isSmoothJoin: false);
        }
        drawingContext.DrawGeometry(Area, null, area);
        drawingContext.DrawGeometry(null, HaloPen, trace);
        drawingContext.DrawGeometry(null, TracePen, trace);
        drawingContext.DrawEllipse(Signal, null, samples[^1], 2.6, 2.6);
    }

    internal static T Freeze<T>(T resource) where T : Freezable
    {
        resource.Freeze();
        return resource;
    }
}

public sealed class DashboardGauge : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(DashboardGauge),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Pen Track = DashboardTrace.Freeze(new Pen(new SolidColorBrush(Color.FromRgb(53, 62, 53)), 3.5));
    private static readonly Pen Signal = DashboardTrace.Freeze(new Pen(new LinearGradientBrush(
        Color.FromRgb(146, 255, 65), Color.FromRgb(59, 218, 50), 45), 3.5)
        { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
    private static readonly Pen Halo = DashboardTrace.Freeze(new Pen(new SolidColorBrush(Color.FromArgb(50, 102, 247, 44)), 7)
        { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var radius = Math.Min(center.X, center.Y) - 5;
        if (radius <= 0) return;
        drawingContext.DrawEllipse(null, Track, center, radius, radius);

        var progress = double.IsFinite(Value) ? Math.Clamp(Value, 0, 100) : 0;
        if (progress <= 0) return;
        if (progress == 100)
        {
            drawingContext.DrawEllipse(null, Halo, center, radius, radius);
            drawingContext.DrawEllipse(null, Signal, center, radius, radius);
            return;
        }
        var radians = progress * Math.Tau / 100;
        var arc = new StreamGeometry();
        using (var path = arc.Open())
        {
            path.BeginFigure(new Point(center.X, center.Y - radius), isFilled: false, isClosed: false);
            path.ArcTo(new Point(center.X + radius * Math.Sin(radians), center.Y - radius * Math.Cos(radians)),
                new Size(radius, radius), 0, progress > 50, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
        }
        drawingContext.DrawGeometry(null, Halo, arc);
        drawingContext.DrawGeometry(null, Signal, arc);
    }
}
