// HTTP API used by the dashboard page. Spread values are broker points; every
// value carries the broker's pipPoints (pp) and point size (pt) so the page can
// show pips (FX) or price (everything else) and compare brokers correctly even
// when they quote an instrument with different decimals.
package main

import (
	"encoding/json"
	"io"
	"math"
	"net/http"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"time"
)

func qList(r *http.Request, key string) []string {
	out := []string{}
	for _, p := range strings.Split(r.URL.Query().Get(key), ",") {
		if p = strings.TrimSpace(p); p != "" {
			out = append(out, p)
		}
	}
	return out
}

func qInt(r *http.Request, key string, def int) int {
	if v, err := strconv.Atoi(r.URL.Query().Get(key)); err == nil {
		return v
	}
	return def
}

func writeJSON(w http.ResponseWriter, v any) {
	w.Header().Set("Content-Type", "application/json")
	w.Header().Set("Cache-Control", "no-store")
	_ = json.NewEncoder(w).Encode(v)
}

func sourceByID(sources []Source, id string) *Source {
	for i := range sources {
		if sources[i].ID == id {
			return &sources[i]
		}
	}
	return nil
}

// pickSources returns the requested terminals, or all of them.
func pickSources(all []Source, ids []string) []*Source {
	out := []*Source{}
	for i := range all {
		if len(ids) == 0 {
			out = append(out, &all[i])
			continue
		}
		for _, id := range ids {
			if all[i].ID == id {
				out = append(out, &all[i])
			}
		}
	}
	return out
}

func pipPoints(src *Source, sym string) float64 {
	if si, ok := src.Symbols[sym]; ok && si.PipPoints > 0 {
		return float64(si.PipPoints)
	}
	return 10
}

func pointSize(src *Source, sym string) float64 {
	if si, ok := src.Symbols[sym]; ok && si.Point > 0 {
		return si.Point
	}
	return 0
}

// floorPts is the smallest "typical" spread used in ratios: half a pip for FX,
// one point otherwise - raw-spread accounts sit at 0 most of the day.
func floorPts(pp float64) float64 {
	if pp > 1 {
		return pp / 2
	}
	return 1
}

func histDays(r *http.Request) int { return min(max(qInt(r, "hist", 5), 1), 30) }

func latestDay(src *Source) string {
	if len(src.Days) == 0 {
		return ""
	}
	return src.Days[len(src.Days)-1]
}

// ---------------------------------------------------------------- state

type sourceOut struct {
	ID          string `json:"id"`
	Broker      string `json:"broker"`
	Account     string `json:"account"`
	Server      string `json:"server"`
	EAVersion   string `json:"eaVersion"`
	Mode        string `json:"mode"`
	Instruments int    `json:"instruments"`
	LastWrite   int64  `json:"lastWrite"`
	Alive       int64  `json:"alive"`
	HasAlive    bool   `json:"hasAlive"`
	Recording   bool   `json:"recording"` // data or a heartbeat in the last 2 minutes
	LastDay     string `json:"lastDay"`
}

func apiState(w http.ResponseWriter, r *http.Request) {
	now := time.Now().Unix()
	srcs := []sourceOut{}
	daySet := map[string]bool{}
	for _, s := range scanSources() {
		for _, d := range s.Days {
			daySet[d] = true
		}
		seen := max(s.LastWrite, s.Alive)
		srcs = append(srcs, sourceOut{ID: s.ID, Broker: s.Broker, Account: s.Account, Server: s.Server,
			EAVersion: s.EAVersion, Mode: s.Mode, Instruments: len(s.Symbols), LastWrite: s.LastWrite,
			Alive: s.Alive, HasAlive: s.HasAlive, Recording: seen > 0 && now-seen < 120, LastDay: latestDay(&s)})
	}
	days := []string{}
	for d := range daySet {
		days = append(days, d)
	}
	sort.Strings(days)
	indexState.Lock()
	idx := map[string]int{"done": indexState.done, "total": indexState.total}
	indexState.Unlock()
	writeJSON(w, map[string]any{"version": appVersion, "now": now, "today": todayGMT(),
		"dataDir": dataDir(), "sources": srcs, "days": days, "index": idx})
}

