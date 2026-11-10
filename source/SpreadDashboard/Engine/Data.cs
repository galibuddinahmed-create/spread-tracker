// Reading SpreadSentinel files: terminal folders, symbol metadata, calendar
// events, and spread rows as step segments.
//
// A spread row means "from this second the spread was N points" and lasts
// until the instrument's next row, but never longer than the terminal's step
// cap (EA v1.30+ writes on change plus a heartbeat every 5 minutes and
// declares step_cap=420 in info.csv; older per-second files use 60 s). Rows are
// kept merged: consecutive rows with the same value form one segment [T, E).
using System.IO;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace SpreadSentinel.Engine;

public sealed class SymbolInfo
{
    public string Core = "", Resolved = "", Category = "", Base = "", Profit = "", Description = "";
    public int Digits, PipPoints = 1;
    public double Point;
}

public sealed class Source
{
    public string Id = "", Broker = "", Account = "", Server = "", EAVersion = "", Mode = "";
    public long StepCap = Data.DefaultStepCap, LastWrite, Alive;
    public bool HasAlive;
    public Dictionary<string, SymbolInfo> Symbols = new();
    public List<string> Days = new();

    public string LatestDay => Days.Count > 0 ? Days[^1] : "";
    public long LastSeen => Math.Max(LastWrite, Alive);
    public bool Recording(long now) => LastSeen > 0 && now - LastSeen < 120;
    public double Pip(string sym) => Symbols.TryGetValue(sym, out var s) && s.PipPoints > 0 ? s.PipPoints : 10;
    public double Pt(string sym) => Symbols.TryGetValue(sym, out var s) ? s.Point : 0;
}

public struct Row
{
    public uint T, E;   // segment [T, E) in unix seconds
    public int Sp;      // spread in points
}

public sealed class CalEvent
{
    public long T;
    public string Currency = "", Name = "";
    public int Importance;
    public string Key => T + "|" + Currency + "|" + Name;
}

public readonly record struct Seg(long S, long E, double V);

