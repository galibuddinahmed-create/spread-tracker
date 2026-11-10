// Per-day summaries. Everything the dashboard shows about a day - hourly
// spread profile, day statistics, a sparkline and the spread reaction to every
// calendar event - is computed once from that day's spreads file. Past days
// never change, so their summaries are saved to disk and multi-day views
// ("usual spread at this hour", "after news", "5-day average") stay instant.
package main

import (
	"encoding/json"
	"log"
	"math"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"sync"
	"time"
)

const summaryVersion = 1

// HourStat is the time-weighted spread (points) within one GMT hour.
type HourStat struct {
	Med float64 `json:"m"`
	P90 float64 `json:"p"`
	Cov int64   `json:"c"` // seconds with data
}

// Reaction is how one instrument's spread behaved around one calendar event.
type Reaction struct {
	T      int64   `json:"t"`
	Cur    string  `json:"cur"`
	Imp    int     `json:"imp"`
	Name   string  `json:"name"`
	Base   float64 `json:"base"`   // median spread 15 -> 5 min before
	Peak   float64 `json:"peak"`   // max from 2 min before to 5 min after
	PeakAt int64   `json:"peakAt"` //
	Settle int64   `json:"settle"` // seconds after the event until calm again, -1 = never in the data
}

type SymDay struct {
	Hours   [24]HourStat `json:"h"`
	Avg     float64      `json:"avg"`
	Med     float64      `json:"med"`
	P95     float64      `json:"p95"`
	Max     float64      `json:"max"`
	MaxAt   int64        `json:"maxAt"`
	Cov     int64        `json:"cov"`
	WideSec int64        `json:"wide"`    // time above 2x median (and 1 pip / point above it)
	Last    float64      `json:"last"`    // latest value of the day
	LastAt  int64        `json:"lastAt"`  //
	LastEnd int64        `json:"lastEnd"` // the latest value is current until then
	Spark   [48]float64  `json:"spark"`   // max per 30 minutes, -1 = no data
	React   []Reaction   `json:"react,omitempty"`
}

type DaySummary struct {
	Version int                `json:"v"`
	Day     string             `json:"day"`
	Size    int64              `json:"size"`
	Mod     int64              `json:"mod"`
	Syms    map[string]*SymDay `json:"syms"`
	at      time.Time          // when computed (today's summary is refreshed)
}

// ---------------------------------------------------------------- computing

// affected: an instrument reacts to an event in its base or profit currency
// (EURUSD, GER40 -> EUR; US30, XAUUSD, BTCUSD -> USD). Files from older EA
// versions have no currency info and fall back to the name.
func affected(si SymbolInfo, sym, cur string) bool {
	if si.Base != "" || si.Profit != "" {
		return si.Base == cur || si.Profit == cur
	}
	return len(cur) == 3 && strings.Contains(sym, cur)
}

func todayGMT() string { return time.Now().UTC().Format("20060102") }