type instrOut struct {
	Desc    string   `json:"desc"`
	Cat     string   `json:"cat"`
	Base    string   `json:"base"`
	Profit  string   `json:"profit"`
	Sources []string `json:"src"`
}

// apiInstruments lists every instrument of the chosen terminals (union).
func apiInstruments(w http.ResponseWriter, r *http.Request) {
	out := map[string]*instrOut{}
	for _, s := range pickSources(scanSources(), qList(r, "sources")) {
		for sym, si := range s.Symbols {
			it := out[sym]
			if it == nil {
				it = &instrOut{Desc: si.Description, Cat: si.Category, Base: si.Base, Profit: si.Profit}
				out[sym] = it
			}
			it.Sources = append(it.Sources, s.ID)
		}
	}
	writeJSON(w, out)
}

// ---------------------------------------------------------------- overview

type overviewRow struct {
	Sym     string      `json:"sym"`
	PP      float64     `json:"pp"`
	PT      float64     `json:"pt"`
	Now     float64     `json:"now"`
	NowAt   int64       `json:"nowAt"`
	Live    bool        `json:"live"`  // the latest value is still current
	Usual   float64     `json:"usual"` // usual spread this hour (history)
	HasUsl  bool        `json:"hasUsual"`
	Avg     float64     `json:"avg"`
	Max     float64     `json:"max"`
	MaxAt   int64       `json:"maxAt"`
	WideSec int64       `json:"wide"`
	Spark   [24]float64 `json:"spark"` // max per 30 min over the last 12 hours, -1 = no data
}

func dayOf(t int64) string { return time.Unix(t, 0).UTC().Format("20060102") }

func nextDay(d string) string { f, _ := dayBounds(d); return dayOf(f + 86400) }

// apiOverview: one row per instrument of one terminal - spread now, its
// usual spread for this hour, and the last 12 hours.
func apiOverview(w http.ResponseWriter, r *http.Request) {
	all := scanSources()
	src := sourceByID(all, r.URL.Query().Get("source"))
	if src == nil {
		writeJSON(w, map[string]any{"rows": []overviewRow{}})
		return
	}
	now := time.Now().Unix()
	day := todayGMT()
	if latestDay(src) < day { // not recording today: show the last recorded day
		day = latestDay(src)
	}
	var ds *DaySummary
	if day != "" {
		ds = summaryFor(src, day)
	}
	n := histDays(r)
	hist := history(src, n)
	hour := int(time.Now().UTC().Hour())

	// the 12 hours up to now, or up to the last data of a terminal that stopped
	ref := now
	if day != todayGMT() && src.LastWrite > 0 {
		ref = min(now, src.LastWrite)
	}
	daySums := map[string]*DaySummary{}
	sumOf := func(d string) *DaySummary {
		if s, ok := daySums[d]; ok {
			return s
		}
		daySums[d] = summaryFor(src, d)
		return daySums[d]
	}

	rows := []overviewRow{}
	for sym := range src.Symbols {
		row := overviewRow{Sym: sym, PP: pipPoints(src, sym), PT: pointSize(src, sym)}
		if ds != nil {
			if sd := ds.Syms[sym]; sd != nil {
				row.Now, row.NowAt, row.Live = sd.Last, sd.LastAt, sd.LastEnd > now
				row.Avg, row.Max, row.MaxAt, row.WideSec = sd.Avg, sd.Max, sd.MaxAt, sd.WideSec
			}
		}
		for k := range row.Spark {
			row.Spark[k] = -1
			t := ref - int64(len(row.Spark)-1-k)*1800
			from, _ := dayBounds(dayOf(t))
			if s := sumOf(dayOf(t)); s != nil {
				if sd := s.Syms[sym]; sd != nil {
					row.Spark[k] = sd.Spark[(t-from)/1800]
				}
			}
		}
		row.Usual, row.HasUsl = usualAt(hist, ds, sym, hour, n)
		rows = append(rows, row)
	}
	writeJSON(w, map[string]any{"now": now, "day": day, "histDays": n, "rows": rows})
}

