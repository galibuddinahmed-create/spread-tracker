// Lightweight charts drawn directly with WPF: a sparkline for list rows, the
// instrument's line chart (with hover readout and release markers) and the
// usual-spread-by-hour bars. Colours are theme resources, so they repaint
// when the theme changes.
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SpreadSentinel.Engine;

namespace SpreadSentinel.Controls;

public abstract class ThemedChart : FrameworkElement
{
    protected static readonly Typeface Face = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    public static readonly DependencyProperty InkProperty = Reg<Brush>(nameof(Ink));
    public static readonly DependencyProperty FaintProperty = Reg<Brush>(nameof(Faint));
    public static readonly DependencyProperty LineProperty = Reg<Brush>(nameof(Line));
    public static readonly DependencyProperty AccentProperty = Reg<Brush>(nameof(Accent));
    public Brush Ink { get => (Brush)GetValue(InkProperty); set => SetValue(InkProperty, value); }
    public Brush Faint { get => (Brush)GetValue(FaintProperty); set => SetValue(FaintProperty, value); }
    public Brush Line { get => (Brush)GetValue(LineProperty); set => SetValue(LineProperty, value); }
    public Brush Accent { get => (Brush)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }

    protected static DependencyProperty Reg<T>(string name, Type owner = null) =>
        DependencyProperty.Register(name, typeof(T), owner ?? typeof(ThemedChart), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    protected ThemedChart()
    {
        SetResourceReference(InkProperty, "Muted");
        SetResourceReference(FaintProperty, "Faint");
        SetResourceReference(LineProperty, "Line");
        SetResourceReference(AccentProperty, "Accent");
        SnapsToDevicePixels = true;
    }

    protected FormattedText Label(string s, double size, Brush b) =>
        new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, size, b, VisualTreeHelper.GetDpi(this).PixelsPerDip);
}

