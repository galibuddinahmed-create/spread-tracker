// Settings (config.json next to the exe, compatible with earlier versions),
// the log file, and how numbers and times are written.
using System.IO;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SpreadSentinel.Engine;

public static class AppPaths
{
    public static string ExeDir => AppContext.BaseDirectory;
    public static string ConfigFile => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? ExeDir, "config.json");
    public static string LocalData
    {
        get
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpreadSentinel");
            Directory.CreateDirectory(d);
            return d;
        }
    }
    public static string DefaultDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MetaQuotes", "Terminal", "Common", "Files", "SpreadSentinel");
}

public static class Log
{
    static readonly object gate = new();
    public static void Write(string msg)
    {
        try
        {
            lock (gate)
            {
                var p = Path.Combine(AppPaths.LocalData, "dashboard.log");
                if (File.Exists(p) && new FileInfo(p).Length > 1 << 20) File.Delete(p);
                File.AppendAllText(p, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + msg + Environment.NewLine);
            }
        }
        catch { }
    }
}

public sealed class Prefs
{
    public string View { get; set; } = "overview";
    public string Source { get; set; } = "";
    public List<string> Watch { get; set; }
    public string Units { get; set; } = "pips";     // pips (FX) & price (others) | points
    public string Tz { get; set; } = "local";       // local | gmt
    public string Theme { get; set; } = "system";   // system | light | dark
    public int Hist { get; set; } = 5;              // trading days "usual" is learned from
    public int MinImp { get; set; } = 2;            // 2 = medium & high, 3 = high only
    public string Cat { get; set; } = "watch";
    public string Sort { get; set; } = "unusual";
    public string CmpSet { get; set; } = "watch";
    public string CmpPeriod { get; set; } = "hist";
    public string CmpMetric { get; set; } = "avg";
    [JsonPropertyName("pbroker")] public string PBroker { get; set; } = "";
}

public sealed class WindowBox
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Right { get; set; }
    public double Bottom { get; set; }
    public bool Maximized { get; set; }
}

public static class Config
{
    // tolerant reading: earlier versions stored some numbers as text ("minImp": "2")
    static readonly JsonSerializerOptions Opt = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };
    static JsonObject root = new();
    public static Prefs P = new();
    public static string DataDir = "";
    public static WindowBox Window;

    public static void Load()
    {
        try
        {
            if (File.Exists(AppPaths.ConfigFile)) root = JsonNode.Parse(File.ReadAllText(AppPaths.ConfigFile)) as JsonObject ?? new();
        }
        catch (Exception e) { Log.Write("config.json unreadable: " + e.Message); root = new(); }
        DataDir = (string)root["dataDir"] ?? AppPaths.DefaultDataDir;
        if (string.IsNullOrWhiteSpace(DataDir)) DataDir = AppPaths.DefaultDataDir;
        var fixedDir = NormalizeDataDir(DataDir);
        if (fixedDir != DataDir) { Log.Write($"data folder {DataDir} corrected to {fixedDir}"); DataDir = fixedDir; }
        try { Window = root["window"]?.Deserialize<WindowBox>(Opt); } catch { Window = null; }
        if (root["ui"] is JsonObject ui)
        {
            try { P = ui.Deserialize<Prefs>(Opt) ?? new Prefs(); }
            catch (Exception e)
            {
                // keep whatever can be read rather than losing the watchlist
                Log.Write("settings partly unreadable: " + e.Message);
                P = new Prefs();
                foreach (var prop in typeof(Prefs).GetProperties())
                {
                    var name = prop.GetCustomAttributes(typeof(JsonPropertyNameAttribute), false).FirstOrDefault() is JsonPropertyNameAttribute a ? a.Name : JsonNamingPolicy.CamelCase.ConvertName(prop.Name);
                    if (ui[name] is JsonNode node)
                        try { prop.SetValue(P, node.Deserialize(prop.PropertyType, Opt)); } catch { }
                }
            }
            // earlier versions: their instrument selection becomes the watchlist
            if (P.Watch == null && ui["sym"] is JsonArray sym && sym.Count > 0) P.Watch = sym.Select(x => (string)x).Where(x => x != null).ToList();
            if (ui["tz"] == null && ui["tzGmt"] is JsonValue g && g.TryGetValue<bool>(out var gmt) && gmt) P.Tz = "gmt";
        }
        if (P.Hist < 1 || P.Hist > 30) P.Hist = 5;
        Data.Dir = DataDir;
    }

    public static void Save()
    {
        try
        {
            root["dataDir"] = DataDir;
            root["port"] ??= 8787;
            if (Window != null) root["window"] = JsonSerializer.SerializeToNode(Window, Opt);
            var ui = JsonSerializer.SerializeToNode(P, Opt) as JsonObject;
            root["ui"] = ui;
            File.WriteAllText(AppPaths.ConfigFile, root.ToJsonString(Opt));
        }
        catch (Exception e) { Log.Write("cannot save config.json: " + e.Message); }
    }

    /// <summary>
    /// Maps the folders people tend to pick onto the SpreadSentinel folder that holds one
    /// folder per terminal: a terminal's own folder (has info.csv) becomes its parent, and a
    /// Files folder containing SpreadSentinel becomes that subfolder.
    /// </summary>
    public static string NormalizeDataDir(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return dir;
        dir = Path.TrimEndingDirectorySeparator(dir.Trim());
        if (File.Exists(Path.Combine(dir, "info.csv")) || File.Exists(Path.Combine(dir, "symbols.csv")))
            return Path.GetDirectoryName(dir) ?? dir;
        if (Directory.Exists(Path.Combine(dir, "SpreadSentinel"))) return Path.Combine(dir, "SpreadSentinel");
        return dir;
    }
}

