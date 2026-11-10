using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using SpreadSentinel.Engine;

namespace SpreadSentinel.Views;

public sealed class OverviewItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler PropertyChanged;
    void Set<T>(ref T field, T value, [CallerMemberName] string name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    string desc = "", nowText = "", unit = "", usualText = "", statusText = "", peakText = "", peakTime = "";
    Fmt.Level level;
    double[] spark;
    bool watched;

    public string Sym { get; init; } = "";
    public string Cat = "";
    public double Ratio, PeakRatio;
    public bool Live;
    public string Desc { get => desc; set => Set(ref desc, value); }
    public string NowText { get => nowText; set => Set(ref nowText, value); }
    public string Unit { get => unit; set => Set(ref unit, value); }
    public string UsualText { get => usualText; set => Set(ref usualText, value); }
    public string StatusText { get => statusText; set => Set(ref statusText, value); }
    public Fmt.Level Level { get => level; set => Set(ref level, value); }
    public double[] Spark { get => spark; set => Set(ref spark, value); }
    public string PeakText { get => peakText; set => Set(ref peakText, value); }
    public string PeakTime { get => peakTime; set => Set(ref peakTime, value); }
    public bool Watched { get => watched; set => Set(ref watched, value); }

    public override string ToString() => Sym;   // the row's accessible name
}

public partial class OverviewView : UserControl
{
    public MainWindow Host;
    readonly ObservableCollection<OverviewItem> items = new();
    readonly Dictionary<string, OverviewItem> bySym = new();
    OverviewResult last;
    string catsSig = "";
    bool syncing;
    double detailWidth = 600;

    public OverviewView()
    {
        InitializeComponent();
        List.ItemsSource = items;
        List.SelectionChanged += (_, _) =>
        {
            if (!syncing && List.SelectedItem is OverviewItem it) OpenDetails(it.Sym);
        };
        SearchBox.TextChanged += (_, _) =>
        {
            SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Apply();
        };
        SortBox.SelectionChanged += (_, _) =>
        {
            if (SortBox.SelectedItem is ComboBoxItem ci && ci.Tag is string t && t != Config.P.Sort) { Config.P.Sort = t; Config.Save(); Apply(); }
        };
        Loaded += (_, _) =>
        {
            foreach (ComboBoxItem ci in SortBox.Items) if ((string)ci.Tag == Config.P.Sort) SortBox.SelectedItem = ci;
        };
        List.SizeChanged += (_, _) => FitColumns();
        Details.CloseRequested += () => CloseDetails();
        Details.StepRequested += Step;
    }

    /// <summary>Full columns when there is room; instrument, now and status only when the details pane makes the list narrow.</summary>
    void FitColumns()
    {
        double w = List.ActualWidth - 28;
        if (w <= 0) return;
        bool compact = w < 860;
        ColUsual.Width = compact ? 0 : 96;
        ColSpark.Width = compact ? 0 : 130;
        ColPeak.Width = compact ? 0 : 140;
        double fixedW = 40 + 110 + 120 + ColUsual.Width + ColSpark.Width + ColPeak.Width;
        ColInst.Width = Math.Max(compact ? 150 : 240, Math.Min(compact ? 260 : 420, w - fixedW));
    }

    public string SelectedSym => (List.SelectedItem as OverviewItem)?.Sym ?? Details.Sym;

    // ------------------------------------------------------------- data

    public async Task Refresh()
    {
        var src = Host.Current;
        if (src == null) { ShowNoTerminals(); return; }
        int hist = Config.P.Hist;
        var res = await Task.Run(() => Queries.Overview(src, hist));
        if (Host.Current?.Id != src.Id) return;
        last = res;
        UpdateItems(res);
        UpdateHeader(src);
        Apply();
        if (Details.Sym != null) await Details.Refresh();
    }

    public void TerminalChanged()
    {
        syncing = true;
        items.Clear(); bySym.Clear(); last = null; catsSig = "";
        syncing = false;
        CloseDetails();
    }

    public void WatchChanged()
    {
        foreach (var it in bySym.Values) it.Watched = Config.P.Watch.Contains(it.Sym);
        Apply();
        Details.WatchChanged();
        if (last != null && Host.Current != null) UpdateHeadline(Host.Current);
    }

    public void Repaint() => Details.Repaint();

