// Per-day summaries. Everything shown about a day - hourly spread profile,
// day statistics, a sparkline and the spread reaction to every calendar event -
// is computed once from that day's spreads file. Past days never change, so
// their summaries are saved to disk and multi-day figures ("usual spread at this
// hour", "after news", "5-day average") stay instant.
using System.IO;
using System.Text.Json;

namespace SpreadSentinel.Engine;

public sealed class HourStat
{
    public double Med, P90;   // time-weighted, points
    public long Cov;          // seconds with data
}

public sealed class Reaction
{
    public long T;
    public string Cur = "", Name = "";
    public int Imp;
    public double Base, Peak;   // median 15 -> 5 min before; max 2 min before -> 5 min after
    public long PeakAt;
    public long Settle = -1;    // seconds after the event until calm again; -1 = never in the data
}

public sealed class SymDay
{
    public HourStat[] Hours = NewHours();
    public double Avg, Med, P95, Max;
    public long MaxAt, Cov, WideSec;   // WideSec: time above 2x median (and 1 pip / point above it)
    public double Last;
    public long LastAt, LastEnd;       // the latest value is current until LastEnd
    public double[] Spark = NewSpark(); // max per 30 min, -1 = no data
    public List<Reaction> React = new();

    static HourStat[] NewHours() { var h = new HourStat[24]; for (int i = 0; i < 24; i++) h[i] = new HourStat(); return h; }
    static double[] NewSpark() { var s = new double[48]; Array.Fill(s, -1); return s; }
}

public sealed class DaySummary
{
    public int Version;
    public string Day = "";
    public long Size, Mod;
    public Dictionary<string, SymDay> Syms = new();
    [System.Text.Json.Serialization.JsonIgnore] public DateTime At;
}

public static class Summaries
{
    const int Version = 2;
    static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
    static readonly Dictionary<string, DaySummary> sums = new();
    static readonly object sumLock = new();
    static readonly object computeLock = new();   // one heavy file parse at a time

    public static int IndexDone, IndexTotal;
    static int computed;   // summaries built from files (not the disk cache)

    public static void Reset() { lock (sumLock) sums.Clear(); }

    static string CachePath(string srcId, string day) =>
        Path.Combine(AppPaths.LocalData, "cache-v2", srcId, day + ".json");

    // ------------------------------------------------------------- computing

    static DaySummary Summarize(Source src, string day, long now)
    {
        var path = Data.SpreadPath(src.Id, day);
        if (!File.Exists(path)) return null;
        var fi = new FileInfo(path);
        var rows = Data.LoadRows(path, src.StepCap);
        if (rows == null) return null;
        var (from, to) = Data.DayBounds(day);
        var events = Data.LoadEvents(src.Id, day);
        var ds = new DaySummary
        {
            Version = Version, Day = day, Size = fi.Length,
            Mod = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeSeconds(), At = DateTime.UtcNow,
        };
        foreach (var (sym, r) in rows)
        {
            var sg = Data.Segments(r, from, to, now);
            if (sg.Count == 0) continue;
            double pp = src.Pip(sym);
            var sd = new SymDay
            {
                Cov = Data.Coverage(sg), Avg = Data.WeightedAvg(sg),
                Med = Data.WeightedPct(sg, 0.5), P95 = Data.WeightedPct(sg, 0.95),
            };
            var lr = r[^1];
            sd.Last = lr.Sp; sd.LastAt = lr.T; sd.LastEnd = lr.E;
            double wideThr = Math.Max(2 * sd.Med, sd.Med + pp);
            var hours = new List<Seg>[24];
            foreach (var x in sg)
            {
                if (sd.MaxAt == 0 || x.V > sd.Max) { sd.Max = x.V; sd.MaxAt = x.S; }
                if (x.V > wideThr) sd.WideSec += x.E - x.S;
                for (long s = x.S; s < x.E;)   // split at hour boundaries
                {
                    long h = (s - from) / 3600, e = Math.Min(x.E, from + (h + 1) * 3600);
                    if (h >= 0 && h < 24) (hours[h] ??= new List<Seg>()).Add(new Seg(s, e, x.V));
                    s = e;
                }
                for (long b = (x.S - from) / 1800; b <= (x.E - 1 - from) / 1800 && b < 48; b++)
                    if (b >= 0 && x.V > sd.Spark[b]) sd.Spark[b] = x.V;
            }
            for (int h = 0; h < 24; h++)
                if (hours[h] != null)
                    sd.Hours[h] = new HourStat { Med = Data.WeightedPct(hours[h], 0.5), P90 = Data.WeightedPct(hours[h], 0.9), Cov = Data.Coverage(hours[h]) };
            src.Symbols.TryGetValue(sym, out var si);
            foreach (var ev in events)
                if (Data.Affected(si, sym, ev.Currency) && Reaction(r, ev, pp, now) is { } re)
                    sd.React.Add(re);
            ds.Syms[sym] = sd;
        }
        return ds;
    }

