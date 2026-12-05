using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using ScannerMaster.App.ViewModels;

namespace ScannerMaster.App.Views;

/// <summary>
/// A plain map of the APRS stations heard: each station's latest position, its recent track and its name, over a
/// latitude/longitude grid (no map tiles, so it works offline). Wheel to zoom, drag to move, click a station to
/// select it, double-click to fit every station in view.
/// </summary>
public sealed class AprsMap : FrameworkElement
{
    public static readonly DependencyProperty StationsProperty = DependencyProperty.Register(
        nameof(Stations), typeof(IEnumerable), typeof(AprsMap), new FrameworkPropertyMetadata(null, OnStationsChanged));

    public static readonly DependencyProperty SelectedStationProperty = DependencyProperty.Register(
        nameof(SelectedStation), typeof(AprsStation), typeof(AprsMap),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush Back = Freeze(new SolidColorBrush(Color.FromRgb(0x14, 0x17, 0x1B)));
    private static readonly Pen Grid = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), 1));
    private static readonly Brush GridText = Freeze(new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)));
    private static readonly Pen Track = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x90, 0x5A, 0xB4, 0xFF)), 1.5));
    private static readonly Brush Dot = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xB5, 0x47)));
    private static readonly Brush Moving = Freeze(new SolidColorBrush(Color.FromRgb(0x3D, 0xDC, 0x6B)));
    private static readonly Brush Label = Freeze(new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xE8)));
    private static readonly Pen Ring = Freeze(new Pen(Brushes.White, 2));
    private static readonly Typeface Face = new("Segoe UI");

    private double _centerLat = double.NaN, _centerLon;
    private double _pixelsPerDegree = 2000;
    private Point? _dragFrom;
    private bool _dragged;

    public AprsMap()
    {
        ClipToBounds = true;
        Focusable = true;
        AutomationProperties.SetName(this, "Map of stations heard");
    }

    public IEnumerable? Stations
    {
        get => (IEnumerable?)GetValue(StationsProperty);
        set => SetValue(StationsProperty, value);
    }

    public AprsStation? SelectedStation
    {
        get => (AprsStation?)GetValue(SelectedStationProperty);
        set => SetValue(SelectedStationProperty, value);
    }

    private static T Freeze<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }

    private static void OnStationsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var map = (AprsMap)d;
        if (e.OldValue is INotifyCollectionChanged oldList) oldList.CollectionChanged -= map.OnListChanged;
        if (e.OldValue is IEnumerable oldItems) foreach (var s in oldItems.OfType<AprsStation>()) s.PropertyChanged -= map.OnStationChanged;
        if (e.NewValue is INotifyCollectionChanged newList) newList.CollectionChanged += map.OnListChanged;
        if (e.NewValue is IEnumerable newItems) foreach (var s in newItems.OfType<AprsStation>()) s.PropertyChanged += map.OnStationChanged;
        map._centerLat = double.NaN;   // fit the new list
        map.InvalidateVisual();
    }

    private void OnListChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null) foreach (var s in e.OldItems.OfType<AprsStation>()) s.PropertyChanged -= OnStationChanged;
        if (e.NewItems is not null) foreach (var s in e.NewItems.OfType<AprsStation>()) s.PropertyChanged += OnStationChanged;
        if (e.Action == NotifyCollectionChangedAction.Reset && Stations is not null)
            foreach (var s in Stations.OfType<AprsStation>()) { s.PropertyChanged -= OnStationChanged; s.PropertyChanged += OnStationChanged; }
        InvalidateVisual();
    }

    private void OnStationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AprsStation.LastPosition)) InvalidateVisual();
    }

    private List<AprsStation> Placed() =>
        Stations?.OfType<AprsStation>().Where(s => s.Latitude is not null && s.Longitude is not null).ToList() ?? [];

    /// <summary>Zooms and moves so every station is in view.</summary>
    public void Fit()
    {
        var placed = Placed();
        if (placed.Count == 0 || ActualWidth < 20 || ActualHeight < 20) return;
        var lats = placed.SelectMany(s => s.Track.Select(t => t.Lat)).ToList();
        var lons = placed.SelectMany(s => s.Track.Select(t => t.Lon)).ToList();
        double minLat = lats.Min(), maxLat = lats.Max(), minLon = lons.Min(), maxLon = lons.Max();
        _centerLat = (minLat + maxLat) / 2;
        _centerLon = (minLon + maxLon) / 2;
        var cos = Math.Max(0.05, Math.Cos(_centerLat * Math.PI / 180));
        var spanX = Math.Max(0.02, (maxLon - minLon) * cos);
        var spanY = Math.Max(0.02, maxLat - minLat);
        _pixelsPerDegree = Math.Clamp(Math.Min((ActualWidth - 80) / spanX, (ActualHeight - 60) / spanY), 0.5, 2_000_000);
        InvalidateVisual();
    }

    private double Cos => Math.Max(0.05, Math.Cos(_centerLat * Math.PI / 180));

    private Point ToScreen(double lat, double lon) => new(
        ActualWidth / 2 + (lon - _centerLon) * Cos * _pixelsPerDegree,
        ActualHeight / 2 - (lat - _centerLat) * _pixelsPerDegree);

    private (double Lat, double Lon) FromScreen(Point p) => (
        _centerLat - (p.Y - ActualHeight / 2) / _pixelsPerDegree,
        _centerLon + (p.X - ActualWidth / 2) / (Cos * _pixelsPerDegree));

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Back, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (double.IsNaN(_centerLat)) Fit();
        var placed = Placed();
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (placed.Count == 0 || double.IsNaN(_centerLat))
        {
            var empty = new FormattedText("Stations with a position will appear here.", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, 13, GridText, dpi);
            dc.DrawText(empty, new Point((ActualWidth - empty.Width) / 2, (ActualHeight - empty.Height) / 2));
            return;
        }

        DrawGrid(dc, dpi);

        var selected = SelectedStation;
        foreach (var s in placed)
        {
            if (s.Track.Count < 2) continue;
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(ToScreen(s.Track[0].Lat, s.Track[0].Lon), false, false);
                for (var i = 1; i < s.Track.Count; i++) g.LineTo(ToScreen(s.Track[i].Lat, s.Track[i].Lon), true, false);
            }
            geo.Freeze();
            dc.DrawGeometry(null, Track, geo);
        }
        foreach (var s in placed)
        {
            var p = ToScreen(s.Latitude!.Value, s.Longitude!.Value);
            if (p.X < -50 || p.Y < -20 || p.X > ActualWidth + 50 || p.Y > ActualHeight + 20) continue;
            var moving = s.LastPosition?.Packet.SpeedKnots is > 1;
            dc.DrawEllipse(moving ? Moving : Dot, ReferenceEquals(s, selected) ? Ring : null, p, 5, 5);
            var text = new FormattedText(s.Name, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, 11, Label, dpi);
            dc.DrawText(text, new Point(p.X + 8, p.Y - text.Height / 2));
        }
    }

    private void DrawGrid(DrawingContext dc, double dpi)
    {
        var (top, left) = FromScreen(new Point(0, 0));
        var (bottom, right) = FromScreen(new Point(ActualWidth, ActualHeight));
        var step = NiceStep((top - bottom) / 6);
        for (var lat = Math.Floor(bottom / step) * step; lat <= top; lat += step)
        {
            var y = ToScreen(lat, _centerLon).Y;
            dc.DrawLine(Grid, new Point(0, y), new Point(ActualWidth, y));
            if (y > ActualHeight - 30) continue;   // leave the corner to the longitude labels
            dc.DrawText(new FormattedText(Deg(lat, step, 'N', 'S'), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, 10, GridText, dpi), new Point(4, y + 1));
        }
        var lonStep = NiceStep((right - left) / 8);
        for (var lon = Math.Floor(left / lonStep) * lonStep; lon <= right; lon += lonStep)
        {
            var x = ToScreen(_centerLat, lon).X;
            dc.DrawLine(Grid, new Point(x, 0), new Point(x, ActualHeight));
            dc.DrawText(new FormattedText(Deg(lon, lonStep, 'E', 'W'), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, 10, GridText, dpi), new Point(x + 3, ActualHeight - 16));
        }
    }

    private static double NiceStep(double raw)
    {
        if (raw <= 0) return 1;
        var p = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var m = raw / p;
        return (m < 2 ? 1 : m < 5 ? 2 : 5) * p;
    }

    private static string Deg(double v, double step, char pos, char neg)
    {
        var decimals = Math.Clamp((int)Math.Ceiling(-Math.Log10(step)), 0, 5);
        return Math.Abs(v).ToString("F" + decimals, CultureInfo.InvariantCulture) + "°" + (v >= 0 ? pos : neg);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (double.IsNaN(_centerLat)) return;
        var at = e.GetPosition(this);
        var (lat, lon) = FromScreen(at);
        _pixelsPerDegree = Math.Clamp(_pixelsPerDegree * (e.Delta > 0 ? 1.25 : 0.8), 0.5, 2_000_000);
        // Keep the point under the cursor where it was.
        var moved = ToScreen(lat, lon);
        _centerLon += (moved.X - at.X) / (Cos * _pixelsPerDegree);
        _centerLat -= (moved.Y - at.Y) / _pixelsPerDegree;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        if (e.ClickCount == 2)
        {
            Fit();
            e.Handled = true;
            return;
        }
        _dragFrom = e.GetPosition(this);
        _dragged = false;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragFrom is not { } from || double.IsNaN(_centerLat)) return;
        var now = e.GetPosition(this);
        var d = now - from;
        if (!_dragged && d.Length < 3) return;
        _dragged = true;
        _centerLon -= d.X / (Cos * _pixelsPerDegree);
        _centerLat += d.Y / _pixelsPerDegree;
        _dragFrom = now;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var at = e.GetPosition(this);
        ReleaseMouseCapture();
        var click = !_dragged;
        _dragFrom = null;
        if (!click || double.IsNaN(_centerLat)) return;
        AprsStation? nearest = null;
        var best = 12.0;
        foreach (var s in Placed())
        {
            var dist = (ToScreen(s.Latitude!.Value, s.Longitude!.Value) - at).Length;
            if (dist < best) { best = dist; nearest = s; }
        }
        if (nearest is not null) SelectedStation = nearest;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new MapPeer(this);

    /// <summary>Makes the map visible to screen readers and UI Automation, named by <see cref="AutomationProperties.NameProperty"/>.</summary>
    private sealed class MapPeer(AprsMap owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(AprsMap);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override string GetHelpTextCore() =>
            $"{((AprsMap)Owner).Placed().Count} stations with a position. Wheel to zoom, drag to move, double-click to fit.";
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (!sizeInfo.PreviousSize.IsEmpty && sizeInfo.PreviousSize.Width < 20) _centerLat = double.NaN;
    }
}