// ---------------------------------------------------------------- instrument

type hourOut struct {
	M float64 `json:"m"` // median of the days' hourly medians
	P float64 `json:"p"` // median of the days' hourly P90
	N int     `json:"n"` // days with data in that hour
}

type reactOut struct {
	Reaction
	Source string  `json:"source"`
	Sym    string  `json:"sym"`
	PP     float64 `json:"pp"`
	PT     float64 `json:"pt"`
}

type instrSource struct {
	Source string         `json:"source"`
	PP     float64        `json:"pp"`
	PT     float64        `json:"pt"`
	Now    float64        `json:"now"`
	NowAt  int64          `json:"nowAt"`
	Live   bool           `json:"live"`
	Usual  float64        `json:"usual"`
	Day    *SymDay        `json:"day"`  // the viewed day (without hours/spark/reactions)
	Hist   map[string]any `json:"hist"` // avg / med / p95 over the history days
	Hours  [24]hourOut    `json:"hours"`
	T      []int64        `json:"t"` // chart: peak per 2 minutes on the viewed day
	V      []float64      `json:"v"` //        -1 = no data
	React  []reactOut     `json:"react"`
}

// chartSeries is the peak spread per bw seconds over [a, b), read from the
// day files the window spans.
func chartSeries(src *Source, sym string, a, b, now, bw int64) ([]int64, []float64) {
	n := (b - a + bw - 1) / bw
	peak := make([]float64, n)
	for i := range peak {
		peak[i] = -1
	}
	for d := dayOf(a); d <= dayOf(b-1); d = nextDay(d) {
		rows := loadSpreadRows(filepath.Join(dataDir(), src.ID, "spreads_"+d+".csv"), src.StepCap)[sym]
		for _, x := range segments(rows, a, b, now) {
			for k := (x.s - a) / bw; k <= (x.e-1-a)/bw && k < n; k++ {
				if x.v > peak[k] {
					peak[k] = x.v
				}
			}
		}
	}
	ts, vs := []int64{}, []float64{}
	first, last := int64(-1), int64(-1)
	for k, v := range peak {
		if v >= 0 {
			if first < 0 {
				first = int64(k)
			}
			last = int64(k)
		}
	}
	for k := first; k >= 0 && k <= last; k++ {
		ts = append(ts, a+k*bw)
		vs = append(vs, peak[k])
	}
	return ts, vs
}

