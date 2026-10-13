// HTTP API used by the dashboard page. All spread values go out in broker
// points with each symbol's pipPoints and point size; the page converts to
// pips (FX) or price units (other instruments).
package main

import (
	"encoding/json"
	"fmt"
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
	v := strings.TrimSpace(r.URL.Query().Get(key))
	if v == "" {
		return nil
	}
	parts := strings.Split(v, ",")
	out := parts[:0]
	for _, p := range parts {
		if p = strings.TrimSpace(p); p != "" {
			out = append(out, p)
		}
	}
	return out
}

func qInt(r *http.Request, key string, def int64) int64 {
	if v, err := strconv.ParseInt(r.URL.Query().Get(key), 10, 64); err == nil {
		return v
	}
	return def
}

func qFloat(r *http.Request, key string, def float64) float64 {
	if v, err := strconv.ParseFloat(r.URL.Query().Get(key), 64); err == nil {
		return v
	}
	return def
}

func sourceByID(sources []Source, id string) *Source {
	for i := range sources {
		if sources[i].ID == id {
			return &sources[i]
		}
	}
	return nil
}

func pipPoints(src *Source, sym string) float64 {
	if si, ok := src.Symbols[sym]; ok && si.PipPoints > 0 {
		return float64(si.PipPoints)
	}
	return 10
}

// pointSize is the instrument's point in price units (0.00001 for EURUSD,
// 0.01 for BTCUSD); the page shows non-FX spreads as price = points x point.
func pointSize(src *Source, sym string) float64 {
	if si, ok := src.Symbols[sym]; ok && si.Point > 0 {
		return si.Point
	}
	return 0
}

func round2(v float64) float64 { return math.Round(v*100) / 100 }

func writeJSON(w http.ResponseWriter, v any) {
	w.Header().Set("Content-Type", "application/json")
	w.Header().Set("Cache-Control", "no-store")
	_ = json.NewEncoder(w).Encode(v)
}

// request is the common query: sources, symbols and a time window of one day.
type request struct {
	sources       []Source
	srcIDs, syms  []string
	day           string
	from, to, now int64
}

func parseRequest(r *http.Request) request {
	day := r.URL.Query().Get("date")
	dFrom, dTo := dayBounds(day)
	return request{
		sources: scanSources(),
		srcIDs:  qList(r, "sources"),
		syms:    qList(r, "symbols"),
		day:     day,
		from:    qInt(r, "from", dFrom),
		to:      qInt(r, "to", dTo),
		now:     time.Now().Unix(),
	}
}

// each calls fn for every selected source/symbol that has rows that day.
func (q request) each(fn func(src *Source, sym string, rows []Row)) {
	root := dataDir()
	for _, sid := range q.srcIDs {
		src := sourceByID(q.sources, sid)
		if src == nil {
			continue
		}
		all := loadSpreadRows(filepath.Join(root, sid, "spreads_"+q.day+".csv"), src.StepCap)
		for _, sym := range q.syms {
			if rows := all[sym]; len(rows) > 0 {
				fn(src, sym, rows)
			}
		}
	}
}

// ---------------------------------------------------------------- state / config

func apiState(w http.ResponseWriter, r *http.Request) {
	sources := scanSources()
	daySet := map[string]bool{}
	for _, s := range sources {
		for _, d := range s.Days {
			daySet[d] = true
		}
	}
	days := []string{}
	for d := range daySet {
		days = append(days, d)
	}
	sort.Strings(days)
	writeJSON(w, map[string]any{
		"dataDir": dataDir(), "sources": sources, "days": days,
		"version": appVersion, "now": time.Now().Unix(),
	})
}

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
		}
	}
	writeJSON(w, map[string]any{"dataDir": cfg.DataDir})
}

// apiPrefs stores the dashboard's selections (pairs, brokers, toggles) in
// config.json so they survive restarts.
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

// ---------------------------------------------------------------- chart series

type seriesOut struct {
	Source    string    `json:"source"`
	Symbol    string    `json:"symbol"`
	PipPoints float64   `json:"pipPoints"`
	Point     float64   `json:"point"`
	T         []int64   `json:"t"`
	Max       []float64 `json:"max"` // peak spread per bucket, points; -1 = no data (gap)
}