/// <summary>Small line of the last hours in a list row.</summary>
public sealed class Sparkline : ThemedChart
{
    public static readonly DependencyProperty ValuesProperty =
        DependencyProperty.Register(nameof(Values), typeof(IReadOnlyList<double>), typeof(Sparkline), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public IReadOnlyList<double> Values { get => (IReadOnlyList<double>)GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        var v = Values;
        if (v == null || v.Count < 2 || Faint == null) return;
        double w = ActualWidth, h = ActualHeight, max = 1e-9;
        foreach (var x in v) if (x > max) max = x;
        var geo = new StreamGeometry();
        int last = -1;
        using (var g = geo.Open())
        {
            bool open = false;
            for (int i = 0; i < v.Count; i++)
            {
                if (v[i] < 0) { open = false; continue; }
                var p = new Point(i / (double)(v.Count - 1) * w, h - 1.5 - v[i] / max * (h - 4));
                if (!open) { g.BeginFigure(p, false, false); open = true; } else g.LineTo(p, true, false);
                last = i;
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, new Pen(Faint, 1.3) { LineJoin = PenLineJoin.Round }, geo);
        if (last >= 0)
            dc.DrawEllipse(Ink, null, new Point(last / (double)(v.Count - 1) * w, h - 1.5 - v[last] / max * (h - 4)), 1.9, 1.9);
    }
}

public sealed class ChartSeries
{
    public string Name = "";
    public Brush Stroke;
    public long[] T = [];
    public double[] V = [];          // already in display units; < 0 = gap
    public string Unit = "";
}

/// <summary>Spread over time for one instrument at several terminals.</summary>
public sealed class LineChart : ThemedChart
{
    public static readonly DependencyProperty WarnProperty = Reg<Brush>("Warn", typeof(LineChart));
    public static readonly DependencyProperty BadProperty = Reg<Brush>("Bad", typeof(LineChart));
    public static readonly DependencyProperty TipBgProperty = Reg<Brush>("TipBg", typeof(LineChart));
    public static readonly DependencyProperty TipFgProperty = Reg<Brush>("TipFg", typeof(LineChart));

    public List<ChartSeries> Series = new();
    public List<CalEvent> Events = new();
    public long From, To;
    double hoverX = -1;

    const double PadL = 40, PadR = 8, PadT = 8, PadB = 22;

    public LineChart()
    {
        SetResourceReference(WarnProperty, "Warn");
        SetResourceReference(BadProperty, "Bad");
        SetResourceReference(TipBgProperty, "TipBg");
        SetResourceReference(TipFgProperty, "TipFg");
        Cursor = Cursors.Cross;
    }

    public void Update() => InvalidateVisual();

    protected override void OnMouseMove(MouseEventArgs e) { hoverX = e.GetPosition(this).X; InvalidateVisual(); }
    protected override void OnMouseLeave(MouseEventArgs e) { hoverX = -1; InvalidateVisual(); }

    double X(long t, double w) => PadL + (t - From) / (double)Math.Max(1, To - From) * (w - PadL - PadR);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 50 || h < 50 || Line == null) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));   // hit-testable for hover
        double max = 0;
        foreach (var s in Series) foreach (var v in s.V) if (v > max) max = v;
        if (max <= 0) max = 1;
        double step = NiceStep(max / 3.5), top = Math.Ceiling(max / step) * step;
        double Y(double v) => PadT + (1 - v / top) * (h - PadT - PadB);

        // horizontal grid and y labels
        var grid = new Pen(Line, 1);
        for (double v = 0; v <= top + 1e-9; v += step)
        {
            double y = Math.Round(Y(v)) + 0.5;
            dc.DrawLine(grid, new Point(PadL, y), new Point(w - PadR, y));
            var ft = Label(FormatAxis(v, step), 11, Faint);
            dc.DrawText(ft, new Point(PadL - 8 - ft.Width, y - ft.Height / 2));
        }
        // x labels on whole 3-hour marks of the shown clock
        int off = Fmt.TzOffsetSeconds(From);
        for (long t = (long)Math.Ceiling((From + off) / 10800.0) * 10800 - off; t <= To; t += 10800)
        {
            var ft = Label(Fmt.Clock(t), 11, Faint);
            double x = X(t, w);
            if (x - ft.Width / 2 >= PadL - 4 && x + ft.Width / 2 <= w)
                dc.DrawText(ft, new Point(x - ft.Width / 2, h - PadB + 5));
        }
        // release markers
        foreach (var ev in Events)
        {
            if (ev.T < From || ev.T > To) continue;
            double x = Math.Round(X(ev.T, w)) + 0.5;
            var pen = new Pen(ev.Importance >= 3 ? (Brush)GetValue(BadProperty) : (Brush)GetValue(WarnProperty), 1) { DashStyle = new DashStyle([3, 3], 0) };
            dc.PushOpacity(0.7);
            dc.DrawLine(pen, new Point(x, PadT), new Point(x, h - PadB));
            dc.Pop();
        }
        // series
        dc.PushClip(new RectangleGeometry(new Rect(PadL, 0, w - PadL - PadR, h)));
        foreach (var s in Series)
        {
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                bool open = false;
                for (int i = 0; i < s.T.Length; i++)
                {
                    if (s.V[i] < 0) { open = false; continue; }
                    var p = new Point(X(s.T[i], w), Y(s.V[i]));
                    if (!open) { g.BeginFigure(p, false, false); open = true; } else g.LineTo(p, true, false);
                }
            }
            geo.Freeze();
            dc.DrawGeometry(null, new Pen(s.Stroke, 1.5) { LineJoin = PenLineJoin.Round }, geo);
        }
        dc.Pop();

        // hover readout
        if (hoverX >= PadL && hoverX <= w - PadR && Series.Count > 0)
        {
            long t = From + (long)((hoverX - PadL) / (w - PadL - PadR) * (To - From));
            dc.DrawLine(new Pen(Ink, 1) { DashStyle = DashStyles.Dot }, new Point(hoverX, PadT), new Point(hoverX, h - PadB));
            var lines = new List<(Brush, string)> { (null, Fmt.Clock(t)) };
            foreach (var s in Series)
            {
                int i = Nearest(s.T, t);
                if (i >= 0 && s.V[i] >= 0 && Math.Abs(s.T[i] - t) <= 300)
                {
                    lines.Add((s.Stroke, $"{s.Name}  {FormatValue(s.V[i])} {s.Unit}".TrimEnd()));
                    dc.DrawEllipse(s.Stroke, null, new Point(X(s.T[i], w), Y(s.V[i])), 3, 3);
                }
            }
            foreach (var ev in Events)
                if (Math.Abs(X(ev.T, w) - hoverX) < 5) lines.Add((ev.Importance >= 3 ? (Brush)GetValue(BadProperty) : (Brush)GetValue(WarnProperty), $"{Fmt.Clock(ev.T)} {ev.Currency} {ev.Name}"));
            var fg = (Brush)GetValue(TipFgProperty);
            var texts = lines.Select(l => Label(l.Item2, 12, fg)).ToList();
            double bw = texts.Max(x => x.Width) + 30, bh = texts.Sum(x => x.Height + 2) + 12;
            double bx = hoverX + 12 + bw > w ? hoverX - 12 - bw : hoverX + 12, by = PadT + 4;
            dc.DrawRoundedRectangle((Brush)GetValue(TipBgProperty), null, new Rect(bx, by, bw, bh), 6, 6);
            double ty = by + 6;
            for (int i = 0; i < texts.Count; i++)
            {
                if (lines[i].Item1 != null) dc.DrawRectangle(lines[i].Item1, null, new Rect(bx + 10, ty + texts[i].Height / 2 - 4, 8, 8));
                dc.DrawText(texts[i], new Point(bx + (lines[i].Item1 != null ? 24 : 10), ty));
                ty += texts[i].Height + 2;
            }
        }
    }

    static int Nearest(long[] ts, long t)
    {
        if (ts.Length == 0) return -1;
        int i = Array.BinarySearch(ts, t);
        if (i >= 0) return i;
        i = ~i;
        if (i == 0) return 0;
        if (i >= ts.Length) return ts.Length - 1;
        return t - ts[i - 1] <= ts[i] - t ? i - 1 : i;
    }

    static double NiceStep(double raw)
    {
        if (raw <= 0) return 1;
        double mag = Math.Pow(10, Math.Floor(Math.Log10(raw))), f = raw / mag;
        return (f <= 1 ? 1 : f <= 2 ? 2 : f <= 2.5 ? 2.5 : f <= 5 ? 5 : 10) * mag;
    }

    static string FormatAxis(double v, double step) =>
        v.ToString(step >= 1 ? "0" : step >= 0.1 ? "0.0" : step >= 0.01 ? "0.00" : "0.000", CultureInfo.InvariantCulture);

    static string FormatValue(double v)
    {
        double a = Math.Abs(v);
        return v.ToString(a >= 100 ? "0" : a >= 10 ? "0.0" : a >= 0.1 || a == 0 ? "0.00" : "G2", CultureInfo.InvariantCulture);
    }
}