// apiInstrument: one instrument at every terminal. day=YYYYMMDD shows that
// GMT day; no day shows the last 24 hours (up to the last data if no
// terminal is recording).
func apiInstrument(w http.ResponseWriter, r *http.Request) {
	sym := r.URL.Query().Get("sym")
	day := r.URL.Query().Get("day")
	now := time.Now().Unix()
	nh := histDays(r)
	hour := int(time.Now().UTC().Hour())
	srcs := []*Source{}
	for _, s := range pickSources(scanSources(), qList(r, "sources")) {
		if _, ok := s.Symbols[sym]; ok {
			srcs = append(srcs, s)
		}
	}

	// the chart window
	var a, b int64
	if day != "" {
		a, b = dayBounds(day)
	} else {
		ref := int64(0)
		for _, s := range srcs {
			ref = max(ref, s.LastWrite)
		}
		if ref == 0 || now-ref < 15*60 {
			ref = now
		}
		ref = min(ref, now)
		a, b = ref-86400, ref
	}

	out := []instrSource{}
	evSeen := map[string]bool{}
	events := []Event{}
	for _, src := range srcs {
		si := src.Symbols[sym]
		pp, pt := pipPoints(src, sym), pointSize(src, sym)
		is := instrSource{Source: src.ID, PP: pp, PT: pt, React: []reactOut{}}
		hist := history(src, nh)
		var today *DaySummary
		if d := latestDay(src); d != "" {
			today = summaryFor(src, d)
		}
		if today != nil {
			if sd := today.Syms[sym]; sd != nil {
				is.Now, is.NowAt, is.Live = sd.Last, sd.LastAt, sd.LastEnd > now
			}
		}
		is.Usual, _ = usualAt(hist, today, sym, hour, nh)

		// day figures: the viewed day, or the latest day for the 24-hour view
		statDay := day
		if statDay == "" {
			statDay = latestDay(src)
		}
		if ds := summaryFor(src, statDay); ds != nil {
			if sd := ds.Syms[sym]; sd != nil {
				c := *sd
				c.React, c.Hours, c.Spark = nil, [24]HourStat{}, [48]float64{}
				is.Day = &c
			}
		}
		is.T, is.V = chartSeries(src, sym, a, b, now, 120)
		for d := dayOf(a); d <= dayOf(b-1); d = nextDay(d) {
			for _, ev := range loadEvents(filepath.Join(dataDir(), src.ID), d) {
				k := strconv.FormatInt(ev.T, 10) + ev.Currency + ev.Name
				if ev.T >= a && ev.T < b && affected(si, sym, ev.Currency) && !evSeen[k] {
					evSeen[k] = true
					events = append(events, ev)
				}
			}
		}

		// history: averages and hourly profile over the instrument's last nh
		// trading days; news reactions from every day kept
		var avgSum, covSum float64
		meds, p95s := []float64{}, []float64{}
		var hm, hp [24][]float64
		for _, sd := range symDays(hist, sym, nh) {
			avgSum += sd.Avg * float64(sd.Cov)
			covSum += float64(sd.Cov)
			meds = append(meds, sd.Med)
			p95s = append(p95s, sd.P95)
			for h, hs := range sd.Hours {
				if hs.Cov >= 900 {
					hm[h] = append(hm[h], hs.Med)
					hp[h] = append(hp[h], hs.P90)
				}
			}
		}
		if covSum > 0 {
			is.Hist = map[string]any{"avg": avgSum / covSum, "med": median(meds), "p95": median(p95s), "days": len(meds)}
		}
		for h := range is.Hours {
			is.Hours[h] = hourOut{M: median(hm[h]), P: median(hp[h]), N: len(hm[h])}
		}
		seen := map[string]bool{}
		days := hist
		if today != nil {
			days = append([]*DaySummary{today}, hist...)
		}
		for _, ds := range days {
			if sd := ds.Syms[sym]; sd != nil {
				for _, re := range sd.React {
					k := strconv.FormatInt(re.T, 10) + re.Name
					if !seen[k] {
						seen[k] = true
						is.React = append(is.React, reactOut{Reaction: re, Source: src.ID, Sym: sym, PP: pp, PT: pt})
					}
				}
			}
		}
		sort.Slice(is.React, func(i, j int) bool { return is.React[i].T > is.React[j].T })
		out = append(out, is)
	}
	sort.Slice(events, func(i, j int) bool { return events[i].T < events[j].T })
	writeJSON(w, map[string]any{"sym": sym, "day": day, "from": a, "to": b, "now": now, "sources": out, "events": events})
}

// ---------------------------------------------------------------- news

type expectOut struct {
	Basis  string  `json:"basis"`  // "same" (this event before) or "similar" (same currency & impact)
	N      int     `json:"n"`      // reactions measured
	Events int     `json:"events"` // past releases
	Settle float64 `json:"settle"` // median seconds to settle
	Ratio  float64 `json:"ratio"`  // median peak / baseline
}

type upcomingOut struct {
	Event
	Expect   *expectOut `json:"expect"`
	Affected []string   `json:"affected"` // watchlist instruments it affects
}

type pastOut struct {
	Event
	N        int        `json:"n"`        // instrument x broker reactions measured
	Settle   float64    `json:"settle"`   // median seconds to settle
	SettleHi float64    `json:"settleHi"` // 90th percentile
	Rows     []reactOut `json:"rows"`     // watchlist first, then by peak ratio
}

func ratioOf(re reactOut) float64 { return re.Peak / math.Max(re.Base, floorPts(re.PP)) }

