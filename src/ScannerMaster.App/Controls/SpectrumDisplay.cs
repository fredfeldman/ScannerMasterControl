using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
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
/// (green new, blue known, grey ignored); clicking picks the nearest one. The user's own channels are
/// ticked along the frequency axis. Zoom with the wheel, a double-click or by dragging across a range;
/// right-click shows the whole sweep again. The waterfall keeps its history through zooming.
/// </summary>
public sealed class SpectrumDisplay : FrameworkElement
{
    private const int WaterfallRows = 300;
    private const double AxisHeight = 18;
    private const double LeftMargin = 34;
    private const int HistoryColumns = 8192;

    private static readonly Brush Background = Frozen(new SolidColorBrush(Color.FromRgb(0x0B, 0x0D, 0x12)));
    private static readonly Pen GridPen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x90, 0xA0)), 1));
    private static readonly Pen LatestPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x7C, 0xD8, 0xFF)), 1));
    private static readonly Pen AveragePen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x3D, 0xDC, 0x6B)), 1));
    private static readonly Pen MaxPen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xB5, 0x47)), 1));
    private static readonly Pen SelectedPen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0x60)), 1));
    private static readonly Brush ThresholdBrush = Frozen(new SolidColorBrush(Color.FromArgb(0xD0, 0xFF, 0x6E, 0xC7)));
    private static readonly Pen ThresholdPen = Frozen(new Pen(ThresholdBrush, 1.2) { DashStyle = new DashStyle([6, 4], 0) });
    private static readonly Pen CursorPen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)), 1) { DashStyle = DashStyles.Dash });
    private static readonly Brush LabelBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xA8, 0xB0, 0xBA)));
    private static readonly Brush NewBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x3D, 0xDC, 0x6B)));
    private static readonly Brush KnownBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x2F, 0x7D, 0xE1)));
    private static readonly Brush IgnoredBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x70, 0x70, 0x70)));
    private static readonly Brush ListedBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x6F, 0xA8, 0xFF)));
    private static readonly Brush DragBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)));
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

    // Waterfall history: the newest line first, each the whole sweep at up to HistoryColumns columns.
    private readonly float[][] _history = new float[WaterfallRows][];
    private int _historyCount, _historyHead;
    private FrequencyWindow _wfView;

    // Mouse drag to zoom.
    private double? _dragFrom;
    private bool _dragging;

    public SpectrumDisplay()
    {
        ClipToBounds = true;
        // Focusable, so it can be zoomed, panned and its threshold set from the keyboard (see OnKeyDown).
        Focusable = true;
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

    public static readonly DependencyProperty KnownChannelsProperty = DependencyProperty.Register(nameof(KnownChannels), typeof(IReadOnlyList<NamedChannel>), typeof(SpectrumDisplay),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>The user's own channels (from the frequency lists), by frequency, ticked along the axis.</summary>
    public IReadOnlyList<NamedChannel>? KnownChannels
    {
        get => (IReadOnlyList<NamedChannel>?)GetValue(KnownChannelsProperty);
        set => SetValue(KnownChannelsProperty, value);
    }

    public static readonly DependencyProperty ThresholdDbProperty = DependencyProperty.Register(nameof(ThresholdDb), typeof(double), typeof(SpectrumDisplay),
        new FrameworkPropertyMetadata(10.0, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    /// <summary>
    /// How far above the noise floor a signal must be to count. Drawn as a dashed line along the noise floor, which
    /// can be dragged up and down.
    /// </summary>
    public double ThresholdDb
    {
        get => (double)GetValue(ThresholdDbProperty);
        set => SetValue(ThresholdDbProperty, value);
    }

    public static readonly DependencyProperty ViewProperty = DependencyProperty.Register(nameof(View), typeof(FrequencyWindow?), typeof(SpectrumDisplay),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((SpectrumDisplay)d).OnViewChanged()));

    /// <summary>The zoomed range shown, or null for the whole sweep.</summary>
    public FrequencyWindow? View
    {
        get => (FrequencyWindow?)GetValue(ViewProperty);
        set => SetValue(ViewProperty, value);
    }

    private void OnViewChanged()
    {
        if (_drawn is null) return;
        RebuildWaterfall();
    }

    /// <summary>The range drawn: the zoomed view, kept inside the sweep, or the whole sweep.</summary>
    private FrequencyWindow Shown(SpectrumGrid g)
    {
        var all = FrequencyWindow.Of(g);
        return View is { } v && v.StartHz < g.StopHz && v.StopHz > g.StartHz ? v.Within(all, MinSpan(g)) : all;
    }

    /// <summary>Zoom no further than about 40 bins across the screen.</summary>
    private static double MinSpan(SpectrumGrid g) => Math.Max(g.BinHz * 40, 10_000);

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
                _historyCount = 0;
                _historyHead = 0;
                _snapRange = true;
                if (View is { } v && (v.StopHz <= g.StartHz || v.StartHz >= g.StopHz)) View = null;
            }
            _drawn = f;
            UpdateRange();
            if (changed) AddHistory();
            if (width != _wfWidth || Shown(g) != _wfView) ResetWaterfall(width);
            else if (changed) AddWaterfallLine();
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

    private void AddHistory()
    {
        var columns = Math.Min(_latest.Length, HistoryColumns);
        _historyHead = (_historyHead + WaterfallRows - 1) % WaterfallRows;
        _history[_historyHead] = columns == _latest.Length ? (float[])_latest.Clone() : Reduce(_latest, columns);
        _historyCount = Math.Min(_historyCount + 1, WaterfallRows);
    }

    private void RebuildWaterfall()
    {
        if (_drawn is null) return;
        lock (_drawn.SyncRoot) ResetWaterfall(Math.Max(1, (int)(ActualWidth - LeftMargin)));
        InvalidateVisual();
    }

    /// <summary>Redraws the whole waterfall from the history for the range shown now.</summary>
    private void ResetWaterfall(int width)
    {
        _wfWidth = width;
        _wfPixels = new int[width * WaterfallRows];
        Array.Fill(_wfPixels, Palette[0]);
        _waterfall = new WriteableBitmap(width, WaterfallRows, 96, 96, PixelFormats.Bgr32, null);
        if (_drawn is { } f)
        {
            _wfView = Shown(f.Grid);
            for (var line = 0; line < _historyCount; line++) PaintLine(line, _history[(_historyHead + line) % WaterfallRows]);
        }
        _waterfall.WritePixels(new Int32Rect(0, 0, width, WaterfallRows), _wfPixels, width * 4, 0);
    }

    private void AddWaterfallLine()
    {
        if (_waterfall is null || _historyCount == 0) return;
        var w = _wfWidth;
        Array.Copy(_wfPixels, 0, _wfPixels, w, w * (WaterfallRows - 1));
        PaintLine(0, _history[_historyHead]);
        _waterfall.WritePixels(new Int32Rect(0, 0, w, WaterfallRows), _wfPixels, w * 4, 0);
    }

    /// <summary>Colours waterfall line <paramref name="line"/> (0 = top) from one history line, over the range shown.</summary>
    private void PaintLine(int line, float[] bins)
    {
        if (_drawn is not { } f) return;
        var g = f.Grid;
        var w = _wfWidth;
        var column = ReduceRange(bins, w, IndexIn(bins.Length, g, _wfView.StartHz), IndexIn(bins.Length, g, _wfView.StopHz));
        // The noise floor (about 10 dB above the bottom of the range) maps to near black.
        var bottom = _lo + 12;
        var scale = 255f / Math.Max(1, _hi - bottom);
        var row = line * w;
        for (var x = 0; x < w; x++)
        {
            var v = column[x];
            _wfPixels[row + x] = float.IsNaN(v) ? Palette[0] : Palette[(int)Math.Clamp((v - bottom) * scale, 0, 255)];
        }
    }

    /// <summary>Position of <paramref name="hz"/> in an array of <paramref name="length"/> bins covering the whole sweep.</summary>
    private static double IndexIn(int length, SpectrumGrid g, double hz) => (hz - g.StartHz) / (g.StopHz - g.StartHz) * length;

    /// <summary>The strongest bin under each of <paramref name="columns"/> pixel columns, for bins <paramref name="from"/> to <paramref name="to"/> (fractional).</summary>
    private static float[] ReduceRange(float[] bins, int columns, double from, double to)
    {
        var result = new float[columns];
        var n = bins.Length;
        var per = (to - from) / columns;
        for (var x = 0; x < columns; x++)
        {
            var a = (int)Math.Floor(from + x * per);
            var b = Math.Max(a, (int)Math.Ceiling(from + (x + 1) * per) - 1);
            var v = float.NaN;
            for (var i = Math.Max(0, a); i <= b && i < n; i++)
                if (!float.IsNaN(bins[i]) && (float.IsNaN(v) || bins[i] > v)) v = bins[i];
            result[x] = v;
        }
        return result;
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

    private double XOf(double hz, SpectrumGrid g, Rect r)
    {
        var v = Shown(g);
        return r.Left + (hz - v.StartHz) / v.SpanHz * r.Width;
    }

    private double HzOf(double x, SpectrumGrid g, Rect r)
    {
        var v = Shown(g);
        return v.StartHz + (x - r.Left) / r.Width * v.SpanHz;
    }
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
        var view = Shown(g);
        var span = view.SpanHz;
        var step = NiceStep(span / Math.Max(1, r.Width / 90));
        for (var hz = Math.Ceiling(view.StartHz / step) * step; hz <= view.StopHz; hz += step)
        {
            var x = XOf(hz, g, r);
            dc.DrawLine(GridPen, new Point(x, r.Top), new Point(x, r.Bottom));
            var t = Text(FormatMHz(hz, step));
            dc.DrawText(t, new Point(Math.Clamp(x - t.Width / 2, r.Left, r.Right - t.Width), r.Bottom + 2));
        }

        // Traces.
        var columns = Math.Max(1, (int)r.Width);
        var (from, to) = (IndexIn(_latest.Length, g, view.StartHz), IndexIn(_latest.Length, g, view.StopHz));
        DrawTrace(dc, ReduceRange(_max, columns, from, to), MaxPen, r);
        DrawTrace(dc, ReduceRange(_average, columns, from, to), AveragePen, r);
        DrawTrace(dc, ReduceRange(_latest, columns, from, to), LatestPen, r);

        // The threshold: the noise floor plus the threshold, dashed, with its value at the right-hand end.
        _floorColumns = FloorColumns(f, view, columns);
        var threshold = (float)ThresholdDb;
        DrawTrace(dc, _floorColumns.Select(v => v + threshold).ToArray(), ThresholdPen, r);
        var lastFloor = _floorColumns.LastOrDefault(v => !float.IsNaN(v));
        if (!float.IsNaN(lastFloor) && _floorColumns.Length > 0)
        {
            var label = Text($"threshold {ThresholdDb:0} dB{(_thresholdDrag ? "" : " · drag to change")}", 10, ThresholdBrush);
            var y = Math.Clamp(YOf(lastFloor + threshold, r) - label.Height - 1, r.Top, r.Bottom - label.Height);
            dc.DrawText(label, new Point(r.Right - label.Width - 4, y));
        }

        // The user's own channels, ticked up from the axis; named when there's room.
        if (KnownChannels is { Count: > 0 } known)
        {
            var inView = known.Where(k => view.Contains(k.Hz)).ToList();
            var named = inView.Count > 0 && r.Width / inView.Count >= 70;
            foreach (var k in inView)
            {
                var x = XOf(k.Hz, g, r);
                dc.DrawRectangle(ListedBrush, null, new Rect(x - 1, r.Bottom - 6, 2, 6));
                if (!named || string.IsNullOrEmpty(k.Name)) continue;
                var t = Text(k.Name, 9, ListedBrush);
                dc.DrawText(t, new Point(Math.Clamp(x - t.Width / 2, r.Left, r.Right - t.Width), r.Bottom - 7 - t.Height));
            }
        }

        // Waterfall.
        if (_waterfall is not null) dc.DrawImage(_waterfall, WaterfallRect);

        // Found signals along the top, and the selected one through both panes.
        if (Candidates is not null)
            foreach (var c in Candidates.OfType<CandidateRow>())
            {
                if (!view.Contains(c.ChannelHz)) continue;
                var x = XOf(c.ChannelHz, g, r);
                var brush = c.Info.Status switch { CandidateStatus.Known => KnownBrush, CandidateStatus.Ignored => IgnoredBrush, _ => NewBrush };
                dc.DrawRectangle(brush, null, new Rect(x - 1.5, r.Top, 3, c.IsOn ? 9 : 5));
            }
        if (Selected is { } sel && view.Contains(sel.ChannelHz))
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
            var listed = KnownChannels?.Where(k => Math.Abs(XOf(k.Hz, g, r) - m.X) <= 4).MinBy(k => Math.Abs(k.Hz - hz));
            var name = listed is null ? "" : $"  · {listed.Name} {listed.Hz / 1e6:0.00000}";
            var t = Text($"{hz / 1e6:0.00000} MHz{level}{name}", 11, Brushes.White);
            dc.DrawText(t, new Point(Math.Clamp(m.X + 6, r.Left, r.Right - t.Width), r.Bottom - t.Height - 2));
        }

        // The range being dragged out, and a note while zoomed in.
        if (_dragging && _dragFrom is { } a && _mouse is { } p)
        {
            var (x1, x2) = (Math.Clamp(Math.Min(a, p.X), r.Left, r.Right), Math.Clamp(Math.Max(a, p.X), r.Left, r.Right));
            dc.DrawRectangle(DragBrush, null, new Rect(x1, r.Top, x2 - x1, ActualHeight - r.Top));
        }
        if (view != FrequencyWindow.Of(g))
        {
            var t = Text($"Zoomed to {view.StartHz / 1e6:0.###}-{view.StopHz / 1e6:0.###} MHz · right-click for the whole sweep", 10, Brushes.White);
            dc.DrawText(t, new Point(r.Right - t.Width - 4, r.Top + 2));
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
        if (_thresholdDrag)
        {
            SetThresholdFrom(_mouse.Value);
            return;
        }
        if (_dragFrom is { } a && Math.Abs(_mouse.Value.X - a) > 4) _dragging = true;
        Cursor = _dragFrom is null && NearThreshold(_mouse.Value) ? Cursors.SizeNS : null;
        InvalidateVisual();
    }

    // ------------------------------------------------------------------ threshold line

    private float[] _floorColumns = [];
    private bool _thresholdDrag;
    private float _dragFloor = float.NaN;

    /// <summary>The noise floor under each screen column of the range shown (NaN where nothing was seen yet).</summary>
    private static float[] FloorColumns(SignalFinder f, FrequencyWindow view, int columns)
    {
        var floor = new float[columns];
        lock (f.SyncRoot)
            for (var x = 0; x < columns; x++)
                floor[x] = f.Grid.FloorAt(view.StartHz + (x + 0.5) / columns * view.SpanHz);
        return floor;
    }

    private float FloorUnder(Point p)
    {
        var r = SpectrumRect;
        var x = (int)Math.Floor(p.X - r.Left);
        return x >= 0 && x < _floorColumns.Length ? _floorColumns[x] : float.NaN;
    }

    /// <summary>Whether the point is on (within 5 pixels of) the threshold line.</summary>
    private bool NearThreshold(Point p)
    {
        var r = SpectrumRect;
        if (Finder is null || p.X < r.Left || p.Y < r.Top || p.Y > r.Bottom) return false;
        var floor = FloorUnder(p);
        return !float.IsNaN(floor) && Math.Abs(YOf(floor + (float)ThresholdDb, r) - p.Y) <= 5;
    }

    private void SetThresholdFrom(Point p)
    {
        if (float.IsNaN(_dragFloor)) return;
        var r = SpectrumRect;
        var db = _lo + (r.Bottom - p.Y) / r.Height * (_hi - _lo);
        ThresholdDb = Math.Clamp(Math.Round(db - _dragFloor), SignalFinder.MinThresholdDb, SignalFinder.MaxThresholdDb);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _mouse = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        if (Finder is not { } f || _drawn != f) return;
        var x = e.GetPosition(this).X;
        if (x < LeftMargin) return;
        if (e.ClickCount == 1 && NearThreshold(e.GetPosition(this)))
        {
            // Drag the threshold line up or down, measured from the noise floor where it was picked up.
            _dragFloor = FloorUnder(e.GetPosition(this));
            _thresholdDrag = true;
            CaptureMouse();
            e.Handled = true;
            return;
        }
        if (e.ClickCount == 2)
        {
            // Double-click: zoom in four times around the point.
            Zoom(f.Grid, HzOf(x, f.Grid, SpectrumRect), 0.25);
            _dragFrom = null;
            e.Handled = true;
            return;
        }
        _dragFrom = x;
        _dragging = false;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        // Another window or a toast took the mouse mid-drag: end the drag, or the line would follow the mouse unpressed.
        if (!_thresholdDrag) return;
        _thresholdDrag = false;
        _dragFloor = float.NaN;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_thresholdDrag)
        {
            _thresholdDrag = false;
            ReleaseMouseCapture();
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        var from = _dragFrom;
        var dragged = _dragging;
        _dragFrom = null;
        _dragging = false;
        ReleaseMouseCapture();
        if (Finder is not { } f || _drawn != f || from is not { } a) return;
        var r = SpectrumRect;
        var x = e.GetPosition(this).X;
        if (dragged)
        {
            // Drag: zoom to the range dragged across.
            View = FrequencyWindow.Between(HzOf(Math.Clamp(a, r.Left, r.Right), f.Grid, r), HzOf(Math.Clamp(x, r.Left, r.Right), f.Grid, r),
                FrequencyWindow.Of(f.Grid), MinSpan(f.Grid));
        }
        else if (Candidates is not null)
        {
            // Click: pick the nearest found signal.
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
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        if (View is null) return;
        View = null;
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Finder is not { } f || _drawn != f) return;
        var x = e.GetPosition(this).X;
        if (x < LeftMargin) return;
        Zoom(f.Grid, HzOf(x, f.Grid, SpectrumRect), e.Delta > 0 ? 0.8 : 1.25);
        e.Handled = true;
    }

    /// <summary>
    /// Keyboard: + and − zoom around the middle, Left and Right pan, Home or Esc show the whole sweep, Up and Down move
    /// the threshold by 1 dB.
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Finder is not { } f || _drawn != f || e.Handled) return;
        var g = f.Grid;
        var shown = Shown(g);
        switch (e.Key)
        {
            case Key.Add or Key.OemPlus:
                Zoom(g, (shown.StartHz + shown.StopHz) / 2, 0.8);
                break;
            case Key.Subtract or Key.OemMinus:
                Zoom(g, (shown.StartHz + shown.StopHz) / 2, 1.25);
                break;
            case Key.Left or Key.Right when View is { } v:
            {
                var step = v.SpanHz * 0.2 * (e.Key == Key.Left ? -1 : 1);
                View = new FrequencyWindow(v.StartHz + step, v.StopHz + step).Within(FrequencyWindow.Of(g), MinSpan(g));
                break;
            }
            case Key.Home or Key.Escape when View is not null:
                View = null;
                break;
            case Key.Up or Key.Down:
                ThresholdDb = Math.Clamp(ThresholdDb + (e.Key == Key.Up ? 1 : -1), SignalFinder.MinThresholdDb, SignalFinder.MaxThresholdDb);
                break;
            default:
                return;
        }
        InvalidateVisual();
        e.Handled = true;
    }

    private void Zoom(SpectrumGrid g, double atHz, double factor)
    {
        var all = FrequencyWindow.Of(g);
        var next = Shown(g).ZoomAt(atHz, factor, all, MinSpan(g));
        View = next.SpanHz >= all.SpanHz - 1 ? null : next;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new SpectrumPeer(this);

    /// <summary>Makes the spectrum visible to screen readers and UI Automation (it can take keyboard focus).</summary>
    private sealed class SpectrumPeer(SpectrumDisplay owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(SpectrumDisplay);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override bool IsKeyboardFocusableCore() => true;
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width, double.IsInfinity(availableSize.Height) ? 360 : availableSize.Height);
}
