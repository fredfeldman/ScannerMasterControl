using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScannerMaster.App.ViewModels;
using ScannerMaster.Sdr;

namespace ScannerMaster.App.Controls;

/// <summary>
/// Spectrum (latest, average and max-hold traces) over a scrolling waterfall, drawn from a
/// <see cref="SignalFinder"/>'s grid about ten times a second. Found signals are marked along the top
/// (green new, blue known, grey ignored); clicking picks the nearest one.
/// </summary>
public sealed class SpectrumDisplay : FrameworkElement
{
    private const int WaterfallRows = 300;
    private const double AxisHeight = 18;
    private const double LeftMargin = 34;

    private static readonly Brush Background = Frozen(new SolidColorBrush(Color.FromRgb(0x0B, 0x0D, 0x12)));
    private static readonly Pen GridPen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x90, 0xA0)), 1));
    private static readonly Pen LatestPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x7C, 0xD8, 0xFF)), 1));
    private static readonly Pen AveragePen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x3D, 0xDC, 0x6B)), 1));
    private static readonly Pen MaxPen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xB5, 0x47)), 1));
    private static readonly Pen SelectedPen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0x60)), 1));
    private static readonly Pen CursorPen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)), 1) { DashStyle = DashStyles.Dash });
    private static readonly Brush LabelBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xA8, 0xB0, 0xBA)));
    private static readonly Brush NewBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x3D, 0xDC, 0x6B)));
    private static readonly Brush KnownBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x2F, 0x7D, 0xE1)));
    private static readonly Brush IgnoredBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x70, 0x70, 0x70)));
    private static readonly Typeface Face = new("Segoe UI");
    private static readonly int[] Palette = BuildPalette();

    private readonly DispatcherTimer _timer;
    private float[] _latest = [], _average = [], _max = [];
    private long _version = -1;
    private SignalFinder? _drawn;
    private float _lo = -110, _hi = -30;
    private WriteableBitmap? _waterfall;
    private int[] _wfPixels = [];
    private int _wfWidth;
    private Point? _mouse;
    private bool _snapRange = true;

    public SpectrumDisplay()
    {
        ClipToBounds = true;
        Focusable = false;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Render, (_, _) => Tick(), Dispatcher);
        Loaded += (_, _) => _timer.Start();
        Unloaded += (_, _) => _timer.Stop();
    }

    public static readonly DependencyProperty FinderProperty = DependencyProperty.Register(nameof(Finder), typeof(SignalFinder), typeof(SpectrumDisplay),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public SignalFinder? Finder
    {
        get => (SignalFinder?)GetValue(FinderProperty);
        set => SetValue(FinderProperty, value);
    }

    public static readonly DependencyProperty CandidatesProperty = DependencyProperty.Register(nameof(Candidates), typeof(IEnumerable), typeof(SpectrumDisplay),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>The found signals (<see cref="CandidateRow"/>s) to mark.</summary>
    public IEnumerable? Candidates
    {
        get => (IEnumerable?)GetValue(CandidatesProperty);
        set => SetValue(CandidatesProperty, value);
    }

    public static readonly DependencyProperty SelectedProperty = DependencyProperty.Register(nameof(Selected), typeof(CandidateRow), typeof(SpectrumDisplay),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public CandidateRow? Selected
    {
        get => (CandidateRow?)GetValue(SelectedProperty);
        set => SetValue(SelectedProperty, value);
    }

    private static T Frozen<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }

    // ------------------------------------------------------------------ data

    private void Tick()
    {
        var f = Finder;
        if (f is null) return;
        var width = Math.Max(1, (int)(ActualWidth - LeftMargin));
        lock (f.SyncRoot)
        {
            if (f == _drawn && f.Grid.Version == _version && width == _wfWidth) return;
            var g = f.Grid;
            if (_latest.Length != g.Length)
            {
                _latest = new float[g.Length];
                _average = new float[g.Length];
                _max = new float[g.Length];
            }
            Array.Copy(g.Latest, _latest, g.Length);
            Array.Copy(g.Average, _average, g.Length);
            Array.Copy(g.MaxHold, _max, g.Length);
            var changed = g.Version != _version || f != _drawn;
            _version = g.Version;
            if (f != _drawn)
            {
                ResetWaterfall(width);
                _snapRange = true;
            }
            _drawn = f;
            UpdateRange();
            if (width != _wfWidth) ResetWaterfall(width);
            if (changed) AddWaterfallLine();
        }
        InvalidateVisual();
    }

    /// <summary>Picks the dB range: from below the noise floor to above the strongest signal, eased so it doesn't jump.</summary>
    private void UpdateRange()
    {
        var values = _average.Where(v => !float.IsNaN(v)).ToArray();
        if (values.Length == 0) return;
        Array.Sort(values);
        var floor = values[values.Length / 10];
        var top = _max.Where(v => !float.IsNaN(v)).DefaultIfEmpty(floor + 60).Max();
        var lo = MathF.Floor((floor - 10) / 10) * 10;
        var hi = Math.Max(lo + 50, MathF.Ceiling((top + 5) / 10) * 10);
        _lo = _snapRange ? lo : _lo + 0.2f * (lo - _lo);
        _hi = _snapRange ? hi : _hi + 0.2f * (hi - _hi);
        _snapRange = false;
    }

    private void ResetWaterfall(int width)
    {
        _wfWidth = width;
        _wfPixels = new int[width * WaterfallRows];
        Array.Fill(_wfPixels, Palette[0]);
        _waterfall = new WriteableBitmap(width, WaterfallRows, 96, 96, PixelFormats.Bgr32, null);
        _waterfall.WritePixels(new Int32Rect(0, 0, width, WaterfallRows), _wfPixels, width * 4, 0);
    }

    private void AddWaterfallLine()
    {
        if (_waterfall is null) return;
        var w = _wfWidth;
        Array.Copy(_wfPixels, 0, _wfPixels, w, w * (WaterfallRows - 1));
        var column = Reduce(_latest, w);
        // The noise floor (about 10 dB above the bottom of the range) maps to near black.
        var bottom = _lo + 12;
        var scale = 255f / Math.Max(1, _hi - bottom);
        for (var x = 0; x < w; x++)
        {
            var v = column[x];
            _wfPixels[x] = float.IsNaN(v) ? Palette[0] : Palette[(int)Math.Clamp((v - bottom) * scale, 0, 255)];
        }
        _waterfall.WritePixels(new Int32Rect(0, 0, w, WaterfallRows), _wfPixels, w * 4, 0);
    }

    /// <summary>The strongest bin under each of <paramref name="columns"/> pixel columns.</summary>
    private static float[] Reduce(float[] bins, int columns)
    {
        var result = new float[columns];
        var n = bins.Length;
        for (var x = 0; x < columns; x++)
        {
            var a = (int)((long)x * n / columns);
            var b = Math.Max(a, (int)((long)(x + 1) * n / columns) - 1);
            var v = float.NaN;
            for (var i = a; i <= b && i < n; i++)
                if (!float.IsNaN(bins[i]) && (float.IsNaN(v) || bins[i] > v)) v = bins[i];
            result[x] = v;
        }
        return result;
    }

    private static int[] BuildPalette()
    {
        // Black → blue → cyan → yellow → red → white.
        (double At, byte R, byte G, byte B)[] stops = [(0, 0x05, 0x07, 0x10), (0.25, 0x10, 0x30, 0xA0), (0.5, 0x10, 0xC0, 0xD0), (0.72, 0xF0, 0xE0, 0x30), (0.9, 0xF0, 0x40, 0x20), (1, 0xFF, 0xFF, 0xFF)];
        var p = new int[256];
        for (var i = 0; i < 256; i++)
        {
            var t = i / 255.0;
            var k = 0;
            while (k < stops.Length - 2 && t > stops[k + 1].At) k++;
            var (a, b) = (stops[k], stops[k + 1]);
            var u = (t - a.At) / (b.At - a.At);
            int Mix(byte x, byte y) => (int)Math.Round(x + (y - x) * u);
            p[i] = (Mix(a.R, b.R) << 16) | (Mix(a.G, b.G) << 8) | Mix(a.B, b.B);
        }
        return p;
    }

    // ------------------------------------------------------------------ drawing

    private Rect SpectrumRect => new(LeftMargin, 4, Math.Max(1, ActualWidth - LeftMargin), Math.Max(10, ActualHeight * 0.45 - 4));
    private Rect WaterfallRect
    {
        get
        {
            var top = SpectrumRect.Bottom + AxisHeight;
            return new Rect(LeftMargin, top, Math.Max(1, ActualWidth - LeftMargin), Math.Max(1, ActualHeight - top));
        }
    }

    private double XOf(double hz, SpectrumGrid g, Rect r) => r.Left + (hz - g.StartHz) / (g.StopHz - g.StartHz) * r.Width;
    private double HzOf(double x, SpectrumGrid g, Rect r) => g.StartHz + (x - r.Left) / r.Width * (g.StopHz - g.StartHz);
    private double YOf(float db, Rect r) => r.Bottom - (db - _lo) / (_hi - _lo) * r.Height;

    private FormattedText Text(string s, double size = 10, Brush? brush = null) =>
        new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, size, brush ?? LabelBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Background, null, new Rect(0, 0, ActualWidth, ActualHeight));
        var f = Finder;
        if (f is null || _drawn != f || _latest.Length == 0)
        {
            dc.DrawText(Text("Start a sweep to see the spectrum and waterfall here.", 13), new Point(LeftMargin + 12, 16));
            return;
        }
        var g = f.Grid;
        var r = SpectrumRect;

        // dB grid.
        for (var db = MathF.Ceiling(_lo / 10) * 10; db <= _hi; db += 10)
        {
            var y = YOf(db, r);
            dc.DrawLine(GridPen, new Point(r.Left, y), new Point(r.Right, y));
            var t = Text($"{db:0}");
            dc.DrawText(t, new Point(LeftMargin - t.Width - 4, y - t.Height / 2));
        }

        // Frequency axis.
        var span = g.StopHz - g.StartHz;
        var step = NiceStep(span / Math.Max(1, r.Width / 90));
        for (var hz = Math.Ceiling(g.StartHz / step) * step; hz <= g.StopHz; hz += step)
        {
            var x = XOf(hz, g, r);
            dc.DrawLine(GridPen, new Point(x, r.Top), new Point(x, r.Bottom));
            var t = Text(FormatMHz(hz, step));
            dc.DrawText(t, new Point(Math.Clamp(x - t.Width / 2, r.Left, r.Right - t.Width), r.Bottom + 2));
        }

        // Traces.
        var columns = Math.Max(1, (int)r.Width);
        DrawTrace(dc, Reduce(_max, columns), MaxPen, r);
        DrawTrace(dc, Reduce(_average, columns), AveragePen, r);
        DrawTrace(dc, Reduce(_latest, columns), LatestPen, r);

        // Waterfall.
        if (_waterfall is not null) dc.DrawImage(_waterfall, WaterfallRect);

        // Found signals along the top, and the selected one through both panes.
        if (Candidates is not null)
            foreach (var c in Candidates.OfType<CandidateRow>())
            {
                var x = XOf(c.ChannelHz, g, r);
                var brush = c.Info.Status switch { CandidateStatus.Known => KnownBrush, CandidateStatus.Ignored => IgnoredBrush, _ => NewBrush };
                dc.DrawRectangle(brush, null, new Rect(x - 1.5, r.Top, 3, c.IsOn ? 9 : 5));
            }
        if (Selected is { } sel)
        {
            var x = XOf(sel.ChannelHz, g, r);
            dc.DrawLine(SelectedPen, new Point(x, r.Top), new Point(x, ActualHeight));
            var t = Text($"{sel.Frequency} MHz  {sel.Name}", 11, Brushes.White);
            dc.DrawText(t, new Point(Math.Clamp(x + 4, r.Left, r.Right - t.Width), r.Top + 10));
        }

        // Cursor readout.
        if (_mouse is { } m && m.X >= r.Left)
        {
            dc.DrawLine(CursorPen, new Point(m.X, r.Top), new Point(m.X, r.Bottom));
            var hz = HzOf(m.X, g, r);
            var i = Math.Clamp(g.IndexOf(hz), 0, _latest.Length - 1);
            var level = float.IsNaN(_latest[i]) ? "" : $"  {_latest[i]:0} dB";
            var t = Text($"{hz / 1e6:0.00000} MHz{level}", 11, Brushes.White);
            dc.DrawText(t, new Point(Math.Clamp(m.X + 6, r.Left, r.Right - t.Width), r.Bottom - t.Height - 2));
        }
    }

    private void DrawTrace(DrawingContext dc, float[] column, Pen pen, Rect r)
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            var open = false;
            for (var x = 0; x < column.Length; x++)
            {
                if (float.IsNaN(column[x]))
                {
                    open = false;
                    continue;
                }
                var p = new Point(r.Left + x + 0.5, Math.Clamp(YOf(column[x], r), r.Top, r.Bottom));
                if (!open) ctx.BeginFigure(p, false, false);
                else ctx.LineTo(p, true, false);
                open = true;
            }
        }
        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }

    private static double NiceStep(double raw)
    {
        double[] steps = [1e3, 2e3, 5e3, 10e3, 12.5e3, 25e3, 50e3, 100e3, 250e3, 500e3, 1e6, 2e6, 5e6, 10e6, 20e6, 50e6, 100e6, 200e6, 500e6, 1e9];
        return steps.FirstOrDefault(s => s >= raw, 1e9);
    }

    private static string FormatMHz(double hz, double step) =>
        (hz / 1e6).ToString(step >= 1e6 ? "0" : step >= 100e3 ? "0.0" : step >= 10e3 ? "0.00" : "0.000", CultureInfo.CurrentCulture);

    // ------------------------------------------------------------------ mouse

    protected override void OnMouseMove(MouseEventArgs e)
    {
        _mouse = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _mouse = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Finder is not { } f || Candidates is null) return;
        var r = SpectrumRect;
        var x = e.GetPosition(this).X;
        CandidateRow? best = null;
        var bestDistance = 8.0;   // pixels
        foreach (var c in Candidates.OfType<CandidateRow>())
        {
            var d = Math.Abs(XOf(c.ChannelHz, f.Grid, r) - x);
            if (d < bestDistance)
            {
                best = c;
                bestDistance = d;
            }
        }
        if (best is not null) Selected = best;
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width, double.IsInfinity(availableSize.Height) ? 360 : availableSize.Height);
}
