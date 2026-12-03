using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VpnScanner.Controls;

public sealed class MapCountry(string code, string name, Point? location, ImageSource flag)
{
    public string Code { get; } = code;
    public string Name { get; } = name;
    public Point? Location { get; } = location;
    public ImageSource Flag { get; } = flag;
}

public static class WorldMap
{
    private const string ResourceRoot = "pack://application:,,,/VpnScanner;component/Assets/World/";
    private const double MinLat = -60.0;
    private const double MaxLat = 82.0;
    internal const double MapWidth = 1000.0;
    private static readonly double TopMercatorY = MercatorYNormalized(MaxLat);
    private static readonly double BottomMercatorY = MercatorYNormalized(MinLat);
    internal static readonly double MapHeight = (BottomMercatorY - TopMercatorY) * MapWidth;

    private static readonly HashSet<string> ExcludedCodes = new(StringComparer.OrdinalIgnoreCase) { "IL", "ISR", "AQ", "ATA" };
    private static readonly HashSet<string> MergeSubunitCodes = new(StringComparer.OrdinalIgnoreCase) { "GB", "BE", "RS", "BA", "PS" };
    private static readonly Lazy<WorldData> Data = new(Load);

    internal static IReadOnlyList<(string Code, Geometry Geometry)> Shapes => Data.Value.Shapes;
    internal static IReadOnlyDictionary<string, Geometry> CountryGeometries => Data.Value.CountryGeometries;
    public static IReadOnlyDictionary<string, MapCountry> Countries => Data.Value.Countries;

    private sealed record WorldData(
        Dictionary<string, MapCountry> Countries,
        List<(string Code, Geometry Geometry)> Shapes,
        Dictionary<string, Geometry> CountryGeometries);

    private static WorldData Load()
    {
        var images = new[] { "europe", "asia", "us-world" }
            .Select(name => DashboardTrace.Freeze(new BitmapImage(new Uri($"{ResourceRoot}{name}.png"))))
            .ToArray();
        using var stream = Application.GetResourceStream(new Uri(ResourceRoot + "world.json"))!.Stream;
        using var json = JsonDocument.Parse(stream);
        var countries = new Dictionary<string, MapCountry>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in json.RootElement.GetProperty("countries").EnumerateArray())
        {
            var code = row[0].GetString()!;
            if (ExcludedCodes.Contains(code)) continue;
            var index = row[4].GetInt32();
            var flag = DashboardTrace.Freeze(new CroppedBitmap(images[row[3].GetInt32()],
                new Int32Rect(index % 12 * 48 + 2, index / 12 * 36 + 2, 44, 32)));
            Point? point = row[2].ValueKind == JsonValueKind.Array ? new Point(row[2][0].GetDouble(), row[2][1].GetDouble()) : null;
            countries.Add(code, new MapCountry(code, row[1].GetString()!, point, flag));
        }

        var shapes = new List<(string Code, Geometry Geometry)>();
        var countryGeometries = new Dictionary<string, Geometry>(StringComparer.OrdinalIgnoreCase);
        foreach (var shape in json.RootElement.GetProperty("shapes").EnumerateArray())
        {
            var code = shape[0].GetString()!;
            if (ExcludedCodes.Contains(code)) continue;
            var geometry = BuildCountryGeometry(code, shape[1].EnumerateArray());
            if (geometry == null) continue;
            shapes.Add((code, geometry));
            if (countries.ContainsKey(code))
                countryGeometries[code] = geometry;
        }
        return new WorldData(countries, shapes, countryGeometries);
    }

    private static Geometry? BuildCountryGeometry(string code, JsonElement.ArrayEnumerator ringsElement)
    {
        var ringGeometries = new List<StreamGeometry>();
        foreach (var ring in ringsElement)
        {
            var pts = ring.EnumerateArray().ToArray();
            if (pts.Length < 3) continue;
            var ringStream = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (var ctx = ringStream.Open())
            {
                ctx.BeginFigure(ToMapPoint(pts[0][0].GetDouble(), pts[0][1].GetDouble()), true, true);
                for (var i = 1; i < pts.Length; i++)
                    ctx.LineTo(ToMapPoint(pts[i][0].GetDouble(), pts[i][1].GetDouble()), true, false);
            }
            ringStream.Freeze();
            ringGeometries.Add(ringStream);
        }

        if (ringGeometries.Count == 0) return null;
        if (ringGeometries.Count == 1) return ringGeometries[0];

        if (MergeSubunitCodes.Contains(code))
        {
            Geometry merged = ringGeometries[0];
            for (var i = 1; i < ringGeometries.Count; i++)
                merged = Geometry.Combine(merged, ringGeometries[i], GeometryCombineMode.Union, null, 0.001, ToleranceType.Absolute);
            merged.Freeze();
            return merged;
        }

        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var ring in ringGeometries) group.Children.Add(ring);
        group.Freeze();
        return group;
    }

    internal static Point ToMapPoint(double longitude, double latitude)
    {
        var x = (Math.Clamp(longitude, -180.0, 180.0) + 180.0) / 360.0 * MapWidth;
        var y = (MercatorYNormalized(latitude) - TopMercatorY) * MapWidth;
        return new Point(x, y);
    }

    private static double MercatorYNormalized(double latitude)
    {
        var rad = Math.Clamp(latitude, MinLat, MaxLat) * Math.PI / 180.0;
        return 0.5 - Math.Log(Math.Tan(Math.PI / 4.0 + rad / 2.0)) / (2.0 * Math.PI);
    }
}