const maxSeries = 60

func apiSeries(w http.ResponseWriter, r *http.Request) {
	q := parseRequest(r)
	buckets := qInt(r, "buckets", 1400)
	if buckets < 50 {
		buckets = 50
	}
	span := q.to - q.from
	if span <= 0 {
		span = 1
	}
	bw := float64(span) / float64(buckets)
	if bw < 1 {
		bw = 1
	}
	nb := int(math.Ceil(float64(span) / bw))

	out := []seriesOut{}
	truncated := 0
	q.each(func(src *Source, sym string, rows []Row) {
		sg := segments(rows, q.from, q.to, q.now)
		if len(sg) == 0 {
			return
		}
		if len(out) >= maxSeries {
			truncated++
			return
		}
		peak := make([]float64, nb)
		for i := range peak {
			peak[i] = -1
		}
		for _, x := range sg {
			b0 := int(float64(x.s-q.from) / bw)
			b1 := int(float64(x.e-1-q.from) / bw)
			for b := max(b0, 0); b <= b1 && b < nb; b++ {
				if x.v > peak[b] {
					peak[b] = x.v
				}
			}
		}
		so := seriesOut{Source: src.ID, Symbol: sym, PipPoints: pipPoints(src, sym), Point: pointSize(src, sym)}
		first, last := -1, -1
		for b, v := range peak {
			if v >= 0 {
				if first < 0 {
					first = b
				}
				last = b
			}
		}
		for b := first; b >= 0 && b <= last; b++ {
			so.T = append(so.T, q.from+int64(float64(b)*bw))
			so.Max = append(so.Max, peak[b])
		}
		out = append(out, so)
	})
	writeJSON(w, map[string]any{"series": out, "from": q.from, "to": q.to, "truncated": truncated})
}

// ---------------------------------------------------------------- statistics

type statOut struct {
	Source    string  `json:"source"`
	Symbol    string  `json:"symbol"`
	Category  string  `json:"category"`
	PipPoints float64 `json:"pipPoints"`
	Point     float64 `json:"point"`
	Coverage  int64   `json:"coverage"` // seconds with data in the window
	Avg       float64 `json:"avg"`      // all spread values in points
	Median    float64 `json:"median"`
	P95       float64 `json:"p95"`
	Max       float64 `json:"max"`
	MaxAt     int64   `json:"maxAt"`
	Min       float64 `json:"min"`
	Last      float64 `json:"last"`
	LastAt    int64   `json:"lastAt"`
	Spikes    int     `json:"spikes"`
}

func apiStats(w http.ResponseWriter, r *http.Request) {
	q := parseRequest(r)
	mult := qFloat(r, "spikeMult", 3)
	out := []statOut{}
	q.each(func(src *Source, sym string, rows []Row) {
		sg := segments(rows, q.from, q.to, q.now)
		if len(sg) == 0 {
			return
		}
		st := statOut{Source: src.ID, Symbol: sym, Category: src.Symbols[sym].Category,
			PipPoints: pipPoints(src, sym), Point: pointSize(src, sym), Coverage: coverage(sg), Min: math.Inf(1)}
		for _, x := range sg {
			if st.MaxAt == 0 || x.v > st.Max {
				st.Max, st.MaxAt = x.v, x.s
			}
			st.Min = math.Min(st.Min, x.v)
		}
		lastSeg := sg[len(sg)-1]
		st.Last, st.LastAt = lastSeg.v, lastSeg.s
		st.Avg = round2(weightedAvg(sg))
		st.Median = weightedPct(sg, 0.5)
		st.P95 = weightedPct(sg, 0.95)

		// a spike is an episode above mult x the median AND at least one pip
		// (FX) / one point above it - raw-spread accounts sit at 0 most of the
		// day, where "3x median" alone would count every flicker
		thr := math.Max(st.Median*mult, st.Median+st.PipPoints)
		in, prevEnd := false, int64(-1)
		for _, x := range sg {
			if x.s != prevEnd {
				in = false // data gap ends an episode
			}
			if x.v > thr {
				if !in {
					st.Spikes++
				}
				in = true
			} else {
				in = false
			}
			prevEnd = x.e
		}
		out = append(out, st)
	})
	writeJSON(w, map[string]any{"stats": out, "now": q.now})
}

