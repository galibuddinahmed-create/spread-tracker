// What each screen asks the data for. Values are broker points; every value
// carries that broker's pip size (PP, points per pip) and point size (PT) so
// the UI can show pips (FX) or price (everything else) and compare terminals
// correctly even when they quote an instrument with different decimals.
namespace SpreadSentinel.Engine;

public sealed class OverviewRow
{
    public string Sym = "";
    public double PP, PT, Now, Usual, Avg, Max;
    public long NowAt, MaxAt, WideSec;
    public bool Live, HasUsual;
    public double[] Spark = new double[24];   // max per 30 min over the last 12 hours, -1 = none
}

public sealed class OverviewResult
{
    public string Day = "";
    public int HistDays;
    public List<OverviewRow> Rows = new();
}

public sealed class HourOut { public double M, P; public int N; }

public sealed class ReactRow
{
    public Reaction R;
    public string Source = "", Sym = "";
    public double PP, PT;
    public double Ratio => R.Peak / Math.Max(R.Base, Data.FloorPts(PP));
}

public sealed class InstrSource
{
    public string Source = "";
    public double PP, PT, Now, Usual;
    public long NowAt;
    public bool Live;
    public SymDay Day;                       // the viewed day, or today
    public double HistAvg, HistMed, HistP95;
    public int HistN;                        // trading days behind the Hist figures
    public HourOut[] Hours = new HourOut[24];
    public long[] T = [];                    // chart: peak per 2 minutes
    public double[] V = [];                  //        -1 = no data
    public List<ReactRow> React = new();
}

public sealed class InstrumentResult
{
    public string Sym = "", Day = "";
    public long From, To;
    public List<InstrSource> Sources = new();
    public List<CalEvent> Events = new();
}

public sealed class Expect { public string Basis = ""; public int N, Events; public double Settle, Ratio; }
public sealed class Upcoming { public CalEvent Ev; public Expect Expect; public List<string> Affected = new(); }
public sealed class Past { public CalEvent Ev; public int N; public double Settle, SettleHi; public List<ReactRow> Rows = new(); }
public sealed class NewsResult { public List<Upcoming> Upcoming = new(); public List<Past> Past = new(); }

public sealed class CmpCell
{
    public double PP, PT, Now, Avg, Med, P95;
    public bool Live;
    public SymDay Today;
    public int Days;
}

public static class Queries
{
    static int Hour => DateTime.UtcNow.Hour;

    // ------------------------------------------------------------- overview

    /// <summary>One row per instrument of one terminal: spread now, its usual spread for this hour, the last 12 hours.</summary>
    public static OverviewResult Overview(Source src, int n)
    {
        long now = Data.Now;
        string day = Data.Today;
        if (string.CompareOrdinal(src.LatestDay, day) < 0) day = src.LatestDay;   // not recording today
        var ds = Summaries.For(src, day);
        var hist = Summaries.History(src, n);
        long refT = day == Data.Today || src.LastWrite == 0 ? now : Math.Min(now, src.LastWrite);
        var daySums = new Dictionary<string, DaySummary>();
        DaySummary SumOf(string d) => daySums.TryGetValue(d, out var s) ? s : daySums[d] = Summaries.For(src, d);

        var res = new OverviewResult { Day = day, HistDays = n };
        foreach (var sym in src.Symbols.Keys)
        {
            var row = new OverviewRow { Sym = sym, PP = src.Pip(sym), PT = src.Pt(sym) };
            if (ds != null && ds.Syms.TryGetValue(sym, out var sd))
            {
                row.Now = sd.Last; row.NowAt = sd.LastAt; row.Live = sd.LastEnd > now;
                row.Avg = sd.Avg; row.Max = sd.Max; row.MaxAt = sd.MaxAt; row.WideSec = sd.WideSec;
            }
            for (int k = 0; k < 24; k++)
            {
                row.Spark[k] = -1;
                long t = refT - (23 - k) * 1800L;
                string d = Data.DayOf(t);
                if (SumOf(d) is { } s && s.Syms.TryGetValue(sym, out var x))
                    row.Spark[k] = x.Spark[(t - Data.DayBounds(d).From) / 1800];
            }
            var u = Summaries.UsualAt(hist, ds, sym, Hour, n);
            row.HasUsual = u.HasValue; row.Usual = u ?? 0;
            res.Rows.Add(row);
        }
        return res;
    }