func summarize(src *Source, day string, now int64) *DaySummary {
	path := filepath.Join(dataDir(), src.ID, "spreads_"+day+".csv")
	fi, err := os.Stat(path)
	if err != nil {
		return nil
	}
	rows := loadSpreadRows(path, src.StepCap)
	from, to := dayBounds(day)
	events := loadEvents(filepath.Join(dataDir(), src.ID), day)
	ds := &DaySummary{Version: summaryVersion, Day: day, Size: fi.Size(), Mod: fi.ModTime().Unix(),
		Syms: map[string]*SymDay{}, at: time.Now()}

	for sym, r := range rows {
		sg := segments(r, from, to, now)
		if len(sg) == 0 {
			continue
		}
		pp := pipPoints(src, sym)
		sd := &SymDay{Cov: coverage(sg), Avg: weightedAvg(sg), Med: weightedPct(sg, 0.5), P95: weightedPct(sg, 0.95)}
		lr := r[len(r)-1]
		sd.Last, sd.LastAt, sd.LastEnd = float64(lr.Sp), int64(lr.T), int64(lr.E)
		for i := range sd.Spark {
			sd.Spark[i] = -1
		}
		wideThr := math.Max(2*sd.Med, sd.Med+pp)
		var hours [24][]seg
		for _, x := range sg {
			if sd.MaxAt == 0 || x.v > sd.Max {
				sd.Max, sd.MaxAt = x.v, x.s
			}
			if x.v > wideThr {
				sd.WideSec += x.e - x.s
			}
			for s := x.s; s < x.e; { // split at hour boundaries
				h := (s - from) / 3600
				e := min(x.e, from+(h+1)*3600)
				if h >= 0 && h < 24 {
					hours[h] = append(hours[h], seg{s, e, x.v})
				}
				s = e
			}
			for b := (x.s - from) / 1800; b <= (x.e-1-from)/1800 && b < 48; b++ {
				if b >= 0 && x.v > sd.Spark[b] {
					sd.Spark[b] = x.v
				}
			}
		}
		for h, hs := range hours {
			if len(hs) > 0 {
				sd.Hours[h] = HourStat{Med: weightedPct(hs, 0.5), P90: weightedPct(hs, 0.9), Cov: coverage(hs)}
			}
		}
		si := src.Symbols[sym]
		for _, ev := range events {
			if affected(si, sym, ev.Currency) {
				if re, ok := reaction(r, ev, pp, now); ok {
					sd.React = append(sd.React, re)
				}
			}
		}
		ds.Syms[sym] = sd
	}
	return ds
}

// reaction measures one instrument around one event; false when there is no
// data around it or the 5 minutes after it have not happened yet.
func reaction(rows []Row, ev Event, pp float64, now int64) (Reaction, bool) {
	if ev.T+5*60 > now {
		return Reaction{}, false
	}
	base := segments(rows, ev.T-15*60, ev.T-5*60, now)
	win := segments(rows, ev.T-2*60, ev.T+5*60, now)
	if len(base) == 0 || len(win) == 0 {
		return Reaction{}, false
	}
	re := Reaction{T: ev.T, Cur: ev.Currency, Imp: ev.Importance, Name: ev.Name,
		Base: weightedPct(base, 0.5), PeakAt: win[0].s, Settle: -1}
	for _, x := range win {
		if x.v > re.Peak {
			re.Peak, re.PeakAt = x.v, x.s
		}
	}
	// settled: from the peak on, the spread stays <= 1.5x baseline (or
	// baseline + half a pip, whichever is larger) for 30 s without a data gap
	thr := math.Max(re.Base*1.5, re.Base+math.Max(1, pp/2))
	okSince, prevEnd := int64(-1), int64(-1)
	for _, x := range segments(rows, re.PeakAt, ev.T+60*60, now) {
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
			re.Settle = max(okSince-ev.T, 0) // calm from before the release = +0 s
			break
		}
	}
	return re, true
}

// ---------------------------------------------------------------- store

var (
	sumMu     sync.Mutex
	sums      = map[string]*DaySummary{} // source|day
	computeMu sync.Mutex                 // one heavy file parse at a time
)

func resetSummaries() {
	sumMu.Lock()
	sums = map[string]*DaySummary{}
	sumMu.Unlock()
}

func summaryCachePath(srcID, day string) string {
	return filepath.Join(appDataDir(), "cache", srcID, day+".json")
}