    /// <summary>One instrument around one event; null without data or before the 5 minutes after it have passed.</summary>
    static Reaction Reaction(List<Row> rows, CalEvent ev, double pp, long now)
    {
        if (ev.T + 300 > now) return null;
        var bas = Data.Segments(rows, ev.T - 900, ev.T - 300, now);
        var win = Data.Segments(rows, ev.T - 120, ev.T + 300, now);
        if (bas.Count == 0 || win.Count == 0) return null;
        var re = new Reaction { T = ev.T, Cur = ev.Currency, Imp = ev.Importance, Name = ev.Name, Base = Data.WeightedPct(bas, 0.5), PeakAt = win[0].S };
        foreach (var x in win) if (x.V > re.Peak) { re.Peak = x.V; re.PeakAt = x.S; }
        // settled: from the peak on, the spread stays <= 1.5x baseline (or
        // baseline + half a pip, whichever is larger) for 30 s without a data gap
        double thr = Math.Max(re.Base * 1.5, re.Base + Math.Max(1, pp / 2));
        long okSince = -1, prevEnd = -1;
        foreach (var x in Data.Segments(rows, re.PeakAt, ev.T + 3600, now))
        {
            if (x.S != prevEnd) okSince = -1;
            prevEnd = x.E;
            if (x.V > thr) { okSince = -1; continue; }
            if (okSince < 0) okSince = x.S;
            if (x.E - okSince >= 30) { re.Settle = Math.Max(okSince - ev.T, 0); break; }   // calm before the release = +0 s
        }
        return re;
    }

    // ------------------------------------------------------------- store

    /// <summary>
    /// The day's summary: today's is recomputed when its file has grown (at most every
    /// 5 s); past days come from memory, then the disk cache, and are computed once.
    /// </summary>
    public static DaySummary For(Source src, string day)
    {
        if (string.IsNullOrEmpty(day)) return null;
        var path = Data.SpreadPath(src.Id, day);
        if (!File.Exists(path)) return null;
        var fi = new FileInfo(path);
        long size = fi.Length, mod = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeSeconds();
        string key = src.Id + "|" + day;
        bool live = string.CompareOrdinal(day, Data.Today) >= 0 || DateTime.UtcNow - fi.LastWriteTimeUtc < TimeSpan.FromMinutes(15);

        DaySummary ds;
        lock (sumLock) sums.TryGetValue(key, out ds);
        if (ds != null && ds.Size == size && ds.Mod == mod) return ds;
        if (ds != null && live && DateTime.UtcNow - ds.At < TimeSpan.FromSeconds(5)) return ds;
        if (ds == null && !live)
        {
            try
            {
                var disk = JsonSerializer.Deserialize<DaySummary>(File.ReadAllBytes(CachePath(src.Id, day)), Json);
                if (disk != null && disk.Version == Version && disk.Size == size && disk.Mod == mod)
                {
                    lock (sumLock) sums[key] = disk;
                    return disk;
                }
            }
            catch { /* not cached yet */ }
        }

        lock (computeLock) ds = Summarize(src, day, Data.Now);
        Interlocked.Increment(ref computed);
        if (ds == null) return null;
        lock (sumLock) sums[key] = ds;
        if (!live)
        {
            Data.DropFile(path);   // the rows are no longer needed in memory
            try
            {
                var p = CachePath(src.Id, day);
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                File.WriteAllBytes(p, JsonSerializer.SerializeToUtf8Bytes(ds, Json));
            }
            catch (Exception e) { Log.Write("cannot cache summary: " + e.Message); }
        }
        return ds;
    }

    /// <summary>
    /// Summaries of the days before today, newest first: enough calendar days to
    /// hold n trading days, because weekend files only carry crypto.
    /// </summary>
    public static List<DaySummary> History(Source src, int n)
    {
        var res = new List<DaySummary>();
        string today = Data.Today;
        int limit = n + (n + 4) / 5 * 2 + 1;
        for (int i = src.Days.Count - 1; i >= 0 && res.Count < limit; i--)
        {
            if (string.CompareOrdinal(src.Days[i], today) >= 0) continue;
            if (For(src, src.Days[i]) is { } ds) res.Add(ds);
        }
        return res;
    }

    /// <summary>The instrument's newest n days with at least an hour of data.</summary>
    public static List<SymDay> SymDays(List<DaySummary> hist, string sym, int n)
    {
        var res = new List<SymDay>();
        foreach (var ds in hist)
            if (ds.Syms.TryGetValue(sym, out var sd) && sd.Cov >= 3600)
            {
                res.Add(sd);
                if (res.Count == n) break;
            }
        return res;
    }

    /// <summary>Usual spread (points) in a GMT hour: median of that hour's medians over the last n trading days, else today.</summary>
    public static double? UsualAt(List<DaySummary> hist, DaySummary today, string sym, int hour, int n)
    {
        var vals = SymDays(hist, sym, n).Where(sd => sd.Hours[hour].Cov >= 900).Select(sd => sd.Hours[hour].Med).ToList();
        if (vals.Count > 0) return Data.Median(vals);
        if (today != null && today.Syms.TryGetValue(sym, out var t))
            return t.Hours[hour].Cov >= 300 ? t.Hours[hour].Med : t.Med;
        return null;
    }

    /// <summary>Summarizes the past days of every terminal in the background; re-checks every minute.</summary>
    public static void RunIndexer(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var jobs = new List<(Source, string)>();
                string today = Data.Today;
                foreach (var s in Data.ScanSources())
                {
                    int n = 0;
                    for (int i = s.Days.Count - 1; i >= 0 && n < 30; i--)
                        if (string.CompareOrdinal(s.Days[i], today) < 0) { jobs.Add((s, s.Days[i])); n++; }
                }
                IndexTotal = jobs.Count; IndexDone = 0;
                int before = computed;
                foreach (var (s, d) in jobs)
                {
                    if (stop.IsCancellationRequested) return;
                    For(s, d);
                    IndexDone++;
                }
                // reading past days leaves large freed buffers; hand the memory back
                if (computed != before)
                {
                    System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect();
                }
            }
            catch (Exception e) { Log.Write("indexer: " + e.Message); }
            stop.WaitHandle.WaitOne(TimeSpan.FromMinutes(1));
        }
    }
}