public sealed class CountryGlobe : FrameworkElement
{
    private static readonly Brush Backdrop = Solid(10, 14, 15);
    private static readonly Brush Ocean = DashboardTrace.Freeze(new RadialGradientBrush(
        Color.FromRgb(25, 35, 31), Color.FromRgb(10, 14, 15)) { GradientOrigin = new Point(.35, .23) });
    private static readonly Brush Land = Solid(37, 47, 44);
    private static readonly Brush AvailableLand = Solid(54, 76, 47);
    private static readonly Brush SelectedLand = Solid(70, 104, 48);
    private static readonly Brush HoverLand = DashboardTrace.Freeze(new SolidColorBrush(Color.FromArgb(72, 121, 255, 41)));
    private static readonly Brush HoverAvailableLand = DashboardTrace.Freeze(new SolidColorBrush(Color.FromArgb(105, 161, 255, 104)));
    private static readonly Brush HoverBorderBrush = Solid(161, 255, 104);
    private static readonly Brush Accent = Solid(125, 255, 44);
    private static readonly Brush Dot = Solid(149, 167, 157);
    private static readonly Brush DotHalo = DashboardTrace.Freeze(new SolidColorBrush(Color.FromArgb(49, 125, 255, 44)));
    private static readonly Brush TooltipBackground = Solid(20, 26, 24);
    private static readonly Brush MapEdgeBrush = Solid(58, 81, 65);
    private static readonly Brush BoundaryBrush = Solid(108, 125, 114);
    private static readonly Brush AvailableBoundaryBrush = Solid(151, 177, 128);
    private static readonly Brush SelectedBoundaryBrush = Solid(203, 244, 154);
    private static readonly Pen Edge = DashboardTrace.Freeze(new Pen(MapEdgeBrush, 1));
    private static readonly Typeface TooltipFont = new("Segoe UI");

    private readonly List<(MapCountry Country, Point Point, bool Available)> _markers = [];
    private readonly List<(string Code, Geometry Geometry)> _visibleCountries = [];
    private Dictionary<string, int> _available = new(StringComparer.OrdinalIgnoreCase);
    private Point _viewCenter = new(WorldMap.MapWidth / 2, WorldMap.MapHeight / 2);
    private double _scale = 1.0, _offsetX, _offsetY;
    private string? _selected;
    private string? _connected;
    private readonly DispatcherTimer _pulseTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly System.Diagnostics.Stopwatch _pulseClock = new();
    private MapCountry? _hovered;
    private Point _pointer, _start, _previous;
    private bool _dragged, _hasCustomCamera, _geometryDirty = true;
    private DrawingGroup? _map;

    internal event Action<string>? CountryPicked;

    public CountryGlobe()
    {
        _pulseTimer.Tick += (_, _) => { if (IsVisible) InvalidateVisual(); };
    }

