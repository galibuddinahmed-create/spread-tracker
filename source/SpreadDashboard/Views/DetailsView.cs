// The instrument pane beside the overview list: now at every terminal, the
// last 24 hours, usual spread by hour, broker costs and behaviour after news.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using SpreadSentinel.Controls;
using SpreadSentinel.Engine;

namespace SpreadSentinel.Views;

public sealed class DetailsView : UserControl
{
    public event Action CloseRequested;
    public event Action<int> StepRequested;
    public string Sym { get; private set; }

    MainWindow host;
    string day = "";   // "" = last 24 hours, else a GMT day
    InstrumentResult data;
    readonly ScrollViewer scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly StackPanel body = new() { Margin = new Thickness(30, 2, 30, 36) };
    readonly Button starBtn;
    int version;

    public DetailsView()
    {
        var top = new DockPanel { Margin = new Thickness(18, 12, 14, 0), LastChildFill = false };
        var up = Ui.Icon("", "Previous instrument (↑)", (_, _) => StepRequested?.Invoke(-1));
        var down = Ui.Icon("", "Next instrument (↓)", (_, _) => StepRequested?.Invoke(1));
        var close = Ui.Icon("", "Close (Esc)", (_, _) => CloseRequested?.Invoke());
        starBtn = new Button { Style = (Style)Application.Current.Resources["Ghost"], ToolTip = "Watchlist (S)" };
        starBtn.Click += (_, _) => { if (Sym != null) host.ToggleWatch(Sym); };
        DockPanel.SetDock(close, Dock.Right); DockPanel.SetDock(starBtn, Dock.Right);
        top.Children.Add(up); top.Children.Add(down); top.Children.Add(close); top.Children.Add(starBtn);
        scroll.Content = body;
        var root = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        root.Children.Add(scroll);
        Content = root;
    }

    public async Task Show(MainWindow h, string sym)
    {
        host = h;
        if (sym != Sym) { day = ""; data = null; scroll.ScrollToTop(); }
        Sym = sym;
        WatchChanged();
        if (data == null) { body.Children.Clear(); body.Children.Add(Ui.Text(sym, 26, "Text", FontWeights.SemiBold)); body.Children.Add(Ui.Text("Loading…", 14, "Muted", margin: new Thickness(0, 20, 0, 0))); }
        await Refresh();
    }

    public void Clear() { Sym = null; data = null; body.Children.Clear(); }

    public async Task Refresh()
    {
        if (Sym == null || host == null) return;
        string sym = Sym, d = day;
        int v = ++version, hist = Config.P.Hist;
        var all = host.Sources;
        var res = await Task.Run(() => Queries.Instrument(all, sym, d, hist));
        if (v != version || sym != Sym) return;
        data = res;
        Build();
    }

    public void WatchChanged()
    {
        if (Sym == null) return;
        bool on = Config.P.Watch?.Contains(Sym) == true;
        var glyph = Ui.Text(on ? "" : "", 14, on ? "Star" : "Text");
        glyph.FontFamily = (System.Windows.Media.FontFamily)Application.Current.Resources["IconFont"];
        starBtn.Content = Ui.Row(glyph, Ui.Text(on ? "In watchlist" : "Add to watchlist", 13.5, "Text", margin: new Thickness(7, 0, 0, 0)));
    }

    public void Repaint() { if (data != null) Build(); }

    // ------------------------------------------------------------- building

