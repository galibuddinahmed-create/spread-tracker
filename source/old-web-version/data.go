// Reading SpreadSentinel files: terminal folders, symbol metadata, and the
// spread rows as step segments.
//
// A spread row means "from this second the spread was N points" and lasts
// until the symbol's next row, but never longer than the source's step cap
// (EA v1.30 writes on change + a heartbeat every 5 min while quoting and
// declares step_cap=420 in info.csv; older per-second files use 60 s). Rows
// are stored merged: consecutive rows with the same value collapse into one
// segment [T, E).
package main

import (
	"io"
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

const defaultStepCap = 60 // seconds, for files from EA versions without step_cap

type SymbolInfo struct {
	Core        string  `json:"core"`
	Resolved    string  `json:"resolved"`
	Digits      int     `json:"digits"`
	Point       float64 `json:"point"`
	PipPoints   int     `json:"pipPoints"`
	Category    string  `json:"category,omitempty"`
	Base        string  `json:"base,omitempty"`
	Profit      string  `json:"profit,omitempty"`
	Description string  `json:"description,omitempty"`
}

type Source struct {
	ID        string                `json:"id"`
	Broker    string                `json:"broker"`
	Account   string                `json:"account"`
	Server    string                `json:"server"`
	EAVersion string                `json:"eaVersion,omitempty"`
	Mode      string                `json:"mode,omitempty"`
	StepCap   int64                 `json:"stepCap"`
	LastWrite int64                 `json:"lastWrite"` // unix time the newest spread file changed
	Alive     int64                 `json:"alive"`     // unix time of the EA's last heartbeat
	HasAlive  bool                  `json:"hasAlive"`  // the EA writes heartbeats (v1.31+)
	Symbols   map[string]SymbolInfo `json:"symbols"`
	Days      []string              `json:"days"`
}

// Row is one merged step segment: spread Sp (points) over [T, E).
type Row struct {
	T, E uint32
	Sp   int32
}

type Event struct {
	T          int64  `json:"t"`
	Currency   string `json:"currency"`
	Importance int    `json:"importance"`
	Name       string `json:"name"`
}

// ---------------------------------------------------------------- scanning

func scanSources() []Source {
	out := []Source{}
	root := dataDir()
	entries, err := os.ReadDir(root)
	if err != nil {
		return out
	}
	for _, e := range entries {
		if !e.IsDir() {
			continue
		}
		dir := filepath.Join(root, e.Name())
		src := Source{ID: e.Name(), StepCap: defaultStepCap, Symbols: map[string]SymbolInfo{}}

		if lines := readLines(filepath.Join(dir, "info.csv")); lines != nil {
			for _, ln := range lines[1:] {
				p := strings.SplitN(ln, ",", 2)
				if len(p) != 2 {
					continue
				}
				switch p[0] {
				case "broker":
					src.Broker = p[1]
				case "account":
					src.Account = p[1]
				case "server":
					src.Server = p[1]
				case "ea_version":
					src.EAVersion = p[1]
				case "mode":
					src.Mode = p[1]
				case "step_cap":
					if v, err := strconv.ParseInt(p[1], 10, 64); err == nil && v > 0 {
						src.StepCap = v
					}
				}
			}
		}
		// symbols.csv: core,resolved,digits,point,pip_points[,category,base,profit,description]
		if lines := readLines(filepath.Join(dir, "symbols.csv")); lines != nil {
			for _, ln := range lines[1:] {
				p := strings.Split(ln, ",")
				if len(p) < 5 {
					continue
				}
				d, _ := strconv.Atoi(p[2])
				pt, _ := strconv.ParseFloat(p[3], 64)
				pp, _ := strconv.Atoi(p[4])
				if pp == 0 {
					pp = 1
				}
				si := SymbolInfo{Core: p[0], Resolved: p[1], Digits: d, Point: pt, PipPoints: pp}
				if len(p) >= 9 {
					si.Category, si.Base, si.Profit = p[5], p[6], p[7]
					si.Description = strings.Join(p[8:], ",")
				} else {
					si.Category = guessCategory(p[0])
				}
				src.Symbols[p[0]] = si
			}
		}
		files, _ := os.ReadDir(dir)
		for _, f := range files {
			n := f.Name()
			if strings.HasPrefix(n, "spreads_") && strings.HasSuffix(n, ".csv") {
				src.Days = append(src.Days, strings.TrimSuffix(strings.TrimPrefix(n, "spreads_"), ".csv"))
			}
		}
		sort.Strings(src.Days)
		// os.Stat, not the directory listing: Windows only refreshes a listing's
		// timestamp when the EA closes the file, which it keeps open all day
		if len(src.Days) > 0 {
			if fi, err := os.Stat(filepath.Join(dir, "spreads_"+src.Days[len(src.Days)-1]+".csv")); err == nil {
				src.LastWrite = fi.ModTime().Unix()
			}
		}
		// EA v1.31+ refreshes alive.txt every 30 s, even when no market quotes
		if fi, err := os.Stat(filepath.Join(dir, "alive.txt")); err == nil {
			src.HasAlive, src.Alive = true, fi.ModTime().Unix()
		}
		if len(src.Days) > 0 || len(src.Symbols) > 0 {
			out = append(out, src)
		}
	}
	sort.Slice(out, func(i, j int) bool { return out[i].ID < out[j].ID })
	return out
}

// guessCategory groups symbols from EA versions that did not record the
// broker's symbol path.
func guessCategory(core string) string {
	switch {
	case strings.HasPrefix(core, "XAU"), strings.HasPrefix(core, "XAG"):
		return "Metals"
	case len(core) == 6 && strings.ToUpper(core) == core:
		return "Forex"
	}
	return "Other"
}

func readLines(path string) []string {
	b, err := os.ReadFile(path)
	if err != nil {
		return nil
	}
	lines := strings.Split(strings.ReplaceAll(string(b), "\r\n", "\n"), "\n")
	out := lines[:0]
	for _, ln := range lines {
		if strings.TrimSpace(ln) != "" {
			out = append(out, ln)
		}
	}
	return out
}

func loadEvents(dir, day string) []Event {
	out := []Event{}
	lines := readLines(filepath.Join(dir, "events_"+day+".csv"))
	for _, ln := range lines {
		if strings.HasPrefix(ln, "epoch") {
			continue
		}
		p := strings.SplitN(ln, ",", 4)
		if len(p) != 4 {
			continue
		}
		t, err := strconv.ParseInt(p[0], 10, 64)
		if err != nil {
			continue
		}
		imp, _ := strconv.Atoi(p[2])
		out = append(out, Event{T: t, Currency: p[1], Importance: imp, Name: p[3]})
	}
	return out
}

// ---------------------------------------------------------------- spread rows

// incremental per-file cache (spread files only grow, except when the EA
// rebuilds today's file - detected and reloaded)
type fileCache struct {
	offset   int64
	stepCap  int64
	rows     map[string][]Row // core symbol -> merged segments (chronological)
	lastUsed time.Time
}

// The desktop app stays open for days, so cap how many day-files are kept
// parsed in memory.
const maxCachedFiles = 4

var (
	cacheMu sync.Mutex
	cache   = map[string]*fileCache{}
)

func dropFile(path string) {
	cacheMu.Lock()
	delete(cache, path)
	cacheMu.Unlock()
}

func resetCache() {
	cacheMu.Lock()
	cache = map[string]*fileCache{}
	cacheMu.Unlock()
}

// loadSpreadRows returns the merged segments of a spreads_*.csv, reading
// only what was appended since the last call.
func loadSpreadRows(path string, stepCap int64) map[string][]Row {
	cacheMu.Lock()
	defer cacheMu.Unlock()

	fi, err := os.Stat(path)
	if err != nil {
		return nil
	}
	f, err := os.Open(path)
	if err != nil {
		return nil
	}
	defer f.Close()

	fc, ok := cache[path]
	if ok && (fi.Size() < fc.offset || fc.stepCap != stepCap || !newlineAt(f, fc.offset-1)) {
		ok = false // file was rewritten (EA restart rebuilds today) - reload
	}
	if !ok {
		fc = &fileCache{rows: map[string][]Row{}, stepCap: stepCap}
		cache[path] = fc
		evictCache()
	}
	fc.lastUsed = time.Now()
	if fi.Size() <= fc.offset {
		return fc.rows
	}

	buf := make([]byte, fi.Size()-fc.offset)
	n, _ := f.ReadAt(buf, fc.offset)
	buf = buf[:n]
	// only consume complete lines; keep offset at last newline
	last := strings.LastIndexByte(string(buf), '\n')
	if last < 0 {
		return fc.rows
	}
	chunk := string(buf[:last+1])
	fc.offset += int64(last + 1)

	added := map[string][]Row{}
	for _, ln := range strings.Split(chunk, "\n") {
		ln = strings.TrimRight(ln, "\r")
		if ln == "" || strings.HasPrefix(ln, "epoch") {
			continue
		}
		p := strings.Split(ln, ",")
		if len(p) != 3 {
			continue
		}
		t, e1 := strconv.ParseInt(p[0], 10, 64)
		sp, e2 := strconv.ParseInt(p[2], 10, 32)
		if e1 != nil || e2 != nil || t <= 0 {
			continue
		}
		added[p[1]] = append(added[p[1]], Row{T: uint32(t), E: uint32(t + stepCap), Sp: int32(sp)})
	}
	for sym, rows := range added {
		fc.rows[sym] = mergeRows(fc.rows[sym], rows)
	}
	return fc.rows
}

func newlineAt(f *os.File, off int64) bool {
	if off < 0 {
		return true
	}
	b := make([]byte, 1)
	if _, err := f.ReadAt(b, off); err != nil && err != io.EOF {
		return false
	}
	return b[0] == '\n'
}

// mergeRows folds new rows into a symbol's segments. Rows normally arrive in
// time order; the EA appends today's backfill after live rows, so an
// out-of-order block triggers a full re-sort.
func mergeRows(have, add []Row) []Row {
	sort.SliceStable(add, func(i, j int) bool { return add[i].T < add[j].T })
	if len(have) > 0 && len(add) > 0 && add[0].T < have[len(have)-1].T {
		all := append(append(make([]Row, 0, len(have)+len(add)), have...), add...)
		sort.SliceStable(all, func(i, j int) bool { return all[i].T < all[j].T })
		have, add = make([]Row, 0, len(all)), all
	}
	for _, r := range add {
		have = appendSeg(have, r)
	}
	return have
}

// appendSeg adds segment r after the last one: a value change cuts the
// previous segment at r.T, the same value continuing extends it.
func appendSeg(dst []Row, r Row) []Row {
	if n := len(dst); n > 0 {
		last := &dst[n-1]
		if r.T < last.E {
			if r.Sp == last.Sp {
				if r.E > last.E {
					last.E = r.E
				}
				return dst
			}
			last.E = r.T
		}
	}
	return append(dst, r)
}

// evictCache drops the least recently used files; caller holds cacheMu.
func evictCache() {
	for len(cache) > maxCachedFiles {
		oldest := ""
		var ot time.Time
		for p, fc := range cache {
			if oldest == "" || fc.lastUsed.Before(ot) {
				oldest, ot = p, fc.lastUsed
			}
		}
		delete(cache, oldest)
	}
}

// ---------------------------------------------------------------- segments

// seg is a piece of the spread step function, in points.
type seg struct {
	s, e int64
	v    float64
}

// segments clips a symbol's rows to [from, to) and to now (a row cannot
// vouch for the future).
func segments(rows []Row, from, to, now int64) []seg {
	if to > now {
		to = now
	}
	lo := sort.Search(len(rows), func(i int) bool { return int64(rows[i].E) > from })
	out := []seg{}
	for _, r := range rows[lo:] {
		s, e := int64(r.T), int64(r.E)
		if s >= to {
			break
		}
		if s < from {
			s = from
		}
		if e > to {
			e = to
		}
		if e > s {
			out = append(out, seg{s, e, float64(r.Sp)})
		}
	}
	return out
}

func coverage(sg []seg) int64 {
	var d int64
	for _, x := range sg {
		d += x.e - x.s
	}
	return d
}

// weightedPct is the time-weighted p-quantile (0..1) of the segment values.
func weightedPct(sg []seg, p float64) float64 {
	if len(sg) == 0 {
		return 0
	}
	c := append([]seg(nil), sg...)
	sort.Slice(c, func(i, j int) bool { return c[i].v < c[j].v })
	target := p * float64(coverage(c))
	var acc float64
	for _, x := range c {
		acc += float64(x.e - x.s)
		if acc >= target {
			return x.v
		}
	}
	return c[len(c)-1].v
}

func weightedAvg(sg []seg) float64 {
	var sum, d float64
	for _, x := range sg {
		w := float64(x.e - x.s)
		sum += x.v * w
		d += w
	}
	if d == 0 {
		return 0
	}
	return sum / d
}

func dayBounds(day string) (int64, int64) {
	t, err := time.Parse("20060102", day)
	if err != nil {
		return 0, 0
	}
	from := t.UTC().Unix()
	return from, from + 86400
}