    internal void SetConnectedCountry(string? code)
    {
        _connected = code;
        if (string.IsNullOrEmpty(code)) { _pulseTimer.Stop(); _pulseClock.Reset(); }
        else { _pulseClock.Restart(); _pulseTimer.Start(); }
        InvalidateVisual();
    }

    internal void SetRoutes(Dictionary<string, int> routes)
    {
        _available = routes;
        RefreshMap();
    }

    internal void ResetDefaultView()
    {
        _hasCustomCamera = false;
        if (ActualWidth >= 20 && ActualHeight >= 20)
            ApplyDefaultCamera();
        RefreshMap();
    }

    internal void SelectCountry(string? code, bool center)
    {
        _selected = code;
        if (center && code != null && WorldMap.Countries.TryGetValue(code, out var country) &&
            country.Location is Point point)
        {
            _hasCustomCamera = true;
            _viewCenter = WorldMap.ToMapPoint(point.X, point.Y);
            ClampCamera();
        }
        RefreshMap();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (ActualWidth >= 20 && ActualHeight >= 20)
        {
            if (!_hasCustomCamera) ApplyDefaultCamera();
            else ClampCamera();
        }
        RefreshMap();
    }

    private double MinScale() => Math.Min(ActualWidth / WorldMap.MapWidth, ActualHeight / WorldMap.MapHeight);
    private double MaxScale() => Math.Max(MinScale() * 14.0, 20.0);

    private void ApplyDefaultCamera()
    {
        // Frame EU across the top and Iran in the bottom-right corner.
        var topLeft = WorldMap.ToMapPoint(-13.0, 72.0);
        var bottomRight = WorldMap.ToMapPoint(66.5, 22.0);
        var spanY = bottomRight.Y - topLeft.Y;
        var spanX = bottomRight.X - topLeft.X;
        var minScale = MinScale();
        var maxScale = MaxScale();
        _scale = Math.Clamp(Math.Min(ActualHeight / spanY, ActualWidth / spanX), minScale, maxScale);

        var viewW = ActualWidth / _scale;
        var centerX = viewW > spanX ? bottomRight.X - viewW * 0.47 : (topLeft.X + bottomRight.X) / 2.0;
        var centerY = (topLeft.Y + bottomRight.Y) / 2.0;
        _viewCenter = new Point(centerX, centerY);
        ClampCamera();
    }

    private void ClampCamera()
    {
        if (ActualWidth < 20 || ActualHeight < 20) return;
        _scale = Math.Clamp(_scale, MinScale(), MaxScale());
        var viewW = ActualWidth / _scale;
        var viewH = ActualHeight / _scale;
        var x = viewW >= WorldMap.MapWidth
            ? WorldMap.MapWidth / 2.0
            : Math.Clamp(_viewCenter.X, viewW / 2.0, WorldMap.MapWidth - viewW / 2.0);
        var y = viewH >= WorldMap.MapHeight
            ? WorldMap.MapHeight / 2.0
            : Math.Clamp(_viewCenter.Y, viewH / 2.0, WorldMap.MapHeight - viewH / 2.0);
        _viewCenter = new Point(x, y);
        _offsetX = ActualWidth / 2.0 - _viewCenter.X * _scale;
        _offsetY = ActualHeight / 2.0 - _viewCenter.Y * _scale;
    }