/// <summary>Number and time formatting following the user's settings.</summary>
public static class Fmt
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static Prefs P => Config.P;
    static bool Gmt => P.Tz == "gmt";

    /// <summary>Points to the shown unit: pips for FX (pp > 1), price difference for everything else, or raw points.</summary>
    public static double Val(double v, double pp, double pt)
    {
        if (P.Units == "points") return v;
        if (pp > 1) return v / pp;
        return pt > 0 ? v * pt : v;
    }

    public static string Num(double v, double pp, double pt)
    {
        double x = Val(v, pp, pt), a = Math.Abs(x);
        if (double.IsNaN(x) || double.IsInfinity(x)) return "–";
        if (P.Units == "points") return x.ToString(a >= 100 || x == Math.Floor(x) ? "0" : "0.0", Inv);
        if (pp > 1 || a >= 0.1 || a == 0) return x.ToString(a >= 100 ? "0" : a >= 10 ? "0.0" : "0.00", Inv);
        return x.ToString("G2", Inv);
    }

    public static string Unit(double pp) => P.Units == "points" ? "pts" : pp > 1 ? "pips" : "";

    public static DateTime Time(long unix)
    {
        var u = DateTimeOffset.FromUnixTimeSeconds(unix);
        return Gmt ? u.UtcDateTime : u.LocalDateTime;
    }

    public static string Clock(long unix, bool secs = false) => Time(unix).ToString(secs ? "HH:mm:ss" : "HH:mm", Inv);
    public static string DayName(long unix) => Time(unix).ToString("ddd d MMM", CultureInfo.CurrentCulture);
    public static string DayName(string gmtDay) =>
        DateTime.ParseExact(gmtDay, "yyyyMMdd", Inv).ToString("ddd d MMM", CultureInfo.CurrentCulture);
    public static string TzName => Gmt ? "GMT" : "local time";
    public static int TzOffsetSeconds(long unix) => Gmt ? 0 : (int)TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.FromUnixTimeSeconds(unix)).TotalSeconds;

    public static string Dur(double s)
    {
        long v = (long)Math.Round(s);
        if (v < 60) return v + "s";
        if (v < 3600) return $"{v / 60}m {v % 60:00}s";
        return $"{v / 3600}h {v % 3600 / 60:00}m";
    }

    public static string Rel(long s) =>
        s < 60 ? "now" : s < 3600 ? $"in {Math.Round(s / 60.0)}m" : $"in {s / 3600}h {s % 3600 / 60:00}m";

    public static string Ago(long unix)
    {
        long s = Data.Now - unix;
        if (s < 120) return "just now";
        if (s < 3600) return $"{s / 60} min ago";
        if (s < 86400) return $"{s / 3600} h ago";
        return DayName(unix) + ", " + Clock(unix);
    }

    public enum Level { Normal, Elevated, Wide, Closed }

    /// <summary>How the spread now compares with its usual level.</summary>
    public static (Level level, string text, double ratio) Judge(double now, double usual, double pp, bool live)
    {
        if (!live) return (Level.Closed, "closed", 0);
        double r = now / Math.Max(usual, Data.FloorPts(pp));
        if (r >= 2.5) return (Level.Wide, $"×{r.ToString("0.0", Inv)} usual", r);
        if (r >= 1.5) return (Level.Elevated, $"×{r.ToString("0.0", Inv)} usual", r);
        return (Level.Normal, "normal", r);
    }

    public static string Ratio(double r) => "×" + r.ToString("0.0", Inv);

    public static string ShortBroker(Source s) =>
        System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(s.Broker ?? s.Id, @"\b(Pty|Ltd|LLC|Limited|Inc|Corp|Markets?|Global|Group|Trading|Capital)\b\.?", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
            @"[\s,]+", " ").Trim() is { Length: > 0 } n ? n : (s.Broker ?? s.Id);

    public static string TopCat(string cat)
    {
        var c = (cat ?? "").Split('/')[0].Trim();
        return c.Length > 0 ? c : "Other";
    }

    public static int CatRank(string c)
    {
        var k = c.ToLowerInvariant();
        string[] order = ["forex", "fx", "currenc", "metal", "gold", "ind", "commod", "energ", "oil", "soft", "agri", "crypto", "equit", "share", "stock", "etf"];
        int i = Array.FindIndex(order, o => k.StartsWith(o) || k.Contains(o));
        return i < 0 ? 99 : i;
    }
}