    // ------------------------------------------------------------- instrument

    /// <summary>Peak spread per bw seconds over [a, b), read from the day files the window spans.</summary>
    static (long[], double[]) ChartSeries(Source src, string sym, long a, long b, long now, long bw)
    {
        long n = (b - a + bw - 1) / bw;
        var peak = new double[n];
        Array.Fill(peak, -1);
        for (string d = Data.DayOf(a); string.CompareOrdinal(d, Data.DayOf(b - 1)) <= 0; d = Data.NextDay(d))
        {
            var rows = Data.LoadRows(Data.SpreadPath(src.Id, d), src.StepCap);
            if (rows == null || !rows.TryGetValue(sym, out var r)) continue;
            foreach (var x in Data.Segments(r, a, b, now))
                for (long k = (x.S - a) / bw; k <= (x.E - 1 - a) / bw && k < n; k++)
                    if (x.V > peak[k]) peak[k] = x.V;
        }
        int first = Array.FindIndex(peak, v => v >= 0), last = Array.FindLastIndex(peak, v => v >= 0);
        if (first < 0) return ([], []);
        var ts = new long[last - first + 1];
        var vs = new double[last - first + 1];
        for (int k = first; k <= last; k++) { ts[k - first] = a + k * bw; vs[k - first] = peak[k]; }
        return (ts, vs);
    }

    /// <summary>One instrument at every terminal. day = a GMT day, or "" for the last 24 hours.</summary>
    public static InstrumentResult Instrument(List<Source> all, string sym, string day, int n)
    {
        long now = Data.Now;
        var srcs = all.Where(s => s.Symbols.ContainsKey(sym)).ToList();
        long a, b;
        if (day != "") (a, b) = Data.DayBounds(day);
        else
        {
            // last 24 hours - up to the last data if nothing is recording
            long refT = srcs.Count > 0 ? srcs.Max(s => s.LastWrite) : 0;
            if (refT == 0 || now - refT < 900) refT = now;
            refT = Math.Min(refT, now);
            (a, b) = (refT - 86400, refT);
        }
        var res = new InstrumentResult { Sym = sym, Day = day, From = a, To = b };
        var evSeen = new HashSet<string>();
        foreach (var src in srcs)
        {
            var si = src.Symbols[sym];
            var it = new InstrSource { Source = src.Id, PP = src.Pip(sym), PT = src.Pt(sym) };
            var hist = Summaries.History(src, n);
            var today = Summaries.For(src, src.LatestDay);
            if (today != null && today.Syms.TryGetValue(sym, out var tsd))
            {
                it.Now = tsd.Last; it.NowAt = tsd.LastAt; it.Live = tsd.LastEnd > now;
            }
            it.Usual = Summaries.UsualAt(hist, today, sym, Hour, n) ?? 0;
            var statDay = day != "" ? Summaries.For(src, day) : today;
            if (statDay != null && statDay.Syms.TryGetValue(sym, out var sd)) it.Day = sd;
            (it.T, it.V) = ChartSeries(src, sym, a, b, now, 120);
            for (string d = Data.DayOf(a); string.CompareOrdinal(d, Data.DayOf(b - 1)) <= 0; d = Data.NextDay(d))
                foreach (var ev in Data.LoadEvents(src.Id, d))
                    if (ev.T >= a && ev.T < b && Data.Affected(si, sym, ev.Currency) && evSeen.Add(ev.Key))
                        res.Events.Add(ev);

            // averages and hourly profile over the instrument's last n trading days
            double avgSum = 0, covSum = 0;
            var meds = new List<double>(); var p95s = new List<double>();
            var hm = new List<double>[24]; var hp = new List<double>[24];
            for (int h = 0; h < 24; h++) { hm[h] = new(); hp[h] = new(); }
            foreach (var x in Summaries.SymDays(hist, sym, n))
            {
                avgSum += x.Avg * x.Cov; covSum += x.Cov;
                meds.Add(x.Med); p95s.Add(x.P95);
                for (int h = 0; h < 24; h++)
                    if (x.Hours[h].Cov >= 900) { hm[h].Add(x.Hours[h].Med); hp[h].Add(x.Hours[h].P90); }
            }
            if (covSum > 0) { it.HistAvg = avgSum / covSum; it.HistMed = Data.Median(meds); it.HistP95 = Data.Median(p95s); it.HistN = meds.Count; }
            for (int h = 0; h < 24; h++) it.Hours[h] = new HourOut { M = Data.Median(hm[h]), P = Data.Median(hp[h]), N = hm[h].Count };

            // news reactions from every day kept
            var seen = new HashSet<string>();
            var days = new List<DaySummary>();
            if (today != null) days.Add(today);
            days.AddRange(hist);
            foreach (var ds in days)
                if (ds.Syms.TryGetValue(sym, out var x))
                    foreach (var re in x.React)
                        if (seen.Add(re.T + re.Name))
                            it.React.Add(new ReactRow { R = re, Source = src.Id, Sym = sym, PP = it.PP, PT = it.PT });
            it.React.Sort((p, q) => q.R.T.CompareTo(p.R.T));
            res.Sources.Add(it);
        }
        res.Events.Sort((p, q) => p.T.CompareTo(q.T));
        return res;
    }

