using System.Globalization;
using System.Windows;
using System.Windows.Media;
using ScannerMaster.Sdr;

namespace ScannerMaster.App.Controls;

/// <summary>
/// When a signal was on the air over the time the sweep watched: brighter where it was on more. Small in
/// the found-signals grid; with <see cref="ShowAxis"/>, a larger timeline with times underneath.
/// </summary>
public sealed class ActivityBar : FrameworkElement
{
    private static readonly Brush Back = Frozen(new SolidColorBrush(Color.FromArgb(0x50, 0x80, 0x90, 0xA0)));
    private static readonly Color On = Color.FromRgb(0x3D, 0xDC, 0x6B);
    private static readonly Brush LabelBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xA8, 0xB0, 0xBA)));
    private static readonly Pen TickPen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x80, 0xA8, 0xB0, 0xBA)), 1));
    private static readonly Brush[] Shades = BuildShades();
    private const double AxisHeight = 14;

    private static T Frozen<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }

    private static Brush[] BuildShades()
    {
        var shades = new Brush[16];
        for (var i = 0; i < shades.Length; i++)
            shades[i] = Frozen(new SolidColorBrush(Color.FromArgb((byte)(70 + 185 * (i + 1) / shades.Length), On.R, On.G, On.B)));
        return shades;
    }

    private static FrameworkPropertyMetadata Render(object? value) => new(value, FrameworkPropertyMetadataOptions.AffectsRender);

    public static readonly DependencyProperty PeriodsProperty = DependencyProperty.Register(nameof(Periods), typeof(IReadOnlyList<OnPeriod>), typeof(ActivityBar), Render(null));
    public static readonly DependencyProperty FromProperty = DependencyProperty.Register(nameof(From), typeof(DateTime), typeof(ActivityBar), Render(default(DateTime)));
    public static readonly DependencyProperty ToProperty = DependencyProperty.Register(nameof(To), typeof(DateTime), typeof(ActivityBar), Render(default(DateTime)));
    public static readonly DependencyProperty RevisitProperty = DependencyProperty.Register(nameof(Revisit), typeof(TimeSpan), typeof(ActivityBar), Render(TimeSpan.Zero));
    public static readonly DependencyProperty ShowAxisProperty = DependencyProperty.Register(nameof(ShowAxis), typeof(bool), typeof(ActivityBar),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public IReadOnlyList<OnPeriod>? Periods { get => (IReadOnlyList<OnPeriod>?)GetValue(PeriodsProperty); set => SetValue(PeriodsProperty, value); }
    public DateTime From { get => (DateTime)GetValue(FromProperty); set => SetValue(FromProperty, value); }
    public DateTime To { get => (DateTime)GetValue(ToProperty); set => SetValue(ToProperty, value); }

    /// <summary>Time between the sweep's visits: a single sighting is drawn this long.</summary>
    public TimeSpan Revisit { get => (TimeSpan)GetValue(RevisitProperty); set => SetValue(RevisitProperty, value); }

    public bool ShowAxis { get => (bool)GetValue(ShowAxisProperty); set => SetValue(ShowAxisProperty, value); }

    protected override Size MeasureOverride(Size available) =>
        new(double.IsInfinity(available.Width) ? 120 : available.Width, ShowAxis ? 40 : 10);

    protected override void OnRender(DrawingContext dc)
    {
        var bar = new Rect(0, 0, ActualWidth, Math.Max(2, ActualHeight - (ShowAxis ? AxisHeight : 0)));
        dc.DrawRectangle(Back, null, bar);
        var (from, to) = (From, To);
        if (to <= from || Periods is not { Count: > 0 } periods || bar.Width < 1) return;
        var cells = Math.Max(1, (int)bar.Width);
        var minimum = Revisit > TimeSpan.Zero ? Revisit : TimeSpan.FromSeconds(1);
        var busy = ActivityProfile.Timeline(periods, from, to, cells, minimum);
        var w = bar.Width / cells;
        for (var i = 0; i < cells; i++)
        {
            if (busy[i] <= 0) continue;
            var shade = Shades[(int)Math.Clamp(busy[i] * Shades.Length, 0, Shades.Length - 1)];
            dc.DrawRectangle(shade, null, new Rect(i * w, bar.Top, w + 0.5, bar.Height));
        }
        if (!ShowAxis) return;

        // Times under the timeline: a nice step for the length watched.
        var span = to - from;
        TimeSpan[] steps = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10),
            TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(3), TimeSpan.FromHours(6),
            TimeSpan.FromHours(12), TimeSpan.FromDays(1)];
        var step = steps.FirstOrDefault(s => s.Ticks * (bar.Width / 80) >= span.Ticks, TimeSpan.FromDays(1));
        var format = step < TimeSpan.FromMinutes(1) ? "HH:mm:ss" : span > TimeSpan.FromDays(1) ? "ddd HH:mm" : "HH:mm";
        var first = new DateTime(from.Ticks / step.Ticks * step.Ticks + (from.Ticks % step.Ticks == 0 ? 0 : step.Ticks), from.Kind);
        var dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        for (var t = first; t <= to; t += step)
        {
            var x = (t - from).Ticks / (double)span.Ticks * bar.Width;
            dc.DrawLine(TickPen, new Point(x, bar.Bottom), new Point(x, bar.Bottom + 3));
            var text = new FormattedText(t.ToString(format, CultureInfo.CurrentCulture), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 10, LabelBrush, dip);
            dc.DrawText(text, new Point(Math.Clamp(x - text.Width / 2, 0, Math.Max(0, ActualWidth - text.Width)), bar.Bottom + 2));
        }
    }
}