// ---------------------------------------------------------------- events / news

func mergedEvents(srcIDs []string, day string, minImp int) []Event {
	root := dataDir()
	seen := map[string]bool{}
	out := []Event{}
	for _, sid := range srcIDs {
		for _, ev := range loadEvents(filepath.Join(root, sid), day) {
			if ev.Importance < minImp {
				continue
			}
			key := fmt.Sprintf("%d|%s|%s", ev.T, ev.Currency, ev.Name)
			if seen[key] {
				continue
			}
			seen[key] = true
			out = append(out, ev)
		}
	}
	sort.Slice(out, func(i, j int) bool { return out[i].T < out[j].T })
	return out
}

func apiEvents(w http.ResponseWriter, r *http.Request) {
	writeJSON(w, map[string]any{"events": mergedEvents(qList(r, "sources"), r.URL.Query().Get("date"), 1)})
}

type newsPair struct {
	Source       string  `json:"source"`
	Symbol       string  `json:"symbol"`
	PipPoints    float64 `json:"pipPoints"`
	Point        float64 `json:"point"`
	Baseline     float64 `json:"baseline"` // points
	Peak         float64 `json:"peak"`
	PeakAt       int64   `json:"peakAt"`
	Ratio        float64 `json:"ratio"`        // 0 = baseline was zero
	StabilizeSec int64   `json:"stabilizeSec"` // -1 = not within data
}

type newsOut struct {
	Event
	Pairs []newsPair `json:"pairs"`
}

// affected: an instrument reacts to an event in its base or profit currency
// (EURUSD, GER40 -> EUR; US30, XAUUSD -> USD). Older files without currency
// info fall back to the name containing the currency.
func affected(si SymbolInfo, sym, cur string) bool {
	if si.Base != "" || si.Profit != "" {
		return si.Base == cur || si.Profit == cur
	}
	return strings.Contains(sym, cur)
}

func apiNews(w http.ResponseWriter, r *http.Request) {
	q := parseRequest(r)
	events := mergedEvents(q.srcIDs, q.day, int(qInt(r, "minImp", 2)))

	out := []newsOut{}
	for _, ev := range events {
		no := newsOut{Event: ev}
		q.each(func(src *Source, sym string, rows []Row) {
			if !affected(src.Symbols[sym], sym, ev.Currency) {
				return
			}
			base := segments(rows, ev.T-15*60, ev.T-5*60, q.now)
			win := segments(rows, ev.T-2*60, ev.T+5*60, q.now)
			if len(base) == 0 || len(win) == 0 {
				return
			}
			baseline := weightedPct(base, 0.5)
			var peak float64
			peakAt := win[0].s
			for _, x := range win {
				if x.v > peak {
					peak, peakAt = x.v, x.s
				}
			}

			// stabilization: first moment after the peak from which the spread
			// stays <= threshold for 30 s without a data gap
			thr := math.Max(baseline*1.5, baseline+math.Max(1, pipPoints(src, sym)/2))
			stab := int64(-1)
			okSince, prevEnd := int64(-1), int64(-1)
			for _, x := range segments(rows, peakAt, ev.T+60*60, q.now) {
				if x.s != prevEnd {
					okSince = -1
				}
				prevEnd = x.e
				if x.v > thr {
					okSince = -1
					continue
				}
				if okSince < 0 {
					okSince = x.s
				}
				if x.e-okSince >= 30 {
					// calm from before the release counts as settled at +0 s
					// (-1 is reserved for "never settled within the data")
					stab = max(okSince-ev.T, 0)
					break
				}
			}

			ratio := 0.0
			if baseline > 0 {
				ratio = round2(peak / baseline)
			}
			no.Pairs = append(no.Pairs, newsPair{
				Source: src.ID, Symbol: sym, PipPoints: pipPoints(src, sym), Point: pointSize(src, sym),
				Baseline: baseline, Peak: peak, PeakAt: peakAt, Ratio: ratio, StabilizeSec: stab,
			})
		})
		if len(no.Pairs) > 0 {
			out = append(out, no)
		}
	}
	writeJSON(w, map[string]any{"news": out})
}