    // ------------------------------------------------------------- news

    public static NewsResult News(List<Source> srcs, int n, int minImp, HashSet<string> fav)
    {
        long now = Data.Now;
        int nh = Math.Max(n, 20);   // expectations use a longer memory
        var byEvent = new Dictionary<string, (CalEvent Ev, List<ReactRow> Rows)>();
        var ccy = new HashSet<string>();
        foreach (var src in srcs)
        {
            foreach (var si in src.Symbols.Values) { ccy.Add(si.Base); ccy.Add(si.Profit); }
            var days = Summaries.History(src, nh);
            if (string.CompareOrdinal(src.LatestDay, Data.Today) >= 0 && Summaries.For(src, src.LatestDay) is { } td) days.Insert(0, td);
            foreach (var ds in days)
                foreach (var (sym, sd) in ds.Syms)
                    foreach (var re in sd.React)
                    {
                        if (re.Imp < minImp) continue;
                        string k = re.T + "|" + re.Cur + "|" + re.Name;
                        if (!byEvent.TryGetValue(k, out var g))
                            byEvent[k] = g = (new CalEvent { T = re.T, Currency = re.Cur, Name = re.Name, Importance = re.Imp }, new List<ReactRow>());
                        g.Rows.Add(new ReactRow { R = re, Source = src.Id, Sym = sym, PP = src.Pip(sym), PT = src.Pt(sym) });
                    }
        }

        (double settle, double hi) SettleOf(List<ReactRow> rows)
        {
            var st = rows.Where(r => fav.Count == 0 || fav.Contains(r.Sym)).Where(r => r.R.Settle >= 0).Select(r => (double)r.R.Settle).ToList();
            if (st.Count == 0) st = rows.Where(r => r.R.Settle >= 0).Select(r => (double)r.R.Settle).ToList();
            st.Sort();
            return (Data.Median(st), st.Count > 0 ? st[(int)((st.Count - 1) * 0.9)] : 0);
        }

        var res = new NewsResult();
        foreach (var (ev, rows) in byEvent.Values)
        {
            rows.Sort((p, q) => fav.Contains(p.Sym) != fav.Contains(q.Sym) ? (fav.Contains(p.Sym) ? -1 : 1) : q.Ratio.CompareTo(p.Ratio));
            var (settle, hi) = SettleOf(rows);
            res.Past.Add(new Past { Ev = ev, N = rows.Count, Settle = settle, SettleHi = hi, Rows = rows.Take(60).ToList() });
        }
        res.Past.Sort((p, q) => q.Ev.T.CompareTo(p.Ev.T));

        // upcoming releases in the next 48 hours, from every terminal's calendar files
        var seen = new HashSet<string>();
        for (int d = 0; d <= 2; d++)
        {
            string day = DateTime.UtcNow.AddDays(d).ToString("yyyyMMdd");
            foreach (var src in srcs)
                foreach (var ev in Data.LoadEvents(src.Id, day))
                {
                    if (ev.T <= now || ev.T > now + 48 * 3600 || ev.Importance < minImp || !ccy.Contains(ev.Currency) || !seen.Add(ev.Key)) continue;
                    var up = new Upcoming { Ev = ev };
                    foreach (var s in fav)
                        if (srcs.Any(x => x.Symbols.TryGetValue(s, out var si) && Data.Affected(si, s, ev.Currency))) up.Affected.Add(s);
                    up.Affected.Sort(StringComparer.Ordinal);
                    // expectation: earlier releases of the same event, else the same currency and impact
                    foreach (var basis in new[] { "same", "similar" })
                    {
                        var groups = byEvent.Values.Where(g => basis == "same"
                            ? g.Ev.Name == ev.Name && g.Ev.Currency == ev.Currency
                            : g.Ev.Currency == ev.Currency && g.Ev.Importance == ev.Importance).ToList();
                        if (groups.Count == 0) continue;
                        var rows = groups.SelectMany(g => g.Rows).ToList();
                        var ratios = rows.Where(r => fav.Count == 0 || fav.Contains(r.Sym)).Select(r => r.Ratio).ToList();
                        if (ratios.Count == 0) ratios = rows.Select(r => r.Ratio).ToList();
                        up.Expect = new Expect { Basis = basis, N = rows.Count, Events = groups.Count, Settle = SettleOf(rows).settle, Ratio = Data.Median(ratios) };
                        break;
                    }
                    res.Upcoming.Add(up);
                }
        }
        res.Upcoming.Sort((p, q) => p.Ev.T.CompareTo(q.Ev.T));
        return res;
    }