public static class Data
{
    public const long DefaultStepCap = 60;
    public static volatile string Dir = "";

    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public static string Today => DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    public static string DayOf(long t) => DateTimeOffset.FromUnixTimeSeconds(t).UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    public static (long From, long To) DayBounds(string day)
    {
        if (!DateTime.TryParseExact(day, "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d))
            return (0, 0);
        long f = new DateTimeOffset(d, TimeSpan.Zero).ToUnixTimeSeconds();
        return (f, f + 86400);
    }

    public static string NextDay(string d) => DayOf(DayBounds(d).From + 86400);

    static long UnixMTime(string path) =>
        new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero).ToUnixTimeSeconds();

    // the EA keeps its files open, so always open with full sharing
    static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    static List<string> ReadLines(string path)
    {
        try
        {
            using var sr = new StreamReader(OpenShared(path), Encoding.Latin1);
            var list = new List<string>();
            string l;
            while ((l = sr.ReadLine()) != null)
                if (l.Trim().Length > 0) list.Add(l);
            return list;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------- scanning

    public static List<Source> ScanSources()
    {
        var result = new List<Source>();
        string root = Dir;
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return result;
        foreach (var dir in Directory.GetDirectories(root).OrderBy(x => x, StringComparer.Ordinal))
        {
            var src = new Source { Id = Path.GetFileName(dir) };
            var info = ReadLines(Path.Combine(dir, "info.csv"));
            if (info != null)
                foreach (var ln in info.Skip(1))
                {
                    var p = ln.Split(',', 2);
                    if (p.Length != 2) continue;
                    switch (p[0])
                    {
                        case "broker": src.Broker = p[1]; break;
                        case "account": src.Account = p[1]; break;
                        case "server": src.Server = p[1]; break;
                        case "ea_version": src.EAVersion = p[1]; break;
                        case "mode": src.Mode = p[1]; break;
                        case "step_cap": if (long.TryParse(p[1], out var v) && v > 0) src.StepCap = v; break;
                    }
                }
            // symbols.csv: core,resolved,digits,point,pip_points[,category,base,profit,description]
            var syms = ReadLines(Path.Combine(dir, "symbols.csv"));
            if (syms != null)
                foreach (var ln in syms.Skip(1))
                {
                    var p = ln.Split(',');
                    if (p.Length < 5) continue;
                    var si = new SymbolInfo
                    {
                        Core = p[0], Resolved = p[1],
                        Digits = int.TryParse(p[2], out var d) ? d : 0,
                        Point = double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var pt) ? pt : 0,
                        PipPoints = int.TryParse(p[4], out var pp) && pp > 0 ? pp : 1,
                    };
                    if (p.Length >= 9)
                    {
                        si.Category = p[5]; si.Base = p[6]; si.Profit = p[7];
                        si.Description = string.Join(",", p.Skip(8));
                    }
                    else si.Category = GuessCategory(p[0]);
                    src.Symbols[p[0]] = si;
                }
            foreach (var f in Directory.GetFiles(dir, "spreads_*.csv"))
            {
                var n = Path.GetFileName(f);
                if (n.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) && n.Length == 20)
                    src.Days.Add(n.Substring(8, 8));
            }
            src.Days.Sort(StringComparer.Ordinal);
            // the file's own timestamp, not the directory listing: Windows only
            // refreshes a listing when the EA closes the file
            if (src.Days.Count > 0)
                src.LastWrite = UnixMTime(Path.Combine(dir, "spreads_" + src.Days[^1] + ".csv"));
            var alive = Path.Combine(dir, "alive.txt");   // EA v1.31+ heartbeat
            if (File.Exists(alive)) { src.HasAlive = true; src.Alive = UnixMTime(alive); }
            if (src.Days.Count > 0 || src.Symbols.Count > 0) result.Add(src);
        }
        return result;
    }

    static string GuessCategory(string core)
    {
        if (core.StartsWith("XAU") || core.StartsWith("XAG")) return "Metals";
        if (core.Length == 6 && core.ToUpperInvariant() == core) return "Forex";
        return "Other";
    }

    public static List<CalEvent> LoadEvents(string srcId, string day)
    {
        var list = new List<CalEvent>();
        var lines = ReadLines(Path.Combine(Dir, srcId, "events_" + day + ".csv"));
        if (lines == null) return list;
        foreach (var ln in lines)
        {
            if (ln.StartsWith("epoch")) continue;
            var p = ln.Split(',', 4);
            if (p.Length != 4 || !long.TryParse(p[0], out var t)) continue;
            list.Add(new CalEvent { T = t, Currency = p[1], Importance = int.TryParse(p[2], out var i) ? i : 0, Name = p[3] });
        }
        return list;
    }

    // ------------------------------------------------------------- spread rows

    sealed class FileCache
    {
        public long Offset, StepCap;
        public Dictionary<string, List<Row>> Rows = new();
        public DateTime LastUsed;
    }

    // The app stays open for days and a day of a whole broker can be large, so
    // only a few files are kept parsed in memory.
    const int MaxCachedFiles = 4;
    static readonly Dictionary<string, FileCache> cache = new();
    static readonly object cacheLock = new();
    static readonly Dictionary<string, string> symNames = new();

    public static void ResetCache() { lock (cacheLock) cache.Clear(); }
    public static void DropFile(string path) { lock (cacheLock) cache.Remove(path); }

    public static string SpreadPath(string srcId, string day) => Path.Combine(Dir, srcId, "spreads_" + day + ".csv");

    /// <summary>Merged segments per instrument of a spreads file; only what was appended since the last call is read.</summary>
    public static Dictionary<string, List<Row>> LoadRows(string path, long stepCap)
    {
        lock (cacheLock)
        {
            FileStream fs;
            try { fs = OpenShared(path); } catch { return null; }
            using (fs)
            {
                long size = fs.Length;
                cache.TryGetValue(path, out var fc);
                if (fc != null && (size < fc.Offset || fc.StepCap != stepCap || !NewlineAt(fs, fc.Offset - 1)))
                    fc = null;   // rewritten (the EA rebuilds today's file on restart)
                if (fc == null)
                {
                    fc = new FileCache { StepCap = stepCap };
                    cache[path] = fc;
                    Evict();
                }
                fc.LastUsed = DateTime.UtcNow;
                if (size <= fc.Offset) return fc.Rows;

                // read in 4 MB chunks and fold each into the segments right away,
                // so a large day file never sits in memory as one block
                fs.Seek(fc.Offset, SeekOrigin.Begin);
                var buf = new byte[(int)Math.Min(4 << 20, size - fc.Offset)];
                var lookup = symNames.GetAlternateLookup<ReadOnlySpan<char>>();
                Span<char> chars = stackalloc char[64];
                var added = new Dictionary<string, List<Row>>();
                long pos = fc.Offset;
                int carry = 0;
                while (pos < size)
                {
                    int want = (int)Math.Min(buf.Length - carry, size - pos), n = 0, r;
                    while (n < want && (r = fs.Read(buf, carry + n, want - n)) > 0) n += r;
                    if (n == 0) break;
                    pos += n;
                    int len = carry + n, last = Array.LastIndexOf(buf, (byte)'\n', len - 1);   // only complete lines
                    if (last < 0) break;
                    for (int i = 0; i <= last;)
                    {
                        int j = Array.IndexOf(buf, (byte)'\n', i, last - i + 1);
                        ParseLine(buf.AsSpan(i, j - i), stepCap, added, lookup, chars);
                        i = j + 1;
                    }
                    fc.Offset += last + 1;
                    foreach (var kv in added)
                        fc.Rows[kv.Key] = Merge(fc.Rows.TryGetValue(kv.Key, out var have) ? have : null, kv.Value);
                    added.Clear();
                    carry = len - (last + 1);
                    Buffer.BlockCopy(buf, last + 1, buf, 0, carry);
                }
                return fc.Rows;
            }
        }
    }

    static void ParseLine(ReadOnlySpan<byte> line, long stepCap, Dictionary<string, List<Row>> added,
                          Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> lookup, Span<char> chars)
    {
        if (line.Length > 0 && line[^1] == (byte)'\r') line = line[..^1];
        int c1 = line.IndexOf((byte)','); if (c1 <= 0) return;
        int c2 = line[(c1 + 1)..].IndexOf((byte)','); if (c2 <= 0) return;
        c2 += c1 + 1;
        if (!TryLong(line[..c1], out long t) || t <= 0) return;
        if (!TryLong(line[(c2 + 1)..], out long sp)) return;
        var symBytes = line[(c1 + 1)..c2];
        if (symBytes.Length > chars.Length) return;
        int len = Encoding.ASCII.GetChars(symBytes, chars);
        if (!lookup.TryGetValue(chars[..len], out var sym))
        {
            sym = new string(chars[..len]);
            symNames[sym] = sym;
        }
        if (!added.TryGetValue(sym, out var list)) added[sym] = list = new List<Row>();
        list.Add(new Row { T = (uint)t, E = (uint)(t + stepCap), Sp = (int)sp });
    }

    static bool TryLong(ReadOnlySpan<byte> s, out long v)
    {
        v = 0;
        bool neg = false;
        int i = 0;
        if (s.Length > 0 && s[0] == (byte)'-') { neg = true; i = 1; }
        if (i >= s.Length) return false;
        for (; i < s.Length; i++)
        {
            int d = s[i] - '0';
            if (d < 0 || d > 9) return false;
            v = v * 10 + d;
        }
        if (neg) v = -v;
        return true;
    }

    static bool NewlineAt(FileStream fs, long off)
    {
        if (off < 0) return true;
        fs.Seek(off, SeekOrigin.Begin);
        return fs.ReadByte() == '\n';
    }

    static void Evict()
    {
        while (cache.Count > MaxCachedFiles)
        {
            var oldest = cache.MinBy(kv => kv.Value.LastUsed).Key;
            cache.Remove(oldest);
        }
    }

    // Rows normally arrive in time order; the EA appends today's backfill after
    // live rows, so an out-of-order block triggers a full re-sort.
    static List<Row> Merge(List<Row> have, List<Row> add)
    {
        add.Sort((a, b) => a.T.CompareTo(b.T));
        have ??= new List<Row>();
        if (have.Count > 0 && add.Count > 0 && add[0].T < have[^1].T)
        {
            var all = new List<Row>(have.Count + add.Count);
            all.AddRange(have);
            all.AddRange(add);
            all.Sort((a, b) => a.T.CompareTo(b.T));
            have = new List<Row>(all.Count);
            add = all;
        }
        foreach (var r in add) AppendSeg(have, r);
        return have;
    }

    // a value change cuts the previous segment at r.T; the same value continuing extends it
    static void AppendSeg(List<Row> dst, Row r)
    {
        if (dst.Count > 0)
        {
            var span = CollectionsMarshal.AsSpan(dst);
            ref var last = ref span[^1];
            if (r.T < last.E)
            {
                if (r.Sp == last.Sp)
                {
                    if (r.E > last.E) last.E = r.E;
                    return;
                }
                last.E = r.T;
            }
        }
        dst.Add(r);
    }

    // ------------------------------------------------------------- segments

    /// <summary>The rows clipped to [from, to) and to now (a row cannot vouch for the future).</summary>
    public static List<Seg> Segments(List<Row> rows, long from, long to, long now)
    {
        var res = new List<Seg>();
        if (rows == null || rows.Count == 0) return res;
        if (to > now) to = now;
        var span = CollectionsMarshal.AsSpan(rows);
        int lo = 0, hi = span.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (span[mid].E > from) hi = mid; else lo = mid + 1;
        }
        for (int i = lo; i < span.Length; i++)
        {
            long s = span[i].T, e = span[i].E;
            if (s >= to) break;
            if (s < from) s = from;
            if (e > to) e = to;
            if (e > s) res.Add(new Seg(s, e, span[i].Sp));
        }
        return res;
    }