    void UpdateItems(OverviewResult res)
    {
        var seen = new HashSet<string>();
        foreach (var r in res.Rows)
        {
            seen.Add(r.Sym);
            if (!bySym.TryGetValue(r.Sym, out var it)) bySym[r.Sym] = it = new OverviewItem { Sym = r.Sym };
            var info = Host.Instruments.TryGetValue(r.Sym, out var ii) ? ii.Info : null;
            it.Desc = info?.Description ?? "";
            it.Cat = Fmt.TopCat(info?.Category);
            bool has = r.NowAt > 0;
            var (level, text, ratio) = Fmt.Judge(r.Now, r.Usual, r.PP, r.Live);
            it.NowText = has ? Fmt.Num(r.Now, r.PP, r.PT) : "–";
            it.Unit = has ? Fmt.Unit(r.PP) : "";
            it.UsualText = r.HasUsual ? Fmt.Num(r.Usual, r.PP, r.PT) : "–";
            it.StatusText = has ? text : "";
            it.Level = level;
            it.Ratio = ratio;
            it.Live = r.Live;
            it.Spark = r.Spark;
            it.PeakText = r.MaxAt > 0 ? Fmt.Num(r.Max, r.PP, r.PT) : "–";
            it.PeakTime = r.MaxAt > 0 ? " " + Fmt.Clock(r.MaxAt) : "";
            it.PeakRatio = r.Max / Math.Max(r.Usual, Data.FloorPts(r.PP));
            it.Watched = Config.P.Watch.Contains(r.Sym);
        }
        foreach (var gone in bySym.Keys.Where(k => !seen.Contains(k)).ToList()) bySym.Remove(gone);
        UpdateCats();
    }

    // ------------------------------------------------------------- filter & sort

    void Apply()
    {
        if (last == null) return;
        string q = SearchBox.Text.Trim();
        IEnumerable<OverviewItem> rows = bySym.Values;
        if (Config.P.Cat == "watch") rows = rows.Where(r => r.Watched);
        else if (Config.P.Cat != "all") rows = rows.Where(r => r.Cat == Config.P.Cat);
        if (q.Length > 0) rows = rows.Where(r => r.Sym.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Desc.Contains(q, StringComparison.OrdinalIgnoreCase));
        var desired = (Config.P.Sort switch
        {
            "name" => rows.OrderBy(r => r.Sym, StringComparer.Ordinal),
            "peak" => rows.OrderByDescending(r => r.PeakRatio).ThenBy(r => r.Sym, StringComparer.Ordinal),
            _ => rows.OrderByDescending(r => r.Ratio).ThenByDescending(r => r.Live).ThenBy(r => r.Sym, StringComparer.Ordinal),
        }).ToList();

        // update the list in place so selection and scroll position survive refreshes
        syncing = true;
        var keep = desired.ToHashSet();
        for (int i = items.Count - 1; i >= 0; i--) if (!keep.Contains(items[i])) items.RemoveAt(i);
        for (int i = 0; i < desired.Count; i++)
        {
            int cur = items.IndexOf(desired[i]);
            if (cur < 0) items.Insert(i, desired[i]);
            else if (cur != i) items.Move(cur, i);
        }
        if (Details.Sym != null && (List.SelectedItem as OverviewItem)?.Sym != Details.Sym)
            List.SelectedItem = items.FirstOrDefault(x => x.Sym == Details.Sym);
        syncing = false;

        EmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = Config.P.Cat == "watch" && q.Length == 0
            ? "Your watchlist is empty.\nOpen “All” and click the star next to an instrument to keep it here."
            : "Nothing matches.";
    }

    void UpdateCats()
    {
        var cats = bySym.Values.Select(r => r.Cat).Distinct().OrderBy(Fmt.CatRank).ThenBy(c => c, StringComparer.Ordinal).ToList();
        if (Config.P.Cat != "watch" && Config.P.Cat != "all" && !cats.Contains(Config.P.Cat)) Config.P.Cat = "watch";
        string sig = string.Join("|", cats) + "#" + Config.P.Cat;
        if (sig == catsSig) return;
        catsSig = sig;
        Cats.Children.Clear();
        foreach (var (key, label) in new[] { ("watch", "Watchlist"), ("all", "All") }.Concat(cats.Select(c => (c, c))))
        {
            var rb = new RadioButton { Content = label, GroupName = "cat", Style = (Style)FindResource("Chip"), IsChecked = Config.P.Cat == key, Tag = key };
            rb.Checked += (_, _) => { Config.P.Cat = (string)rb.Tag; Config.Save(); catsSig = string.Join("|", cats) + "#" + Config.P.Cat; Apply(); };
            Cats.Children.Add(rb);
        }
    }

    // ------------------------------------------------------------- header

    void UpdateHeader(Source s)
    {
        long now = Data.Now;
        bool rec = s.Recording(now);
        TitleText.Text = Host.BrokerName(s.Id);
        LedeText.Text = $"{s.Symbols.Count} instruments · {s.Server} · " + (rec ? "recording, updated " + Fmt.Clock(now, true) : "last data " + Fmt.Ago(s.LastWrite));
        if (rec) Note.Visibility = Visibility.Collapsed;
        else
        {
            // EA v1.31+ writes a heartbeat, so silence means it stopped; with older EAs
            // silence can also be closed markets
            Note.Visibility = Visibility.Visible;
            NoteText.Inlines.Clear();
            string name = Fmt.ShortBroker(s);
            if (s.HasAlive)
            {
                NoteText.Inlines.Add(Ui.Run($"The EA in {name} has stopped. ", weight: FontWeights.SemiBold));
                NoteText.Inlines.Add(Ui.Run($"Its last signal was {Fmt.Ago(s.LastSeen)}. Attach SpreadSentinel to a chart in that terminal to record again. "));
            }
            else
            {
                long quiet = now - s.LastSeen;
                NoteText.Inlines.Add(Ui.Run(quiet < 86400 ? $"No new data for {Fmt.Dur(quiet).Split(' ')[0]}. " : $"No new data since {Fmt.DayName(s.LastSeen)}. ", weight: FontWeights.SemiBold));
                NoteText.Inlines.Add(Ui.Run($"If markets are open, the EA in {name} has stopped. Attach SpreadSentinel (v1.31 or later) to a chart there to record again. "));
            }
            NoteText.Inlines.Add(Ui.Run("Showing the last recorded data.", "Muted"));
        }
        UpdateHeadline(s);
    }