func apiNews(w http.ResponseWriter, r *http.Request) {
	now := time.Now().Unix()
	minImp := qInt(r, "minImp", 2)
	fav := map[string]bool{}
	for _, s := range qList(r, "fav") {
		fav[s] = true
	}
	srcs := pickSources(scanSources(), qList(r, "sources"))
	nh := max(histDays(r), 20) // news expectations use a longer memory

	// every measured reaction, grouped by event
	type key struct {
		t    int64
		cur  string
		name string
	}
	byEvent := map[key][]reactOut{}
	ccy := map[string]bool{}
	for _, src := range srcs {
		for _, si := range src.Symbols {
			ccy[si.Base], ccy[si.Profit] = true, true
		}
		days := history(src, nh)
		if d := latestDay(src); d >= todayGMT() {
			if ds := summaryFor(src, d); ds != nil {
				days = append([]*DaySummary{ds}, days...)
			}
		}
		for _, ds := range days {
			for sym, sd := range ds.Syms {
				for _, re := range sd.React {
					if re.Imp < minImp {
						continue
					}
					k := key{re.T, re.Cur, re.Name}
					byEvent[k] = append(byEvent[k], reactOut{Reaction: re, Source: src.ID, Sym: sym,
						PP: pipPoints(src, sym), PT: pointSize(src, sym)})
				}
			}
		}
	}

	summarizeRows := func(rows []reactOut) (settle, hi float64, n int) {
		st := []float64{}
		for _, re := range rows {
			if fav[re.Sym] || len(fav) == 0 {
				if re.Settle >= 0 {
					st = append(st, float64(re.Settle))
				}
			}
		}
		if len(st) == 0 {
			for _, re := range rows {
				if re.Settle >= 0 {
					st = append(st, float64(re.Settle))
				}
			}
		}
		sort.Float64s(st)
		if len(st) > 0 {
			hi = st[int(float64(len(st)-1)*0.9)]
		}
		return median(st), hi, len(rows)
	}

	// past events, newest first
	past := []pastOut{}
	for k, rows := range byEvent {
		sort.Slice(rows, func(i, j int) bool {
			if fav[rows[i].Sym] != fav[rows[j].Sym] {
				return fav[rows[i].Sym]
			}
			return ratioOf(rows[i]) > ratioOf(rows[j])
		})
		p := pastOut{Event: Event{T: k.t, Currency: k.cur, Name: k.name, Importance: rows[0].Imp}}
		p.Settle, p.SettleHi, p.N = summarizeRows(rows)
		p.Rows = rows[:min(len(rows), 60)]
		past = append(past, p)
	}
	sort.Slice(past, func(i, j int) bool { return past[i].T > past[j].T })

	// upcoming events in the next 48 hours, from every terminal's calendar files
	upcoming := []upcomingOut{}
	seen := map[string]bool{}
	for d := 0; d <= 2; d++ {
		day := time.Now().UTC().AddDate(0, 0, d).Format("20060102")
		for _, src := range srcs {
			for _, ev := range loadEvents(filepath.Join(dataDir(), src.ID), day) {
				k := strconv.FormatInt(ev.T, 10) + ev.Currency + ev.Name
				if ev.T <= now || ev.T > now+48*3600 || ev.Importance < minImp || seen[k] || !ccy[ev.Currency] {
					continue
				}
				seen[k] = true
				up := upcomingOut{Event: ev, Affected: []string{}}
				for s := range fav {
					for _, src2 := range srcs {
						if si, ok := src2.Symbols[s]; ok && affected(si, s, ev.Currency) {
							up.Affected = append(up.Affected, s)
							break
						}
					}
				}
				sort.Strings(up.Affected)
				// expectation: earlier releases of the same event, else the
				// same currency and impact
				for _, basis := range []string{"same", "similar"} {
					var rows []reactOut
					events := 0
					for k2, rs := range byEvent {
						if (basis == "same" && k2.name == ev.Name && k2.cur == ev.Currency) ||
							(basis == "similar" && k2.cur == ev.Currency && rs[0].Imp == ev.Importance) {
							rows = append(rows, rs...)
							events++
						}
					}
					if len(rows) == 0 {
						continue
					}
					settle, _, n := summarizeRows(rows)
					ratios := []float64{}
					for _, re := range rows {
						if fav[re.Sym] || len(fav) == 0 {
							ratios = append(ratios, ratioOf(re))
						}
					}
					up.Expect = &expectOut{Basis: basis, N: n, Events: events, Settle: settle, Ratio: median(ratios)}
					break
				}
				upcoming = append(upcoming, up)
			}
		}
	}
	sort.Slice(upcoming, func(i, j int) bool { return upcoming[i].T < upcoming[j].T })
	writeJSON(w, map[string]any{"now": now, "upcoming": upcoming, "past": past})
}

