// SpreadDashboard - desktop dashboard for SpreadSentinel EA data.
// Reads spread/event CSVs written by every MT5 terminal on this machine
// (Common\Files\SpreadSentinel\<Broker_Login>\...) and shows them in a native
// window (WebView2). The UI talks to an in-process HTTP server bound to
// 127.0.0.1 on a random port; nothing is exposed to the network.
//
// If the WebView2 runtime is missing (some Windows Server VPS images), or the
// app is started with --browser, it falls back to the original behaviour:
// serve on http://127.0.0.1:8787 and open the default browser.
//
// Code layout: data.go reads the EA files, api.go computes the dashboard
// numbers, desktop_windows.go is the native window.
//
// Build: see build.ps1 (go build -ldflags "-s -w -H windowsgui")
package main

import (
	"embed"
	"encoding/json"
	"flag"
	"fmt"
	"log"
	"net"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
)

const appVersion = "3.0"

//go:embed assets/index.html assets/chart.umd.js
var assets embed.FS

type WindowPlacement struct {
	Left      int32 `json:"left"`
	Top       int32 `json:"top"`
	Right     int32 `json:"right"`
	Bottom    int32 `json:"bottom"`
	Maximized bool  `json:"maximized"`
}

type Config struct {
	DataDir string           `json:"dataDir"`
	Port    int              `json:"port"`
	Window  *WindowPlacement `json:"window,omitempty"`
	UI      json.RawMessage  `json:"ui,omitempty"` // dashboard selections, opaque to Go
}

var (
	cfgMu   sync.Mutex
	cfg     Config
	cfgPath string
)

// ---------------------------------------------------------------- config

func defaultDataDir() string {
	if runtime.GOOS == "windows" {
		if ad := os.Getenv("APPDATA"); ad != "" {
			return filepath.Join(ad, "MetaQuotes", "Terminal", "Common", "Files", "SpreadSentinel")
		}
	}
	return "SpreadSentinel"
}

// appDataDir is %LOCALAPPDATA%\SpreadSentinel (log file, WebView2 profile).
func appDataDir() string {
	base := os.Getenv("LOCALAPPDATA")
	if base == "" {
		base = os.TempDir()
	}
	d := filepath.Join(base, "SpreadSentinel")
	_ = os.MkdirAll(d, 0755)
	return d
}

func loadConfig() {
	exe, err := os.Executable()
	dir := "."
	if err == nil {
		dir = filepath.Dir(exe)
	}
	cfgPath = filepath.Join(dir, "config.json")
	cfg = Config{DataDir: defaultDataDir(), Port: 8787}
	if b, err := os.ReadFile(cfgPath); err == nil {
		_ = json.Unmarshal(b, &cfg)
	}
	if cfg.Port == 0 {
		cfg.Port = 8787
	}
	if d := normalizeDataDir(cfg.DataDir); d != cfg.DataDir {
		log.Printf("data folder %s corrected to %s", cfg.DataDir, d)
		cfg.DataDir = d
		saveConfig()
	}
}

// normalizeDataDir maps the folders people tend to pick onto the one the
// dashboard needs (the SpreadSentinel folder holding one subfolder per
// terminal): a single terminal's folder (has info.csv) becomes its parent, and
// a Files folder that contains SpreadSentinel becomes that subfolder.
func normalizeDataDir(dir string) string {
	if strings.TrimSpace(dir) == "" {
		return dir
	}
	dir = filepath.Clean(strings.TrimSpace(dir))
	for _, f := range []string{"info.csv", "symbols.csv"} {
		if _, err := os.Stat(filepath.Join(dir, f)); err == nil {
			return filepath.Dir(dir)
		}
	}
	if fi, err := os.Stat(filepath.Join(dir, "SpreadSentinel")); err == nil && fi.IsDir() {
		return filepath.Join(dir, "SpreadSentinel")
	}
	return dir
}

// saveConfig writes config.json next to the exe; caller must hold cfgMu.
func saveConfig() {
	b, _ := json.MarshalIndent(cfg, "", "  ")
	if err := os.WriteFile(cfgPath, b, 0644); err != nil {
		log.Printf("cannot save %s: %v", cfgPath, err)
	}
}

func dataDir() string {
	cfgMu.Lock()
	defer cfgMu.Unlock()
	return cfg.DataDir
}

// ---------------------------------------------------------------- server

