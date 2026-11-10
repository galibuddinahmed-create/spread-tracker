using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SpreadSentinel.Engine;

namespace SpreadSentinel;

public sealed class InstrumentInfo
{
    public SymbolInfo Info;
    public List<string> Sources = new();
}

public partial class MainWindow : Window
{
    public List<Source> Sources { get; private set; } = new();
    public Dictionary<string, InstrumentInfo> Instruments { get; private set; } = new();
    public NewsResult LatestNews;   // for the overview headline and the News page
    DateTime newsAt = DateTime.MinValue;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(10) };
    bool busy;

    static readonly string[] DefaultWatch = ["EURUSD", "GBPUSD", "USDJPY", "AUDUSD", "USDCAD", "USDCHF", "NZDUSD", "XAUUSD", "US30", "US500", "NAS100", "GER40", "BTCUSD"];

    public MainWindow()
    {
        InitializeComponent();
        RestorePlacement();
        OverviewPage.Host = NewsPage.Host = ComparePage.Host = this;
        NavOverview.Checked += (_, _) => Show("overview");
        NavNews.Checked += (_, _) => Show("news");
        NavCompare.Checked += (_, _) => Show("compare");
        TerminalBtn.Click += (_, _) => OpenTerminalMenu();
        SettingsBtn.Click += (_, _) => OpenSettings();
        PreviewKeyDown += OnKey;
        Closing += (_, _) => { SavePlacement(); Config.Save(); };
        Theme.Changed += () => { OverviewPage.Repaint(); NewsPage.Repaint(); ComparePage.Repaint(); };
        timer.Tick += async (_, _) => await RefreshAll();
        Loaded += async (_, _) =>
        {
            (Config.P.View switch { "news" => NavNews, "compare" => NavCompare, _ => NavOverview }).IsChecked = true;
            await RefreshAll(force: true);
            timer.Start();
        };
    }

    public Source Current => Sources.FirstOrDefault(s => s.Id == Config.P.Source);
    public string BrokerName(string id)
    {
        var s = Sources.FirstOrDefault(x => x.Id == id);
        if (s == null) return id;
        var n = Fmt.ShortBroker(s);
        return Sources.Count(x => Fmt.ShortBroker(x) == n) > 1 ? n + " #" + s.Account : n;
    }
    public string BrokerBrush(string id) => Theme.BrokerKey(Sources.FindIndex(s => s.Id == id));

    void Show(string view)
    {
        Config.P.View = view;
        OverviewPage.Visibility = view == "overview" ? Visibility.Visible : Visibility.Collapsed;
        NewsPage.Visibility = view == "news" ? Visibility.Visible : Visibility.Collapsed;
        ComparePage.Visibility = view == "compare" ? Visibility.Visible : Visibility.Collapsed;
        TerminalBtn.Visibility = view == "overview" ? Visibility.Visible : Visibility.Hidden;
        Config.Save();
        if (IsLoaded) _ = RefreshAll(force: view == "news");
    }

    /// <summary>Rescans the data and refreshes the visible page (every 10 s and on demand).</summary>
    public async Task RefreshAll(bool force = false)
    {
        if (busy) return;
        busy = true;
        try
        {
            Sources = await Task.Run(Data.ScanSources);
            if (Current == null)
                Config.P.Source = (Sources.FirstOrDefault(s => s.Recording(Data.Now)) ?? Sources.FirstOrDefault())?.Id ?? "";
            Instruments = new();
            foreach (var s in Sources)
                foreach (var (sym, si) in s.Symbols)
                {
                    if (!Instruments.TryGetValue(sym, out var ii)) Instruments[sym] = ii = new InstrumentInfo { Info = si };
                    ii.Sources.Add(s.Id);
                }
            if (Config.P.Watch == null && Instruments.Count > 0)
            {
                Config.P.Watch = DefaultWatch.Where(Instruments.ContainsKey).ToList();
                if (Config.P.Watch.Count == 0) Config.P.Watch = Instruments.Keys.Order().Take(10).ToList();
                Config.Save();
            }
            Config.P.Watch ??= new();
            UpdateHeader();

            if (force || DateTime.UtcNow - newsAt > TimeSpan.FromSeconds(Config.P.View == "news" ? 10 : 60))
            {
                var srcs = Sources; var fav = Config.P.Watch.ToHashSet(); int hist = Config.P.Hist, imp = Config.P.MinImp;
                LatestNews = await Task.Run(() => Queries.News(srcs, hist, imp, fav));
                newsAt = DateTime.UtcNow;
            }
            switch (Config.P.View)
            {
                case "news": NewsPage.Render(); break;
                case "compare": await ComparePage.Refresh(); break;
                default: await OverviewPage.Refresh(); break;
            }
#if DEBUG
            Log.Write($"mem: managed {GC.GetTotalMemory(false) >> 20} MB, working set {Environment.WorkingSet >> 20} MB");
#endif
        }
        catch (Exception e) { Log.Write("refresh: " + e); }
        finally { busy = false; }
    }

    void UpdateHeader()
    {
        var s = Current;
        TerminalName.Text = s != null ? BrokerName(s.Id) : "No terminals";
        TerminalDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, s != null && s.Recording(Data.Now) ? "Ok" : "Faint");
    }

    void OpenTerminalMenu()
    {
        var menu = new ContextMenu { PlacementTarget = TerminalBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        if (Sources.Count == 0)
            menu.Items.Add(new MenuItem { Header = "No terminals found - check the data folder in Settings", IsEnabled = false });
        foreach (var s in Sources)
        {
            long now = Data.Now;
            string state = s.Recording(now) ? "Recording" : (s.HasAlive ? "EA stopped" : "No new data") + " · last " + Fmt.Ago(s.LastSeen);
            var head = new StackPanel { Margin = new Thickness(0, 2, 0, 2) };
            head.Children.Add(Ui.Row(Ui.Dot(s.Recording(now) ? "Ok" : "Faint"),
                Ui.Text(BrokerName(s.Id), 14, "Text", FontWeights.SemiBold, new Thickness(9, 0, 6, 0)), Ui.Text("#" + s.Account, 13, "Faint")));
            head.Children.Add(Ui.Text($"{state} · {s.Symbols.Count} instruments · {s.Server}", 12, "Muted", margin: new Thickness(16, 1, 0, 0)));
            var item = new MenuItem { Header = head, IsCheckable = true, IsChecked = s.Id == Config.P.Source };
            item.Click += async (_, _) => { Config.P.Source = s.Id; Config.Save(); UpdateHeader(); OverviewPage.TerminalChanged(); await RefreshAll(); };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    void OpenSettings()
    {
        var w = new SettingsWindow { Owner = this };
        w.ShowDialog();
        if (w.DataFolderChanged)
        {
            Data.ResetCache(); Summaries.Reset();
            Config.P.Source = "";
            OverviewPage.TerminalChanged();
        }
        newsAt = DateTime.MinValue;
        _ = RefreshAll(force: true);
    }

    public void ToggleWatch(string sym)
    {
        var w = Config.P.Watch ??= new();
        if (!w.Remove(sym)) w.Add(sym);
        Config.Save();
        OverviewPage.WatchChanged();
    }

    public void GoNews() => NavNews.IsChecked = true;

    public void ShowInstrument(string sym)
    {
        NavOverview.IsChecked = true;
        OverviewPage.OpenFor(sym);
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        bool typing = Keyboard.FocusedElement is TextBox;
        if (e.Key == Key.F5) { e.Handled = true; newsAt = DateTime.MinValue; _ = RefreshAll(force: true); }
        else if (e.Key == Key.Escape) { if (Config.P.View == "overview" && OverviewPage.CloseDetails()) e.Handled = true; }
        else if (!typing && (e.Key == Key.OemQuestion || e.Key == Key.Divide)) { NavOverview.IsChecked = true; OverviewPage.FocusSearch(); e.Handled = true; }
        else if (!typing && e.Key == Key.S && Config.P.View == "overview" && OverviewPage.SelectedSym is { } sym) { ToggleWatch(sym); e.Handled = true; }
    }

    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true; Topmost = false;
        Focus();
    }

    void RestorePlacement()
    {
        var b = Config.Window;
        if (b == null || b.Right - b.Left < 600 || b.Bottom - b.Top < 400) return;
        var r = new Rect(b.Left, b.Top, b.Right - b.Left, b.Bottom - b.Top);
        // only if the saved spot is on a screen
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (!screen.IntersectsWith(r)) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = r.Left; Top = r.Top; Width = Math.Min(r.Width, screen.Width); Height = Math.Min(r.Height, screen.Height);
        if (b.Maximized) WindowState = WindowState.Maximized;
    }

    void SavePlacement()
    {
        var r = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (r.IsEmpty) return;
        Config.Window = new WindowBox { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom, Maximized = WindowState == WindowState.Maximized };
    }
}
