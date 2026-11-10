// News: upcoming releases with what to expect (learned from earlier releases)
// and past releases with how long spreads took to settle.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SpreadSentinel.Engine;

namespace SpreadSentinel.Views;

public sealed class NewsView : UserControl
{
    public MainWindow Host;
    readonly ScrollViewer scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly StackPanel body = new() { Margin = new Thickness(30, 22, 30, 40), MaxWidth = 1200, HorizontalAlignment = HorizontalAlignment.Left };
    readonly HashSet<string> open = new();

    public NewsView()
    {
        scroll.Content = body;
        Content = scroll;
    }

    public void Repaint() => Render();

    public void Render()
    {
        double offset = scroll.VerticalOffset;
        body.Children.Clear();
        body.Children.Add(new TextBlock { Text = "News", Style = (Style)FindResource("PageTitle") });
        body.Children.Add(new TextBlock { Text = "How spreads react to economic releases, measured from your own data.", Style = (Style)FindResource("Lede") });
        var news = Host?.LatestNews;
        if (news == null) { body.Children.Add(Ui.Text("Loading…", 14, "Muted", margin: new Thickness(0, 24, 0, 0))); return; }
        var watch = (Config.P.Watch ?? new()).ToHashSet();
        long now = Data.Now;
        string impWord = Config.P.MinImp >= 3 ? "high-impact" : "medium or high-impact";

        // coming up
        body.Children.Add(Ui.Text("Coming up", 16, "Text", FontWeights.SemiBold, new Thickness(0, 30, 0, 0)));
        body.Children.Add(Ui.Text("Next 48 hours · what to expect, from earlier releases", 13, "Muted", margin: new Thickness(0, 2, 0, 6)));
        if (news.Upcoming.Count == 0)
            body.Children.Add(Ui.Text($"No {impWord} releases in the next 48 hours for your instruments' currencies.", 14, "Muted", margin: new Thickness(0, 8, 0, 0)));
        else
        {
            var t = new Ui.Table(64, 96, 0, 380, 200);
            string lastDay = "";
            foreach (var u in news.Upcoming)
            {
                var dn = Fmt.DayName(u.Ev.T);
                if (dn != lastDay) { t.AddHeading(dn); lastDay = dn; }
                var x = u.Expect;
                var expect = x == null
                    ? Ui.Text("No earlier data", 13.5, "Faint")
                    : Ui.Rich(Ui.Run("Usually settles in "), Ui.Run(Fmt.Dur(x.Settle), "Text", FontWeights.SemiBold), Ui.Run(", widening " + Fmt.Ratio(x.Ratio)),
                              Ui.Run(x.Basis == "same" ? $" · {x.Events} earlier release{(x.Events == 1 ? "" : "s")}" : $" · similar {u.Ev.Currency} news", "Faint"));
                if (expect is TextBlock tb) { tb.FontSize = 13.5; tb.TextWrapping = TextWrapping.NoWrap; tb.TextTrimming = TextTrimming.CharacterEllipsis; }
                t.Add([Ui.Text(Fmt.Clock(u.Ev.T)), Ui.Text(Fmt.Rel(u.Ev.T - now), 13.5, "Muted"),
                    Ui.Row(Ui.Dot(Ui.ImpBrush(u.Ev.Importance)), Ui.Text(u.Ev.Currency, 14, "Text", FontWeights.SemiBold, new Thickness(9, 0, 7, 0)), Ui.Text(u.Ev.Name)),
                    expect,
                    Ui.Text(string.Join(", ", u.Affected.Take(5)) + (u.Affected.Count > 5 ? "…" : ""), 13, "Muted", align: TextAlignment.Right)]);
            }
            body.Children.Add(t.Grid);
        }

        // past releases
        body.Children.Add(Ui.Text("Past releases", 16, "Text", FontWeights.SemiBold, new Thickness(0, 34, 0, 0)));
        body.Children.Add(Ui.Text(news.Past.Count == 0 ? "" : $"Last {Math.Max(Config.P.Hist, 20)} days · {(watch.Count > 0 ? "settle times for your watchlist" : "settle times across all instruments")} · click a release for details", 13, "Muted", margin: new Thickness(0, 2, 0, 6)));
        if (news.Past.Count == 0)
        {
            body.Children.Add(Ui.Text("No releases measured yet. They appear once the EA has recorded spreads around them.", 14, "Muted", margin: new Thickness(0, 8, 0, 0)));
        }
        else
        {
            string lastDay = "";
            var t = new Ui.Table(64, 0, 330, 210);
            foreach (var p in news.Past.Take(80))
            {
                var dn = Fmt.DayName(p.Ev.T);
                if (dn != lastDay) { t.AddHeading(dn); lastDay = dn; }
                var top = p.Rows.FirstOrDefault();
                string key = p.Ev.Key;
                bool isOpen = open.Contains(key);
                var chevron = Ui.Text(isOpen ? "" : "", 10, "Faint", margin: new Thickness(8, 0, 0, 0));
                chevron.FontFamily = (System.Windows.Media.FontFamily)FindResource("IconFont");
                var settle = p.Settle > 0
                    ? Ui.Rich(Ui.Run("Settled in "), Ui.Run(Fmt.Dur(p.Settle), "Text", FontWeights.SemiBold), Ui.Run(p.SettleHi > p.Settle ? " · slowest " + Fmt.Dur(p.SettleHi) : "", "Faint"))
                    : Ui.Text("Barely moved", 14, "Muted");
                var row = t.Add([Ui.Text(Fmt.Clock(p.Ev.T)),
                    Ui.Row(Ui.Dot(Ui.ImpBrush(p.Ev.Importance)), Ui.Text(p.Ev.Currency, 14, "Text", FontWeights.SemiBold, new Thickness(9, 0, 7, 0)), Ui.Text(p.Ev.Name)),
                    settle,
                    Ui.Row(Ui.Text(top != null ? $"{(watch.Contains(top.Sym) ? "" : "up to ")}{Fmt.Ratio(top.Ratio)} {top.Sym}" : "", 13.5, "Muted"), chevron)]);
                ((FrameworkElement)t.Grid.Children[^1]).HorizontalAlignment = HorizontalAlignment.Right;
                Ui.Hover(row);
                row.MouseLeftButtonUp += (_, _) => { if (!open.Remove(key)) open.Add(key); Render(); };
                if (isOpen)
                {
                    var d = new Ui.Table(0, 160, 90, 110, 90, 110) { RowHeight = 34 };
                    d.Add([Ui.Head("Instrument", false), Ui.Head("Terminal", false), Ui.Head("Before"), Ui.Head("Peak"), Ui.Head("Widening"), Ui.Head("Settled")], header: true);
                    foreach (var x in p.Rows.Take(30))
                        d.Add([Ui.Row(Ui.Text(x.Sym, 14, "Text", FontWeights.SemiBold), Ui.Text(watch.Contains(x.Sym) ? "  ★" : "", 12, "Star")),
                            Ui.Text(Host.BrokerName(x.Source), 13.5, "Muted"),
                            Ui.Num(Fmt.Num(x.R.Base, x.PP, x.PT)),
                            Ui.Num(Fmt.Num(x.R.Peak, x.PP, x.PT) + " " + Fmt.Unit(x.PP)),
                            Ui.Num(Fmt.Ratio(x.Ratio)),
                            Ui.Num(x.R.Settle < 0 ? "no" : x.R.Settle == 0 ? "no reaction" : Fmt.Dur(x.R.Settle), x.R.Settle <= 0 ? "Faint" : "Text")]);
                    var box = new Border { Padding = new Thickness(36, 6, 12, 14), Child = d.Grid };
                    box.SetResourceReference(Border.BackgroundProperty, "Soft");
                    t.AddSpan(box);
                }
            }
            body.Children.Add(t.Grid);
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => scroll.ScrollToVerticalOffset(offset));
    }
}