/// <summary>Usual spread for each hour of the day (median dark, busy moments light).</summary>
public sealed class HourBars : ThemedChart
{
    public HourOut[] Hours = [];
    public int CurrentGmtHour;
    public Func<HourOut, int, string> Describe = (_, _) => "";
    double[] edges = [];

    public HourBars() { ToolTipService.SetInitialShowDelay(this, 150); ToolTip = ""; }

    public void Update() => InvalidateVisual();

    int DisplayToGmt(int k) => (((k - (int)Math.Floor(Fmt.TzOffsetSeconds(Data.Now) / 3600.0)) % 24) + 24) % 24;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        double x = e.GetPosition(this).X;
        for (int k = 0; k < edges.Length - 1; k++)
            if (x >= edges[k] && x < edges[k + 1] && Hours.Length == 24)
            {
                ToolTip = Describe(Hours[DisplayToGmt(k)], k);
                return;
            }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (Hours.Length != 24 || w < 50 || Line == null) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        double labelH = 18, gap = 3, bw = (w - gap * 23) / 24, top = 1e-9;
        foreach (var x in Hours) top = Math.Max(top, Math.Max(x.P, x.M));
        edges = new double[25];
        for (int k = 0; k < 24; k++)
        {
            var hr = Hours[DisplayToGmt(k)];
            double x = k * (bw + gap), area = h - labelH;
            edges[k] = x - gap / 2;
            bool cur = DisplayToGmt(k) == CurrentGmtHour;
            if (hr.N > 0)
            {
                double mh = Math.Max(1.5, hr.M / top * area), ph = Math.Max(0, (hr.P - hr.M) / top * area);
                var light = cur ? Accent.Clone() : Line.Clone();
                if (cur) light.Opacity = 0.3;
                dc.DrawRectangle(light, null, new Rect(x, area - mh - ph, bw, ph));
                dc.DrawRectangle(cur ? Accent : Faint, null, new Rect(x, area - mh, bw, mh));
            }
            if (k % 3 == 0) dc.DrawText(Label(k.ToString("00"), 11, Faint), new Point(x, h - labelH + 3));
        }
        edges[24] = w;
    }
}
