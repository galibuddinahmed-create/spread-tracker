// Light / dark: Windows 11 Fluent controls (WPF ThemeMode) plus the app's own
// semantic brushes, swapped together and following Windows when set to System.
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using SpreadSentinel.Engine;

namespace SpreadSentinel;

public static class Theme
{
    public static bool Dark { get; private set; }
    public static event Action Changed;

    // key, light, dark
    static readonly (string Key, string Light, string Dark)[] Palette =
    [
        ("Text",   "#18181B", "#EDEDEF"),
        ("Muted",  "#6B6B75", "#A1A1AA"),
        ("Faint",  "#A1A1AA", "#62626B"),
        ("Line",   "#E7E7EA", "#2C2C31"),
        ("Soft",   "#0D000000", "#12FFFFFF"),
        ("Soft2",  "#17000000", "#1FFFFFFF"),
        ("Panel",  "#B3FFFFFF", "#33000000"),
        ("Accent", "#2563EB", "#6B9BFF"),
        ("Warn",   "#B86E0B", "#F0B13C"),
        ("Bad",    "#DC2626", "#F87171"),
        ("Ok",     "#15803D", "#4ADE80"),
        ("Star",   "#E5A50A", "#F5C443"),
        ("TipBg",  "#18181B", "#F4F4F5"),
        ("TipFg",  "#FFFFFF", "#18181B"),
        ("B0", "#2563EB", "#6B9BFF"),
        ("B1", "#E8890C", "#F0B13C"),
        ("B2", "#0D9488", "#2DD4BF"),
        ("B3", "#9333EA", "#C084FC"),
        ("B4", "#DB2777", "#F472B6"),
    ];

    public static void Init()
    {
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category == UserPreferenceCategory.General && Config.P.Theme == "system")
                Application.Current?.Dispatcher.BeginInvoke(Apply);
        };
        Apply();
    }

    public static void Apply()
    {
        var mode = Config.P.Theme;
        Dark = mode == "dark" || (mode != "light" && SystemUsesDark());
#pragma warning disable WPF0001 // ThemeMode is the supported way to get the Windows 11 look
        Application.Current.ThemeMode = mode == "dark" ? ThemeMode.Dark : mode == "light" ? ThemeMode.Light : ThemeMode.System;
#pragma warning restore WPF0001
        var res = Application.Current.Resources;
        foreach (var (key, light, dark) in Palette)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(Dark ? dark : light));
            b.Freeze();
            res[key] = b;
        }
        Changed?.Invoke();
    }

    public static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
    public static string BrokerKey(int index) => "B" + (Math.Max(0, index) % 5);

    static bool SystemUsesDark()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }
}