    public static long Coverage(List<Seg> sg)
    {
        long d = 0;
        foreach (var x in sg) d += x.E - x.S;
        return d;
    }

    /// <summary>Time-weighted p-quantile (0..1).</summary>
    public static double WeightedPct(List<Seg> sg, double p)
    {
        if (sg.Count == 0) return 0;
        var c = sg.ToArray();
        Array.Sort(c, (a, b) => a.V.CompareTo(b.V));
        double target = p * Coverage(sg), acc = 0;
        foreach (var x in c)
        {
            acc += x.E - x.S;
            if (acc >= target) return x.V;
        }
        return c[^1].V;
    }

    public static double WeightedAvg(List<Seg> sg)
    {
        double sum = 0, d = 0;
        foreach (var x in sg) { double w = x.E - x.S; sum += x.V * w; d += w; }
        return d == 0 ? 0 : sum / d;
    }

    public static double Median(List<double> v)
    {
        if (v.Count == 0) return 0;
        var c = v.ToArray();
        Array.Sort(c);
        int n = c.Length;
        return n % 2 == 1 ? c[n / 2] : (c[n / 2 - 1] + c[n / 2]) / 2;
    }

    /// <summary>Instruments react to news in their base or profit currency (EURUSD, GER40: EUR; US30, XAUUSD: USD).</summary>
    public static bool Affected(SymbolInfo si, string sym, string cur)
    {
        if (si != null && (si.Base != "" || si.Profit != "")) return si.Base == cur || si.Profit == cur;
        return cur.Length == 3 && sym.Contains(cur, StringComparison.Ordinal);
    }

    /// <summary>Smallest "typical" spread in ratios: half a pip for FX, one point otherwise.</summary>
    public static double FloorPts(double pp) => pp > 1 ? pp / 2 : 1;
}