// summaryFor returns the day's summary: today's is recomputed when its file
// has grown (at most every 5 s); past days come from memory, then the disk
// cache, and are computed only once.
func summaryFor(src *Source, day string) *DaySummary {
	path := filepath.Join(dataDir(), src.ID, "spreads_"+day+".csv")
	fi, err := os.Stat(path)
	if err != nil {
		return nil
	}
	key := src.ID + "|" + day
	live := day >= todayGMT() || time.Since(fi.ModTime()) < 15*time.Minute

	sumMu.Lock()
	ds := sums[key]
	sumMu.Unlock()
	if ds != nil && ds.Size == fi.Size() && ds.Mod == fi.ModTime().Unix() {
		return ds
	}
	if ds != nil && live && time.Since(ds.at) < 5*time.Second {
		return ds
	}
	if ds == nil && !live {
		if b, err := os.ReadFile(summaryCachePath(src.ID, day)); err == nil {
			var disk DaySummary
			if json.Unmarshal(b, &disk) == nil && disk.Version == summaryVersion &&
				disk.Size == fi.Size() && disk.Mod == fi.ModTime().Unix() {
				sumMu.Lock()
				sums[key] = &disk
				sumMu.Unlock()
				return &disk
			}
		}
	}

	computeMu.Lock()
	ds = summarize(src, day, time.Now().Unix())
	computeMu.Unlock()
	if ds == nil {
		return nil
	}
	sumMu.Lock()
	sums[key] = ds
	sumMu.Unlock()
	if !live {
		dropFile(path) // the rows are no longer needed in memory
		if b, err := json.Marshal(ds); err == nil {
			p := summaryCachePath(src.ID, day)
			_ = os.MkdirAll(filepath.Dir(p), 0755)
			if err := os.WriteFile(p, b, 0644); err != nil {
				log.Printf("cannot cache summary %s: %v", p, err)
			}
		}
	}
	return ds
}

// history returns the summaries of the days before today, newest first:
// enough calendar days to hold n trading days, because weekend files only
// carry crypto. Per-instrument figures then take that instrument's first n
// days with data (symDays).
func history(src *Source, n int) []*DaySummary {
	out := []*DaySummary{}
	today := todayGMT()
	limit := n + (n+4)/5*2 + 1
	for i := len(src.Days) - 1; i >= 0 && len(out) < limit; i-- {
		if src.Days[i] >= today {
			continue
		}
		if ds := summaryFor(src, src.Days[i]); ds != nil {
			out = append(out, ds)
		}
	}
	return out
}

func median(v []float64) float64 {
	if len(v) == 0 {
		return 0
	}
	c := append([]float64(nil), v...)
	sort.Float64s(c)
	if n := len(c); n%2 == 1 {
		return c[n/2]
	} else {
		return (c[n/2-1] + c[n/2]) / 2
	}
}

// symDays returns the instrument's newest n days with at least an hour of data.
func symDays(hist []*DaySummary, sym string, n int) []*SymDay {
	out := []*SymDay{}
	for _, ds := range hist {
		if sd := ds.Syms[sym]; sd != nil && sd.Cov >= 3600 {
			out = append(out, sd)
			if len(out) == n {
				break
			}
		}
	}
	return out
}

// usualAt is the instrument's usual spread (points) in a GMT hour: the median
// of that hour's medians over its last n trading days, falling back to today.
func usualAt(hist []*DaySummary, today *DaySummary, sym string, hour, n int) (float64, bool) {
	vals := []float64{}
	for _, sd := range symDays(hist, sym, n) {
		if sd.Hours[hour].Cov >= 900 {
			vals = append(vals, sd.Hours[hour].Med)
		}
	}
	if len(vals) > 0 {
		return median(vals), true
	}
	if today != nil {
		if sd := today.Syms[sym]; sd != nil {
			if sd.Hours[hour].Cov >= 300 {
				return sd.Hours[hour].Med, true
			}
			return sd.Med, true
		}
	}
	return 0, false
}

// ---------------------------------------------------------------- background indexing

var indexState struct {
	sync.Mutex
	done, total int
}

// runIndexer summarizes the past days of every terminal in the background so
// the first view of history is instant; it re-checks every minute for new days.
func runIndexer() {
	for {
		type job struct {
			src Source
			day string
		}
		jobs := []job{}
		today := todayGMT()
		for _, s := range scanSources() {
			n := 0
			for i := len(s.Days) - 1; i >= 0 && n < 30; i-- {
				if s.Days[i] < today {
					jobs = append(jobs, job{s, s.Days[i]})
					n++
				}
			}
		}
		indexState.Lock()
		indexState.done, indexState.total = 0, len(jobs)
		indexState.Unlock()
		for _, j := range jobs {
			summaryFor(&j.src, j.day)
			indexState.Lock()
			indexState.done++
			indexState.Unlock()
		}
		time.Sleep(time.Minute)
	}
}