// ---------------------------------------------------------------- compare

type cmpCell struct {
	PP    float64 `json:"pp"`
	PT    float64 `json:"pt"`
	Now   float64 `json:"now"`
	Live  bool    `json:"live"`
	Today *SymDay `json:"today"`
	Avg   float64 `json:"avg"` // over the history days (time-weighted)
	Med   float64 `json:"med"`
	P95   float64 `json:"p95"`
	Days  int     `json:"days"`
}

func apiCompare(w http.ResponseWriter, r *http.Request) {
	now := time.Now().Unix()
	syms := qList(r, "syms")
	out := map[string]map[string]*cmpCell{} // sym -> source -> cell
	for _, src := range pickSources(scanSources(), qList(r, "sources")) {
		hist := history(src, histDays(r))
		var today *DaySummary
		if d := latestDay(src); d >= todayGMT() {
			today = summaryFor(src, d)
		}
		for _, sym := range syms {
			if _, ok := src.Symbols[sym]; !ok {
				continue
			}
			c := &cmpCell{PP: pipPoints(src, sym), PT: pointSize(src, sym)}
			if today != nil {
				if sd := today.Syms[sym]; sd != nil {
					t := *sd
					t.React, t.Hours, t.Spark = nil, [24]HourStat{}, [48]float64{}
					c.Today, c.Now, c.Live = &t, sd.Last, sd.LastEnd > now
				}
			}
			var avgSum, covSum float64
			meds, p95s := []float64{}, []float64{}
			for _, sd := range symDays(hist, sym, histDays(r)) {
				avgSum += sd.Avg * float64(sd.Cov)
				covSum += float64(sd.Cov)
				meds = append(meds, sd.Med)
				p95s = append(p95s, sd.P95)
			}
			if covSum > 0 {
				c.Avg, c.Med, c.P95, c.Days = avgSum/covSum, median(meds), median(p95s), len(meds)
			}
			if out[sym] == nil {
				out[sym] = map[string]*cmpCell{}
			}
			out[sym][src.ID] = c
		}
	}
	writeJSON(w, map[string]any{"now": now, "rows": out})
}

// ---------------------------------------------------------------- config / prefs

func apiConfig(w http.ResponseWriter, r *http.Request) {
	cfgMu.Lock()
	defer cfgMu.Unlock()
	if r.Method == "POST" {
		var in struct {
			DataDir string `json:"dataDir"`
		}
		if json.NewDecoder(r.Body).Decode(&in) == nil && strings.TrimSpace(in.DataDir) != "" {
			cfg.DataDir = normalizeDataDir(in.DataDir)
			saveConfig()
			resetCache()
			resetSummaries()
		}
	}
	writeJSON(w, map[string]any{"dataDir": cfg.DataDir})
}

// apiPrefs stores the page's settings and watchlist in config.json.
func apiPrefs(w http.ResponseWriter, r *http.Request) {
	cfgMu.Lock()
	defer cfgMu.Unlock()
	if r.Method == "POST" {
		b, err := io.ReadAll(io.LimitReader(r.Body, 256<<10))
		if err != nil || !json.Valid(b) {
			http.Error(w, "invalid prefs", http.StatusBadRequest)
			return
		}
		cfg.UI = json.RawMessage(b)
		saveConfig()
	}
	w.Header().Set("Content-Type", "application/json")
	w.Header().Set("Cache-Control", "no-store")
	if len(cfg.UI) == 0 {
		_, _ = w.Write([]byte("{}"))
		return
	}
	_, _ = w.Write(cfg.UI)
}