    void UpdateHeadline(Source s)
    {
        Headline.Inlines.Clear();
        if (last == null) return;
        if (s.Recording(Data.Now))
        {
            var all = bySym.Values.ToList();
            var mine = all.Where(r => r.Watched).ToList();
            var scope = mine.Count > 0 ? mine : all;
            var wide = scope.Where(r => r.Ratio >= 1.5).OrderByDescending(r => r.Ratio).ToList();
            if (!scope.Any(r => r.Live))
                Headline.Inlines.Add(Ui.Run(mine.Count > 0 ? "Your watchlist instruments are not quoting right now (markets closed). " : "Nothing is quoting right now (markets closed). "));
            else if (wide.Count == 0)
                Headline.Inlines.Add(Ui.Run(mine.Count > 0 ? "Everything in your watchlist is at its usual spread. " : "Spreads are at their usual levels. "));
            else
            {
                Headline.Inlines.Add(Ui.Run((wide.Count == 1 ? "One instrument is" : wide.Count + " instruments are") + " wider than usual" + (mine.Count > 0 ? " in your watchlist" : "") + ": "));
                for (int i = 0; i < Math.Min(3, wide.Count); i++)
                {
                    if (i > 0) Headline.Inlines.Add(Ui.Run(", "));
                    var sym = wide[i].Sym;
                    var link = new Hyperlink(new Run(sym)) { Foreground = Theme.Brush("Text") };
                    link.Click += (_, _) => Select(sym);
                    Headline.Inlines.Add(link);
                    Headline.Inlines.Add(Ui.Run(" " + Fmt.Ratio(wide[i].Ratio), wide[i].Ratio >= 2.5 ? "Bad" : "Warn"));
                }
                Headline.Inlines.Add(Ui.Run(wide.Count > 3 ? "… " : ". "));
            }
        }
        if (Host.LatestNews?.Upcoming.FirstOrDefault() is { } next)
        {
            Headline.Inlines.Add(Ui.Run("Next release: ", "Muted"));
            var link = new Hyperlink(new Run($"{next.Ev.Currency} {next.Ev.Name}")) { Foreground = Theme.Brush("Text") };
            link.Click += (_, _) => Host.GoNews();
            Headline.Inlines.Add(link);
            Headline.Inlines.Add(Ui.Run(" " + Fmt.Rel(next.Ev.T - Data.Now), "Muted"));
        }
    }

    void ShowNoTerminals()
    {
        TitleText.Text = "No data yet";
        LedeText.Text = "";
        Note.Visibility = Visibility.Visible;
        NoteText.Inlines.Clear();
        NoteText.Inlines.Add(Ui.Run("Attach the SpreadSentinel EA to one chart in each MetaTrader 5 terminal. ", weight: FontWeights.SemiBold));
        NoteText.Inlines.Add(Ui.Run("Terminals appear here within a few seconds. If your terminals run in portable mode, choose their folder in Settings."));
        Headline.Inlines.Clear();
        TerminalChanged();
        Cats.Children.Clear();
    }

    // ------------------------------------------------------------- details pane

    public void OpenFor(string sym) => Select(sym);

    void Select(string sym)
    {
        var it = items.FirstOrDefault(x => x.Sym == sym);
        if (it != null) { List.SelectedItem = it; List.ScrollIntoView(it); }
        else OpenDetails(sym);
    }

    void OpenDetails(string sym)
    {
        if (DetailBorder.Visibility != Visibility.Visible)
        {
            DetailBorder.Visibility = Splitter.Visibility = Visibility.Visible;
            DetailCol.Width = new GridLength(detailWidth);
            DetailCol.MinWidth = 440;
        }
        _ = Details.Show(Host, sym);
    }

    public bool CloseDetails()
    {
        if (DetailBorder.Visibility != Visibility.Visible) return false;
        if (DetailCol.ActualWidth > 0) detailWidth = DetailCol.ActualWidth;
        DetailBorder.Visibility = Splitter.Visibility = Visibility.Collapsed;
        DetailCol.MinWidth = 0;
        DetailCol.Width = new GridLength(0);
        Details.Clear();
        syncing = true; List.SelectedItem = null; syncing = false;
        return true;
    }

    void Step(int dir)
    {
        int i = List.SelectedIndex + dir;
        if (i >= 0 && i < items.Count) { List.SelectedIndex = i; List.ScrollIntoView(items[i]); }
    }

    public void FocusSearch() { SearchBox.Focus(); SearchBox.SelectAll(); }

    void Star_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.Tag is string sym) Host.ToggleWatch(sym);
        e.Handled = true;
    }
}