    void Build()
    {
        double offset = scroll.VerticalOffset;
        body.Children.Clear();
        var r = data;
        var info = host.Instruments.TryGetValue(r.Sym, out var ii) ? ii.Info : null;
        body.Children.Add(Ui.Text(r.Sym, 26, "Text", FontWeights.SemiBold));
        body.Children.Add(Ui.Text(string.Join(" · ", new[] { info?.Description, info?.Category }.Where(x => !string.IsNullOrEmpty(x))), 14, "Muted"));
        if (r.Sources.Count == 0) { body.Children.Add(Ui.Text("No terminal has data for this instrument.", 14, "Muted", margin: new Thickness(0, 24, 0, 0))); return; }

        var srcs = r.Sources.OrderBy(s => s.Source == Config.P.Source ? 0 : 1).ThenBy(s => host.BrokerName(s.Source)).ToList();
        if (srcs.All(s => s.Source != Config.P.PBroker)) Config.P.PBroker = srcs[0].Source;
        var main = srcs.First(s => s.Source == Config.P.PBroker);

        BuildNow(srcs);
        BuildChart(r, srcs);
        BuildHours(srcs, main);
        BuildBrokers(srcs);
        BuildNews(srcs, main);

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => scroll.ScrollToVerticalOffset(offset));
    }

    void BuildNow(List<InstrSource> srcs)
    {
        body.Children.Add(Ui.Section("Now"));
        var wrap = new WrapPanel();
        foreach (var s in srcs)
        {
            var (level, text, _) = Fmt.Judge(s.Now, s.Usual, s.PP, s.Live);
            var p = new StackPanel { Margin = new Thickness(0, 0, 40, 8) };
            p.Children.Add(Ui.Row(Ui.Square(host.BrokerBrush(s.Source)), Ui.Text(host.BrokerName(s.Source), 13, "Muted", margin: new Thickness(7, 0, 0, 0))));
            var value = Ui.Rich(Ui.Run(s.NowAt > 0 ? Fmt.Num(s.Now, s.PP, s.PT) : "–", "Text", FontWeights.SemiBold), Ui.Run(s.NowAt > 0 ? " " + Fmt.Unit(s.PP) : "", "Faint"));
            value.FontSize = 26;
            ((System.Windows.Documents.Run)value.Inlines.LastInline).FontSize = 14;
            p.Children.Add(value);
            string status = s.NowAt == 0 ? "no data" : s.Live ? $"{text} · usual {Fmt.Num(s.Usual, s.PP, s.PT)}" : $"closed · last {Fmt.Ago(s.NowAt)}";
            p.Children.Add(Ui.Text(status, 13, level switch { Fmt.Level.Wide => "Bad", Fmt.Level.Elevated => "Warn", Fmt.Level.Closed => "Faint", _ => "Muted" }));
            wrap.Children.Add(p);
        }
        body.Children.Add(wrap);
    }

    void BuildChart(InstrumentResult r, List<InstrSource> srcs)
    {
        var days = new List<string> { "" };
        days.AddRange(host.Sources.SelectMany(s => s.Days).Distinct().OrderByDescending(x => x, StringComparer.Ordinal));
        int i = Math.Max(0, days.IndexOf(day));
        var older = Ui.Icon("", "Earlier", async (_, _) => { day = days[i + 1]; await Refresh(); }, 12);
        var newer = Ui.Icon("", "Later", async (_, _) => { day = days[i - 1]; await Refresh(); }, 12);
        older.IsEnabled = i < days.Count - 1;
        newer.IsEnabled = i > 0;
        var title = day == "" ? "Last 24 hours" : Fmt.DayName(day) + " (GMT day)";
        body.Children.Add(Ui.SectionWith(title, Ui.Row(older, newer)));

        var chart = new LineChart { Height = 220, From = r.From, To = r.To, Events = r.Events.Where(e => e.Importance >= Config.P.MinImp).ToList() };
        foreach (var s in srcs)
            chart.Series.Add(new ChartSeries
            {
                Name = host.BrokerName(s.Source), Stroke = Theme.Brush(host.BrokerBrush(s.Source)), Unit = Fmt.Unit(s.PP),
                T = s.T, V = s.V.Select(v => v < 0 ? -1 : Fmt.Val(v, s.PP, s.PT)).ToArray(),
            });
        body.Children.Add(chart);
        if (chart.Events.Count > 0)
        {
            var list = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            foreach (var e in chart.Events)
                list.Children.Add(Ui.Row(Ui.Dot(Ui.ImpBrush(e.Importance)), Ui.Text($"{Fmt.Clock(e.T)} {e.Currency} {e.Name}", 12.5, "Muted", margin: new Thickness(6, 0, 16, 2))));
            body.Children.Add(list);
        }
        if (srcs.All(s => s.T.Length == 0))
            body.Children.Add(Ui.Text("No data in this period.", 13, "Muted", margin: new Thickness(0, 6, 0, 0)));
    }

    void BuildHours(List<InstrSource> srcs, InstrSource main)
    {
        UIElement pick = null;
        if (srcs.Count > 1)
        {
            var cb = new ComboBox { MinWidth = 140 };
            foreach (var s in srcs) cb.Items.Add(new ComboBoxItem { Content = host.BrokerName(s.Source), Tag = s.Source, IsSelected = s.Source == main.Source });
            cb.SelectionChanged += (_, _) => { if (cb.SelectedItem is ComboBoxItem ci) { Config.P.PBroker = (string)ci.Tag; Config.Save(); Build(); } };
            pick = cb;
        }
        body.Children.Add(Ui.SectionWith("Usual spread by hour", pick));
        if (main.Hours.All(h => h.N == 0))
        {
            body.Children.Add(Ui.Text("Needs at least one full past day of data.", 14, "Muted"));
            return;
        }
        var bars = new HourBars
        {
            Height = 112, Hours = main.Hours, CurrentGmtHour = DateTime.UtcNow.Hour,
            Describe = (h, disp) => h.N == 0 ? $"{disp:00}:00 – no data" :
                $"{disp:00}:00 – usual {Fmt.Num(h.M, main.PP, main.PT)} {Fmt.Unit(main.PP)}, busy moments {Fmt.Num(h.P, main.PP, main.PT)} ({h.N} days)",
        };
        body.Children.Add(bars);

        // cheapest stretch: longest run of hours within 25% (and half a pip) of the lowest
        int off = (int)Math.Floor(Fmt.TzOffsetSeconds(Data.Now) / 3600.0);
        var disp = Enumerable.Range(0, 24).Select(k => main.Hours[(((k - off) % 24) + 24) % 24]).ToArray();
        var valid = disp.Where(h => h.N > 0).ToList();
        double lo = valid.Min(h => h.M);
        bool Ok(HourOut h) => h.N > 0 && h.M <= Math.Max(lo * 1.25, lo + Data.FloorPts(main.PP) / 2);
        int bestA = 0, bestB = -1, start = -1;
        for (int k = 0; k <= 24; k++)
        {
            if (k < 24 && Ok(disp[k])) { if (start < 0) start = k; }
            else if (start >= 0) { if (k - start > bestB - bestA + 1) { bestA = start; bestB = k - 1; } start = -1; }
        }
        int worst = Array.IndexOf(disp, valid.MaxBy(h => h.M));
        var note = Ui.Rich(Ui.Run("Cheapest ", "Muted"), Ui.Run($"{bestA:00}:00–{(bestB + 1) % 24:00}:00", "Text", FontWeights.SemiBold),
            Ui.Run(", most expensive around ", "Muted"), Ui.Run($"{worst:00}:00", "Text", FontWeights.SemiBold),
            Ui.Run($" ({Fmt.TzName}). Dark bars are the usual spread, light the busy moments. Based on {valid.Max(h => h.N)} trading days.", "Muted"));
        note.FontSize = 13;
        note.Margin = new Thickness(0, 10, 0, 0);
        body.Children.Add(note);
    }

    void BuildBrokers(List<InstrSource> srcs)
    {
        if (srcs.Count < 2 && srcs[0].HistN == 0) return;
        body.Children.Add(Ui.SectionWith("Brokers", cheapestNote(srcs)));
        string dl = day == "" ? "Today" : "Day";
        var cheapest = srcs.Count > 1 ? srcs.Where(s => s.HistN > 0).OrderBy(s => Fmt.Val(s.HistAvg, s.PP, s.PT)).FirstOrDefault() : null;
        var t = new Ui.Table(0, 62, 78, 82, 78, 104);
        t.Add([Ui.Head("Terminal", false), Ui.Head("Now"), Ui.Head(dl + " avg"), Ui.Head($"{Config.P.Hist}-day avg"), Ui.Head("Worst 5%"), Ui.Head(dl + " peak")], header: true);
        foreach (var s in srcs)
        {
            var name = Ui.Row(Ui.Square(host.BrokerBrush(s.Source)), Ui.Text(host.BrokerName(s.Source), 14, "Text", margin: new Thickness(8, 0, 0, 0)));
            if (cheapest == s) { var dot = Ui.Dot("Ok", 6); dot.Margin = new Thickness(8, 0, 0, 0); dot.ToolTip = $"Lowest {Config.P.Hist}-day average"; name.Children.Add(dot); }
            t.Add([name,
                Ui.Num(s.NowAt > 0 && s.Live ? Fmt.Num(s.Now, s.PP, s.PT) : "–"),
                Ui.Num(s.Day != null ? Fmt.Num(s.Day.Avg, s.PP, s.PT) : "–"),
                Ui.Num(s.HistN > 0 ? Fmt.Num(s.HistAvg, s.PP, s.PT) : "–"),
                Ui.Num(s.HistN > 0 ? Fmt.Num(s.HistP95, s.PP, s.PT) : "–"),
                s.Day != null ? Align(Ui.Rich(Ui.Run(Fmt.Num(s.Day.Max, s.PP, s.PT)), Ui.Run(" " + Fmt.Clock(s.Day.MaxAt), "Faint"))) : Ui.Num("–")]);
        }
        body.Children.Add(t.Grid);
    }

    UIElement cheapestNote(List<InstrSource> srcs)
    {
        if (srcs.Count < 2) return null;
        var c = srcs.Where(s => s.HistN > 0).OrderBy(s => Fmt.Val(s.HistAvg, s.PP, s.PT)).FirstOrDefault();
        if (c == null) return null;
        var dot = Ui.Dot("Ok", 6);
        return Ui.Row(dot, Ui.Text($"lowest {Config.P.Hist}-day average: {host.BrokerName(c.Source)}", 12.5, "Muted", margin: new Thickness(7, 0, 0, 0)));
    }

    static TextBlock Align(TextBlock t) { t.TextAlignment = TextAlignment.Right; t.TextWrapping = TextWrapping.NoWrap; return t; }

    void BuildNews(List<InstrSource> srcs, InstrSource main)
    {
        body.Children.Add(Ui.SectionWith("After news", srcs.Count > 1 ? Ui.Text(host.BrokerName(main.Source), 13, "Muted") : null));
        var reacts = main.React.Where(x => x.R.Imp >= Config.P.MinImp).ToList();
        if (reacts.Count == 0)
        {
            body.Children.Add(Ui.Text($"No {(Config.P.MinImp >= 3 ? "high-impact" : "medium or high-impact")} releases measured yet.", 14, "Muted"));
            return;
        }
        var settled = reacts.Where(x => x.R.Settle >= 0).Select(x => (double)x.R.Settle).ToList();
        var ratios = reacts.Select(x => x.Ratio).ToList();
        body.Children.Add(Ui.Rich(Ui.Run("Usually back to normal "), Ui.Run(Fmt.Dur(Data.Median(settled)), "Text", FontWeights.SemiBold),
            Ui.Run(" after a release, after widening about "), Ui.Run(Fmt.Ratio(Data.Median(ratios)), "Text", FontWeights.SemiBold),
            Ui.Run($". {reacts.Count} releases measured.", "Muted")));
        var t = new Ui.Table(124, 0, 64, 134);
        t.RowHeight = 38;
        foreach (var x in reacts.Take(10))
        {
            t.Add([Ui.Text($"{Fmt.DayName(x.R.T)} {Fmt.Clock(x.R.T)}", 13, "Muted"),
                Ui.Row(Ui.Dot(Ui.ImpBrush(x.R.Imp)), Ui.Text(x.R.Cur, 14, "Text", FontWeights.SemiBold, new Thickness(8, 0, 6, 0)), Ui.Text(x.R.Name, 14)),
                Ui.Num(Fmt.Ratio(x.Ratio)),
                Ui.Num(x.R.Settle < 0 ? "did not settle" : x.R.Settle == 0 ? "no reaction" : "settled " + Fmt.Dur(x.R.Settle), "Muted", size: 13)]);
        }
        t.Grid.Margin = new Thickness(0, 10, 0, 0);
        body.Children.Add(t.Grid);
    }
}