    // ------------------------------------------------------------- compare

    /// <summary>instrument -> terminal -> cost figures (today and over the last n trading days).</summary>
    public static Dictionary<string, Dictionary<string, CmpCell>> Compare(List<Source> srcs, IEnumerable<string> syms, int n)
    {
        long now = Data.Now;
        var res = new Dictionary<string, Dictionary<string, CmpCell>>();
        var symList = syms.ToList();
        foreach (var src in srcs)
        {
            var hist = Summaries.History(src, n);
            var today = string.CompareOrdinal(src.LatestDay, Data.Today) >= 0 ? Summaries.For(src, src.LatestDay) : null;
            foreach (var sym in symList)
            {
                if (!src.Symbols.ContainsKey(sym)) continue;
                var c = new CmpCell { PP = src.Pip(sym), PT = src.Pt(sym) };
                if (today != null && today.Syms.TryGetValue(sym, out var sd)) { c.Today = sd; c.Now = sd.Last; c.Live = sd.LastEnd > now; }
                double avgSum = 0, covSum = 0;
                var meds = new List<double>(); var p95s = new List<double>();
                foreach (var x in Summaries.SymDays(hist, sym, n)) { avgSum += x.Avg * x.Cov; covSum += x.Cov; meds.Add(x.Med); p95s.Add(x.P95); }
                if (covSum > 0) { c.Avg = avgSum / covSum; c.Med = Data.Median(meds); c.P95 = Data.Median(p95s); c.Days = meds.Count; }
                if (!res.TryGetValue(sym, out var row)) res[sym] = row = new Dictionary<string, CmpCell>();
                row[src.Id] = c;
            }
        }
        return res;
    }
}