    private void RefreshMap()
    {
        _geometryDirty = true;
        _hovered = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (ActualWidth < 20 || ActualHeight < 20) return;
        if (!_hasCustomCamera && _scale <= 1.0 && MinScale() > 0) ApplyDefaultCamera();
        else ClampCamera();

        if (_geometryDirty)
        {
            _geometryDirty = false;
            _map = new DrawingGroup();
            using (var context = _map.Open()) DrawMap(context);
            _map.Freeze();
        }
        if (_map != null) drawing.DrawDrawing(_map);

        if (_hovered != null && !IsMouseCaptured && WorldMap.CountryGeometries.TryGetValue(_hovered.Code, out var hoveredShape))
        {
            var hasRoutes = _available.ContainsKey(_hovered.Code) || string.Equals(_hovered.Code, _selected, StringComparison.OrdinalIgnoreCase);
            var hoverPen = new Pen(HoverBorderBrush, 1.5 / _scale) { LineJoin = PenLineJoin.Round };
            drawing.PushClip(new RectangleGeometry(new Rect(RenderSize)));
            drawing.PushTransform(new MatrixTransform(_scale, 0, 0, _scale, _offsetX, _offsetY));
            drawing.DrawGeometry(hasRoutes ? HoverAvailableLand : HoverLand, hoverPen, hoveredShape);
            drawing.Pop();
            drawing.Pop();
        }

        foreach (var marker in _markers.OrderBy(item => item.Available).ThenBy(item => item.Country.Code == _selected))
        {
            var selected = marker.Country.Code == _selected;
            if (marker.Available || selected) drawing.DrawEllipse(DotHalo, null, marker.Point, selected ? 13 : 8, selected ? 13 : 8);
            var size = selected ? 5 : marker.Available ? 3.5 : 1.7;
            drawing.DrawEllipse(marker.Available || selected ? Accent : Dot, null, marker.Point, size, size);
        }

        if (_connected != null)
        {
            var marker = _markers.FirstOrDefault(item => item.Country.Code.Equals(_connected, StringComparison.OrdinalIgnoreCase));
            if (marker.Country != null)
            {
                var progress = (Math.Sin(_pulseClock.Elapsed.TotalSeconds * Math.PI / 2) + 1) / 2;
                var radius = 13 + progress * 16;
                drawing.DrawEllipse(DotHalo, null, marker.Point, radius, radius);
                drawing.DrawEllipse(Accent, null, marker.Point, 5, 5);
            }
        }

        if (_hovered != null && !IsMouseCaptured) DrawTooltip(drawing, _hovered);
    }

    private void DrawMap(DrawingContext drawing)
    {
        _markers.Clear();
        _visibleCountries.Clear();

        var viewport = new Rect(RenderSize);
        drawing.DrawRectangle(Backdrop, null, viewport);
        drawing.PushClip(new RectangleGeometry(viewport));
        drawing.PushTransform(new MatrixTransform(_scale, 0, 0, _scale, _offsetX, _offsetY));

        var mapRect = new Rect(0, 0, WorldMap.MapWidth, WorldMap.MapHeight);
        var mapEdgePen = new Pen(MapEdgeBrush, 1.0 / _scale);
        drawing.DrawRectangle(Ocean, mapEdgePen, mapRect);

        var viewInMap = new Rect(-_offsetX / _scale, -_offsetY / _scale, ActualWidth / _scale, ActualHeight / _scale);
        foreach (var (code, shape) in WorldMap.Shapes)
        {
            if (!shape.Bounds.IntersectsWith(viewInMap)) continue;
            var fill = string.Equals(code, _selected, StringComparison.OrdinalIgnoreCase)
                ? SelectedLand
                : _available.ContainsKey(code) ? AvailableLand : Land;
            drawing.DrawGeometry(fill, null, shape);
            if (WorldMap.Countries.ContainsKey(code)) _visibleCountries.Add((code, shape));
        }

        var boundaryPen = new Pen(BoundaryBrush, 1.0 / _scale) { LineJoin = PenLineJoin.Round };
        var availablePen = new Pen(AvailableBoundaryBrush, 1.25 / _scale) { LineJoin = PenLineJoin.Round };
        var selectedPen = new Pen(SelectedBoundaryBrush, 1.5 / _scale) { LineJoin = PenLineJoin.Round };
        foreach (var (code, shape) in _visibleCountries)
        {
            var pen = string.Equals(code, _selected, StringComparison.OrdinalIgnoreCase)
                ? selectedPen
                : _available.ContainsKey(code) ? availablePen : boundaryPen;
            drawing.DrawGeometry(null, pen, shape);
        }

        drawing.Pop();
        drawing.Pop();

        foreach (var country in WorldMap.Countries.Values)
        {
            if (country.Location is not Point position) continue;
            var mapPt = WorldMap.ToMapPoint(position.X, position.Y);
            var screen = new Point(_offsetX + mapPt.X * _scale, _offsetY + mapPt.Y * _scale);
            if (!viewport.Contains(screen)) continue;
            _markers.Add((country, screen, _available.ContainsKey(country.Code)));
        }
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        _pointer = args.GetPosition(this);
        if (IsMouseCaptured)
        {
            var delta = _pointer - _previous;
            if ((_pointer - _start).Length > 3) _dragged = true;
            if (_dragged)
            {
                _hasCustomCamera = true;
                _viewCenter = new Point(_viewCenter.X - delta.X / _scale, _viewCenter.Y - delta.Y / _scale);
                ClampCamera();
                RefreshMap();
            }
            _previous = _pointer;
            return;
        }
        _hovered = HitCountry(_pointer);
        Cursor = _hovered != null ? Cursors.Hand : Cursors.SizeAll;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs args)
    {
        _start = _previous = args.GetPosition(this);
        _dragged = false;
        CaptureMouse();
        InvalidateVisual();
        args.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs args)
    {
        if (!IsMouseCaptured) return;
        ReleaseMouseCapture();
        _pointer = args.GetPosition(this);
        if (!_dragged && HitCountry(_pointer) is { } country) CountryPicked?.Invoke(country.Code);
        _hovered = HitCountry(_pointer);
        InvalidateVisual();
        args.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs args)
    {
        _hovered = null;
        InvalidateVisual();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs args)
    {
        if (ActualWidth < 20 || ActualHeight < 20) return;
        _pointer = args.GetPosition(this);
        var mapBefore = new Point((_pointer.X - _offsetX) / _scale, (_pointer.Y - _offsetY) / _scale);
        var nextScale = Math.Clamp(_scale * (args.Delta > 0 ? 1.18 : 1.0 / 1.18), MinScale(), MaxScale());
        _hasCustomCamera = true;
        _scale = nextScale;
        var nextOffsetX = _pointer.X - mapBefore.X * _scale;
        var nextOffsetY = _pointer.Y - mapBefore.Y * _scale;
        _viewCenter = new Point((ActualWidth / 2.0 - nextOffsetX) / _scale, (ActualHeight / 2.0 - nextOffsetY) / _scale);
        ClampCamera();
        RefreshMap();
        args.Handled = true;
    }

