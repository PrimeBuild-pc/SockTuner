using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using SockTuner.Services;

namespace SockTuner.Views.Controls;

public enum MapMarkerKind { Self, Server, Relay, Blocked }

/// <param name="Label">Shown beside the marker, for example "Frankfurt · 18 ms".</param>
/// <param name="Link">Draw a line from "you" to this marker; off when the map lists many servers.</param>
public sealed record MapMarker(double Latitude, double Longitude, string Label, MapMarkerKind Kind, bool Link = true);

/// <summary>
/// Equirectangular projection cropped to 85°N–60°S, where people and servers are. Pure arithmetic,
/// so the map and its tests agree on where a coordinate lands.
/// </summary>
public static class MapProjection
{
    public const double North = 85;
    public const double South = -60;

    public static Point Project(double latitude, double longitude, double width, double height) => new(
        (longitude + 180) / 360 * width,
        (North - latitude) / (North - South) * height);

    public static (double Latitude, double Longitude) Unproject(Point point, double width, double height) => (
        North - point.Y / height * (North - South),
        point.X / width * 360 - 180);

    /// <summary>Great-circle distance in kilometres.</summary>
    public static double DistanceKm(double latitude1, double longitude1, double latitude2, double longitude2)
    {
        static double Radians(double degrees) => degrees * Math.PI / 180;
        var dLat = Radians(latitude2 - latitude1);
        var dLon = Radians(longitude2 - longitude1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
            + Math.Cos(Radians(latitude1)) * Math.Cos(Radians(latitude2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 6371 * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }
}

/// <summary>
/// An offline world map (Natural Earth 1:110m country outlines, public domain) with markers for
/// "you" and the servers, a line from you to each server, mouse-wheel or +/- zoom, drag or arrow
/// pan, and an optional click to pick a location. No tiles are fetched.
/// </summary>
public sealed class WorldMap : FrameworkElement
{
    public const double AspectRatio = 360 / (MapProjection.North - MapProjection.South);

    private static readonly Lazy<IReadOnlyList<(double Lon, double Lat)[]>> Rings = new(LoadRings);
    private Geometry? _land;
    private Size _landSize;
    private double _zoom = 1;
    private Vector _pan;
    private Point? _dragStart;
    private bool _dragged;

    public static readonly DependencyProperty MarkersProperty = DependencyProperty.Register(
        nameof(Markers), typeof(IReadOnlyList<MapMarker>), typeof(WorldMap),
        new FrameworkPropertyMetadata(Array.Empty<MapMarker>(), FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>When set, a click raises <see cref="LocationPicked"/> instead of doing nothing.</summary>
    public static readonly DependencyProperty IsPickingProperty = DependencyProperty.Register(
        nameof(IsPicking), typeof(bool), typeof(WorldMap), new PropertyMetadata(false, (map, _) => ((WorldMap)map).UpdateCursor()));

    /// <summary>A circle around "you", in kilometres; zero hides it. Used by the region filter.</summary>
    public static readonly DependencyProperty RadiusKmProperty = DependencyProperty.Register(
        nameof(RadiusKm), typeof(double), typeof(WorldMap),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<MapMarker> Markers { get => (IReadOnlyList<MapMarker>)GetValue(MarkersProperty); set => SetValue(MarkersProperty, value); }

    public bool IsPicking { get => (bool)GetValue(IsPickingProperty); set => SetValue(IsPickingProperty, value); }

    public double RadiusKm { get => (double)GetValue(RadiusKmProperty); set => SetValue(RadiusKmProperty, value); }

    public event EventHandler<(double Latitude, double Longitude)>? LocationPicked;

    public WorldMap()
    {
        // Geography is never mirrored, whatever the language reads like.
        FlowDirection = FlowDirection.LeftToRight;
        Focusable = true;
        ClipToBounds = true;
        FocusVisualStyle = null;
    }

    private static IReadOnlyList<(double Lon, double Lat)[]> LoadRings()
    {
        using var stream = typeof(WorldMap).Assembly.GetManifestResourceStream("SockTuner.Assets.geo.world.txt");
        if (stream is null) return [];
        using var reader = new StreamReader(stream);
        var rings = new List<(double, double)[]>();
        while (reader.ReadLine() is { Length: > 0 } line)
        {
            rings.Add([.. line.Split(' ').Select(pair =>
            {
                var comma = pair.IndexOf(',');
                return (double.Parse(pair[..comma], CultureInfo.InvariantCulture), double.Parse(pair[(comma + 1)..], CultureInfo.InvariantCulture));
            })]);
        }

        return rings;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 720 : availableSize.Width;
        var height = width / AspectRatio;
        return new(width, double.IsInfinity(availableSize.Height) ? height : Math.Min(height, availableSize.Height));
    }

    private Point ToScreen(double latitude, double longitude) =>
        MapProjection.Project(latitude, longitude, ActualWidth * _zoom, ActualWidth * _zoom / AspectRatio) + _pan;

    private Brush Resource(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    protected override void OnRender(DrawingContext context)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        context.DrawRectangle(Resource("SubtleFillColorSecondaryBrush", Brushes.Transparent), null, new Rect(0, 0, width, height));

        var mapWidth = width * _zoom;
        var mapSize = new Size(mapWidth, mapWidth / AspectRatio);
        if (_land is null || _landSize != mapSize)
        {
            var geometry = new StreamGeometry();
            using (var stream = geometry.Open())
            {
                foreach (var ring in Rings.Value)
                {
                    stream.BeginFigure(MapProjection.Project(ring[0].Lat, ring[0].Lon, mapSize.Width, mapSize.Height), true, true);
                    stream.PolyLineTo([.. ring.Skip(1).Select(p => MapProjection.Project(p.Lat, p.Lon, mapSize.Width, mapSize.Height))], true, false);
                }
            }

            geometry.Freeze();
            (_land, _landSize) = (geometry, mapSize);
        }

        var land = Resource("ControlFillColorDefaultBrush", Brushes.LightGray);
        var border = new Pen(Resource("ControlStrokeColorDefaultBrush", Brushes.Gray), 0.6);
        context.PushTransform(new TranslateTransform(_pan.X, _pan.Y));
        context.DrawGeometry(land, border, _land);
        context.Pop();

        var accent = Resource("AccentFillColorDefaultBrush", Brushes.SteelBlue);
        var text = Resource("TextFillColorPrimaryBrush", Brushes.Black);
        var self = Markers.FirstOrDefault(marker => marker.Kind == MapMarkerKind.Self);
        if (self is not null && RadiusKm > 0)
        {
            // Degrees of latitude are ~111 km; longitude shrinks with cos(latitude) on this projection.
            var centre = ToScreen(self.Latitude, self.Longitude);
            var radiusY = RadiusKm / 111.2 / (MapProjection.North - MapProjection.South) * mapSize.Height;
            var radiusX = RadiusKm / (111.2 * Math.Max(0.05, Math.Cos(self.Latitude * Math.PI / 180))) / 360 * mapSize.Width;
            var fill = accent.Clone();
            fill.Opacity = 0.12;
            context.DrawEllipse(fill, new Pen(accent, 1.2) { DashStyle = DashStyles.Dash }, centre, radiusX, radiusY);
        }

        foreach (var marker in Markers.Where(marker => marker.Kind != MapMarkerKind.Self && marker.Link && self is not null))
            context.DrawLine(new Pen(accent, 1.5), ToScreen(self!.Latitude, self.Longitude), ToScreen(marker.Latitude, marker.Longitude));

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var marker in Markers)
        {
            var point = ToScreen(marker.Latitude, marker.Longitude);
            var markerBrush = marker.Kind switch
            {
                MapMarkerKind.Self => text,
                MapMarkerKind.Blocked => Resource("SystemFillColorCriticalBrush", Brushes.IndianRed),
                _ => accent
            };
            context.DrawEllipse(markerBrush, new Pen(Resource("SolidBackgroundFillColorBaseBrush", Brushes.White), 2), point, 6, 6);
            if (string.IsNullOrEmpty(marker.Label)) continue;
            var label = new FormattedText(marker.Label, CultureInfo.CurrentUICulture, FlowDirection,
                new Typeface("Segoe UI Variable Text, Segoe UI"), 12, text, dpi);
            var origin = new Point(Math.Min(point.X + 9, width - label.Width - 2), point.Y - label.Height / 2);
            context.DrawRoundedRectangle(Resource("SolidBackgroundFillColorBaseBrush", Brushes.White), null,
                new Rect(origin.X - 3, origin.Y - 1, label.Width + 6, label.Height + 2), 3, 3);
            context.DrawText(label, origin);
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ClampPan();
    }

    private void ZoomAt(Point anchor, double factor)
    {
        var zoom = Math.Clamp(_zoom * factor, 1, 12);
        // Keep the point under the cursor in place.
        _pan = (Vector)anchor - ((Vector)anchor - _pan) * (zoom / _zoom);
        _zoom = zoom;
        ClampPan();
        InvalidateVisual();
    }

    private void ClampPan()
    {
        var mapWidth = ActualWidth * _zoom;
        var mapHeight = mapWidth / AspectRatio;
        _pan = new(Math.Clamp(_pan.X, Math.Min(0, ActualWidth - mapWidth), 0),
            Math.Clamp(_pan.Y, Math.Min(0, ActualHeight - mapHeight), 0));
    }

    public void ResetView()
    {
        (_zoom, _pan) = (1, default);
        InvalidateVisual();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        ZoomAt(e.GetPosition(this), e.Delta > 0 ? 1.25 : 0.8);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        if (e.ClickCount == 2) { ResetView(); return; }
        (_dragStart, _dragged) = (e.GetPosition(this), false);
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        var position = e.GetPosition(this);
        if (!_dragged && (position - start).Length < 4) return;
        _dragged = true;
        _pan += position - start;
        _dragStart = position;
        ClampPan();
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        ReleaseMouseCapture();
        var start = _dragStart;
        _dragStart = null;
        if (_dragged || start is null || !IsPicking) return;
        var point = e.GetPosition(this) - _pan;
        var (latitude, longitude) = MapProjection.Unproject(point, ActualWidth * _zoom, ActualWidth * _zoom / AspectRatio);
        if (latitude is < MapProjection.South or > MapProjection.North) return;
        LocationPicked?.Invoke(this, (Math.Round(latitude, 1), Math.Round(longitude, 1)));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var centre = new Point(ActualWidth / 2, ActualHeight / 2);
        switch (e.Key)
        {
            case Key.Add or Key.OemPlus: ZoomAt(centre, 1.25); break;
            case Key.Subtract or Key.OemMinus: ZoomAt(centre, 0.8); break;
            case Key.D0 or Key.NumPad0: ResetView(); break;
            case Key.Left or Key.Right or Key.Up or Key.Down:
                _pan += e.Key switch { Key.Left => new Vector(40, 0), Key.Right => new Vector(-40, 0), Key.Up => new Vector(0, 40), _ => new Vector(0, -40) };
                ClampPan();
                InvalidateVisual();
                break;
            default: return;
        }

        e.Handled = true;
    }

    private void UpdateCursor() => Cursor = IsPicking ? Cursors.Cross : null;

    protected override AutomationPeer OnCreateAutomationPeer() => new SummaryAutomationPeer(this, () =>
        string.Join(". ", Markers.Select(marker => marker.Label).Where(label => !string.IsNullOrEmpty(label))));
}
