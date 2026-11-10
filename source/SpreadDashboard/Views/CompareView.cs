// Compare: what the same instruments cost at each terminal.
using System.Windows;
using System.Windows.Controls;
using SpreadSentinel.Engine;

namespace SpreadSentinel.Views;

public sealed class CompareView : UserControl
{
    public MainWindow Host;
    Dictionary<string, Dictionary<string, CmpCell>> data;
    readonly ScrollViewer scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
    readonly StackPanel body = new() { Margin = new Thickness(30, 22, 30, 40), HorizontalAlignment = HorizontalAlignment.Left };

    public CompareView()
    {
        scroll.Content = body;
        Content = scroll;
    }

    public void Repaint() => Render();

    List<string> Syms()
    {
        if (Config.P.CmpSet == "watch") return (Config.P.Watch ?? new()).Where(Host.Instruments.ContainsKey).ToList();
        return Host.Instruments.Where(kv => kv.Value.Sources.Count > 1).Select(kv => kv.Key)
            .OrderBy(s => Fmt.CatRank(Fmt.TopCat(Host.Instruments[s].Info.Category))).ThenBy(s => s, StringComparer.Ordinal).ToList();
    }

    public async Task Refresh()
    {
        var syms = Syms();
        var srcs = Host.Sources;
        int hist = Config.P.Hist;
        data = await Task.Run(() => Queries.Compare(srcs, syms, hist));
        Render();
    }

    static Border Seg(string group, (string Value, string Label)[] options, string current, Action<string> pick)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (value, label) in options)
        {
            var rb = new RadioButton { Content = label, GroupName = group, Style = (Style)Application.Current.Resources["Seg"], IsChecked = value == current };
            rb.Checked += (_, _) => pick(value);
            p.Children.Add(rb);
        }
        return new Border { Style = (Style)Application.Current.Resources["SegBox"], Child = p, Margin = new Thickness(0, 0, 12, 0) };
    }

    void Render()
    {
        body.Children.Clear();
        body.Children.Add(new TextBlock { Text = "Compare brokers", Style = (Style)FindResource("PageTitle") });
        body.Children.Add(new TextBlock { Text = "What the same instruments cost at each terminal. The lowest per row is marked with a green dot.", Style = (Style)FindResource("Lede") });
        var bar = new WrapPanel { Margin = new Thickness(0, 20, 0, 12) };
        bar.Children.Add(Seg("cmpSet", [("watch", "Watchlist"), ("all", "All shared")], Config.P.CmpSet, async v => { Config.P.CmpSet = v; Config.Save(); await Refresh(); }));
        bar.Children.Add(Seg("cmpPeriod", [("hist", $"Last {Config.P.Hist} days"), ("today", "Today")], Config.P.CmpPeriod, v => { Config.P.CmpPeriod = v; Config.Save(); Render(); }));
        bar.Children.Add(Seg("cmpMetric", [("avg", "Average"), ("med", "Typical"), ("p95", "Worst 5%")], Config.P.CmpMetric, v => { Config.P.CmpMetric = v; Config.Save(); Render(); }));
        body.Children.Add(bar);

        var srcs = Host.Sources.Where(s => Host.Instruments.Values.Any(i => i.Sources.Contains(s.Id))).ToList();
        if (srcs.Count < 2)
        {
            body.Children.Add(Ui.Text("Needs two or more terminals", 16, "Text", FontWeights.SemiBold, new Thickness(0, 30, 0, 4)));
            body.Children.Add(Ui.Text("Attach the EA in another MetaTrader 5 terminal to compare what the same instruments cost there.", 14, "Muted"));
            return;
        }
        if (data == null) { body.Children.Add(Ui.Text("Loading…", 14, "Muted")); return; }

        double? Pick(CmpCell c) => c == null ? null
            : Config.P.CmpPeriod == "today" ? (c.Today == null ? null : Config.P.CmpMetric switch { "med" => c.Today.Med, "p95" => c.Today.P95, _ => c.Today.Avg })
            : c.Days == 0 ? null : Config.P.CmpMetric switch { "med" => c.Med, "p95" => c.P95, _ => c.Avg };

        var widths = new List<double> { 330 };
        widths.AddRange(srcs.Select(_ => 150.0));
        var t = new Ui.Table(widths.ToArray());
        var head = new List<UIElement> { Ui.Head("Instrument", false) };
        head.AddRange(srcs.Select(s => (UIElement)new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { Ui.Square(Host.BrokerBrush(s.Id)), Ui.Text(Host.BrokerName(s.Id), 12.5, "Muted", FontWeights.Medium, new Thickness(7, 0, 0, 0)) },
        }));
        t.Add(head.ToArray(), header: true);

        var wins = srcs.ToDictionary(s => s.Id, _ => 0);
        int rows = 0;
        foreach (var sym in Syms())
        {
            if (!data.TryGetValue(sym, out var cells)) continue;
            var vals = srcs.Select(s => cells.TryGetValue(s.Id, out var c) && Pick(c) is double v ? (c: c, v: v, x: Fmt.Val(v, c.PP, c.PT)) : ((CmpCell c, double v, double x)?)null).ToList();
            var have = vals.Where(v => v != null).Select(v => v.Value).ToList();
            if (have.Count == 0) continue;
            double lo = have.Min(v => v.x);
            if (have.Count > 1) for (int i = 0; i < srcs.Count; i++) if (vals[i]?.x == lo) wins[srcs[i].Id]++;
            var row = new List<UIElement>
            {
                Ui.Row(Ui.Text(sym, 14, "Text", FontWeights.SemiBold), Ui.Text((Host.Instruments.TryGetValue(sym, out var ii) ? ii.Info.Description : ""), 13, "Muted", margin: new Thickness(9, 0, 0, 0))),
            };
            foreach (var v in vals)
            {
                if (v == null) { row.Add(Ui.Num("–", "Faint")); continue; }
                var (c, raw, x) = v.Value;
                bool best = have.Count > 1 && x == lo;
                var cell = Ui.Rich(Ui.Run(Fmt.Num(raw, c.PP, c.PT), "Text", best ? FontWeights.SemiBold : FontWeights.Normal));
                if (have.Count > 1 && !best && lo > 0) cell.Inlines.Add(Ui.Run($"  +{Math.Round((x / lo - 1) * 100)}%", "Faint"));
                cell.TextAlignment = TextAlignment.Right;
                cell.TextWrapping = TextWrapping.NoWrap;
                row.Add(best ? Ui.Row(cell, Pad(Ui.Dot("Ok", 6))) : cell);
                if (best) ((FrameworkElement)row[^1]).HorizontalAlignment = HorizontalAlignment.Right;
            }
            var bg = t.Add(row.ToArray());
            Ui.Hover(bg);
            bg.MouseLeftButtonUp += (_, _) => { Host.ShowInstrument(sym); };
            rows++;
        }
        if (rows == 0)
        {
            t.AddSpan(Ui.Text(Config.P.CmpSet == "watch" ? "None of your watchlist instruments has data at two terminals yet." : "No shared instruments with data yet.", 14, "Muted", margin: new Thickness(2, 16, 0, 0)));
        }
        else
        {
            var foot = new List<UIElement> { Ui.Text("Lowest on", 14, "Muted") };
            foot.AddRange(srcs.Select(s => (UIElement)Ui.Num(wins[s.Id].ToString(), "Text", FontWeights.SemiBold)));
            t.Add(foot.ToArray());
        }
        body.Children.Add(t.Grid);
    }

    static Border Pad(Border b) { b.Margin = new Thickness(7, 0, 0, 0); return b; }
}