func newMux() http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("/", func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/" {
			http.NotFound(w, r)
			return
		}
		b, _ := assets.ReadFile("assets/index.html")
		w.Header().Set("Content-Type", "text/html; charset=utf-8")
		_, _ = w.Write(b)
	})
	mux.HandleFunc("/chart.umd.js", func(w http.ResponseWriter, r *http.Request) {
		b, _ := assets.ReadFile("assets/chart.umd.js")
		w.Header().Set("Content-Type", "application/javascript")
		_, _ = w.Write(b)
	})
	mux.HandleFunc("/api/state", apiState)
	mux.HandleFunc("/api/instruments", apiInstruments)
	mux.HandleFunc("/api/overview", apiOverview)
	mux.HandleFunc("/api/instrument", apiInstrument)
	mux.HandleFunc("/api/news", apiNews)
	mux.HandleFunc("/api/compare", apiCompare)
	mux.HandleFunc("/api/config", apiConfig)
	mux.HandleFunc("/api/prefs", apiPrefs)
	return localOnly(mux)
}

// localOnly rejects requests that did not come from our own page: the Host
// header must be the loopback address (blocks DNS rebinding) and writes must
// be JSON (a cross-site form post cannot set that content type).
func localOnly(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		host, _, err := net.SplitHostPort(r.Host)
		if err != nil || (host != "127.0.0.1" && host != "localhost") {
			http.Error(w, "forbidden", http.StatusForbidden)
			return
		}
		if r.Method == "POST" && !strings.HasPrefix(r.Header.Get("Content-Type"), "application/json") {
			http.Error(w, "unsupported content type", http.StatusUnsupportedMediaType)
			return
		}
		next.ServeHTTP(w, r)
	})
}

// startServer listens on 127.0.0.1:port (0 = any free port) and returns the URL.
func startServer(port int) (string, error) {
	ln, err := net.Listen("tcp", fmt.Sprintf("127.0.0.1:%d", port))
	if err != nil {
		return "", err
	}
	url := fmt.Sprintf("http://%s/", ln.Addr().String())
	go func() { log.Fatal(http.Serve(ln, newMux())) }()
	return url, nil
}

func openBrowser(url string) {
	_ = exec.Command("rundll32", "url.dll,FileProtocolHandler", url).Start()
}

// setupLog sends log output to %LOCALAPPDATA%\SpreadSentinel\dashboard.log
// (a GUI exe has no console). The file is reset once it passes 1 MB.
func setupLog() {
	p := filepath.Join(appDataDir(), "dashboard.log")
	if fi, err := os.Stat(p); err == nil && fi.Size() > 1<<20 {
		_ = os.Remove(p)
	}
	if f, err := os.OpenFile(p, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0644); err == nil {
		log.SetOutput(f)
	}
}

// ---------------------------------------------------------------- main

func main() {
	port := flag.Int("port", 0, "HTTP port for browser mode (overrides config)")
	browser := flag.Bool("browser", false, "run in the web browser instead of a desktop window")
	noBrowser := flag.Bool("no-browser", false, "browser mode, but do not open the browser")
	debug := flag.Bool("debug", false, "enable WebView2 developer tools")
	flag.Parse()

	setupLog()
	loadConfig()
	if *port != 0 {
		cfg.Port = *port
	}
	log.Printf("SpreadDashboard v%s, data folder: %s", appVersion, cfg.DataDir)
	go runIndexer()

	if *browser || *noBrowser {
		runBrowserMode(cfg.Port, !*noBrowser, "")
		return
	}
	if focusExistingWindow() {
		return
	}
	ok, reason := webView2Available()
	if ok {
		url, err := startServer(0)
		if err != nil {
			errorBox("Could not start the dashboard's internal server:\n\n" + err.Error())
			return
		}
		if runDesktop(url, *debug) {
			return
		}
		reason = "the WebView2 window could not be created"
	}
	log.Printf("desktop window unavailable (%s), using browser mode", reason)
	runBrowserMode(cfg.Port, true, reason)
}

// runBrowserMode is the original v1 behaviour. With no console window, a
// message box keeps the app alive and closing it stops the dashboard.
func runBrowserMode(port int, open bool, whyNoWindow string) {
	url, err := startServer(port)
	if err != nil {
		errorBox(fmt.Sprintf("Could not listen on 127.0.0.1:%d:\n\n%v\n\nIs another copy of the dashboard already running?", port, err))
		return
	}
	log.Printf("browser mode, listening on %s", url)
	if open {
		openBrowser(url)
	}
	msg := "Spread Sentinel is running in your web browser at\n" + url + "\n\n"
	if whyNoWindow != "" {
		msg = "The desktop window is not available (" + whyNoWindow + "), so the dashboard opened in your web browser at\n" + url +
			"\n\nTo use the desktop window, install the free Microsoft Edge WebView2 Runtime:\nhttps://go.microsoft.com/fwlink/p/?LinkId=2124703\n\n"
	}
	infoBox(msg + "Click OK to stop the dashboard.")
}