/// <summary>How busy a signal is by hour of the day: one bar per hour; hours the sweep didn't watch are marked as such.</summary>
public sealed class HourChart : FrameworkElement
{
    private static readonly Brush BarBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x3D, 0xDC, 0x6B)));
    private static readonly Brush WatchedBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x50, 0x80, 0x90, 0xA0)));
    private static readonly Brush LabelBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xA8, 0xB0, 0xBA)));
    private const double AxisHeight = 14;

    private static T Frozen<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }

    public static readonly DependencyProperty BusyProperty = DependencyProperty.Register(nameof(Busy), typeof(double[]), typeof(HourChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Share of the watched time on the air, per hour 0-23; NaN for hours not watched.</summary>
    public double[]? Busy { get => (double[]?)GetValue(BusyProperty); set => SetValue(BusyProperty, value); }

    protected override Size MeasureOverride(Size available) =>
        new(double.IsInfinity(available.Width) ? 240 : available.Width, double.IsInfinity(available.Height) ? 60 : available.Height);

    protected override void OnRender(DrawingContext dc)
    {
        var area = new Rect(0, 0, ActualWidth, Math.Max(4, ActualHeight - AxisHeight));
        var w = area.Width / 24;
        var busy = Busy;
        var top = busy?.Where(b => !double.IsNaN(b)).DefaultIfEmpty(0).Max() ?? 0;
        // Scale to the busiest hour (at least 10 %), so a lightly used channel still shows its pattern.
        var scale = Math.Max(0.1, top);
        var dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        for (var h = 0; h < 24; h++)
        {
            var x = h * w;
            var b = busy is { Length: 24 } ? busy[h] : double.NaN;
            if (!double.IsNaN(b))
            {
                dc.DrawRectangle(WatchedBrush, null, new Rect(x + 1, area.Top, Math.Max(1, w - 2), area.Height));
                var height = Math.Max(b > 0 ? 1 : 0, b / scale * area.Height);
                dc.DrawRectangle(BarBrush, null, new Rect(x + 1, area.Bottom - height, Math.Max(1, w - 2), height));
            }
            if (h % 6 != 0) continue;
            var text = new FormattedText(h.ToString("00", CultureInfo.InvariantCulture), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 10, LabelBrush, dip);
            dc.DrawText(text, new Point(x, area.Bottom + 1));
        }
    }
}
