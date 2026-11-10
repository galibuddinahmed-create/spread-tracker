using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SpreadSentinel.Engine;

namespace SpreadSentinel;

public partial class SettingsWindow : Window
{
    public bool DataFolderChanged { get; private set; }

    public SettingsWindow()
    {
        InitializeComponent();
        DirBox.Text = Config.DataDir;
        About.Text = $"Spread Sentinel {typeof(App).Assembly.GetName().Version?.ToString(2)}" +
                     (Summaries.IndexDone < Summaries.IndexTotal ? $" · learning history {Summaries.IndexDone}/{Summaries.IndexTotal}" : "");

        AddRow("Spreads in", "pips & price shows FX in pips and everything else as a price difference",
            [("pips", "Pips & price"), ("points", "Points")], Config.P.Units, v => Config.P.Units = v);
        AddRow("Times", null, [("local", "Local"), ("gmt", "GMT")], Config.P.Tz, v => Config.P.Tz = v);
        AddRow("Appearance", null, [("system", "System"), ("light", "Light"), ("dark", "Dark")], Config.P.Theme, v => { Config.P.Theme = v; Theme.Apply(); });
        AddRow("“Usual” is learned from", "how many recent trading days define an instrument's usual spread",
            [("3", "3 days"), ("5", "5 days"), ("10", "10 days"), ("20", "20 days")], Config.P.Hist.ToString(), v => Config.P.Hist = int.Parse(v));
        AddRow("News", null, [("2", "Medium & high"), ("3", "High only")], Config.P.MinImp.ToString(), v => Config.P.MinImp = int.Parse(v));

        Browse.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog { Title = "Select the SpreadSentinel data folder", InitialDirectory = Directory.Exists(DirBox.Text) ? DirBox.Text : "" };
            if (dlg.ShowDialog(this) == true) { DirBox.Text = dlg.FolderName; ApplyDir(); }
        };
        SaveDir.Click += (_, _) => ApplyDir();
        DirBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { ApplyDir(); e.Handled = true; } };
        Done.Click += (_, _) => Close();
    }

    void ApplyDir()
    {
        var dir = Config.NormalizeDataDir(DirBox.Text);
        if (string.IsNullOrWhiteSpace(dir) || dir == Config.DataDir) return;
        Config.DataDir = Data.Dir = dir;
        DirBox.Text = dir;
        Config.Save();
        DataFolderChanged = true;
    }

    void AddRow(string label, string hint, (string Value, string Label)[] options, string current, Action<string> set)
    {
        int r = Rows.RowDefinitions.Count;
        Rows.RowDefinitions.Add(new RowDefinition { Height = new GridLength(48) });
        var line = new Border { BorderThickness = new Thickness(0, 1, 0, 0) };
        line.SetResourceReference(Border.BorderBrushProperty, "Line");
        Grid.SetRow(line, r); Grid.SetColumnSpan(line, 2);
        Rows.Children.Add(line);
        var text = Ui.Text(label, 14, "Muted");
        if (hint != null) text.ToolTip = hint;
        Grid.SetRow(text, r);
        Rows.Children.Add(text);
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (value, name) in options)
        {
            var rb = new RadioButton { Content = name, GroupName = "s" + r, Style = (Style)FindResource("Seg"), IsChecked = value == current };
            rb.Checked += (_, _) => { set(value); Config.Save(); };
            p.Children.Add(rb);
        }
        var box = new Border { Style = (Style)FindResource("SegBox"), Child = p, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(box, r); Grid.SetColumn(box, 1);
        Rows.Children.Add(box);
    }
}