    private MapCountry? HitCountry(Point pointer)
    {
        var marker = _markers.Select(item => (item.Country, Distance: (item.Point - pointer).Length))
            .Where(item => item.Distance <= 8).OrderBy(item => item.Distance).FirstOrDefault();
        if (marker.Country != null) return marker.Country;

        var mapPoint = new Point((pointer.X - _offsetX) / _scale, (pointer.Y - _offsetY) / _scale);
        if (mapPoint.X < 0 || mapPoint.X > WorldMap.MapWidth || mapPoint.Y < 0 || mapPoint.Y > WorldMap.MapHeight)
            return null;

        MapCountry? hit = null;
        var bestArea = double.MaxValue;
        foreach (var (code, shape) in _visibleCountries)
        {
            if (!shape.Bounds.Contains(mapPoint) || !shape.FillContains(mapPoint)) continue;
            var area = shape.Bounds.Width * shape.Bounds.Height;
            if (area < bestArea)
            {
                bestArea = area;
                hit = WorldMap.Countries[code];
            }
        }
        return hit;
    }

    private void DrawTooltip(DrawingContext drawing, MapCountry country)
    {
        var routes = _available.GetValueOrDefault(country.Code);
        var heading = new FormattedText(country.Name, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            TooltipFont, 13, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var subtitle = new FormattedText(routes == 0 ? "No verified routes" : $"{routes} verified route{(routes == 1 ? "" : "s")}",
            CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, TooltipFont, 10, Dot, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var width = Math.Max(heading.Width, subtitle.Width) + 55;
        var left = Math.Clamp(_pointer.X + 13, 2, Math.Max(2, ActualWidth - width - 2));
        var top = Math.Clamp(_pointer.Y - 51, 2, Math.Max(2, ActualHeight - 44));
        drawing.DrawRoundedRectangle(TooltipBackground, Edge, new Rect(left, top, width, 43), 7, 7);
        drawing.DrawImage(country.Flag, new Rect(left + 9, top + 9, 29, 22));
        drawing.DrawText(heading, new Point(left + 43, top + 5));
        drawing.DrawText(subtitle, new Point(left + 43, top + 23));
    }

    private static Brush Solid(byte red, byte green, byte blue) =>
        DashboardTrace.Freeze(new SolidColorBrush(Color.FromRgb(red, green, blue)));
}
