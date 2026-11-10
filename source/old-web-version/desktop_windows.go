//go:build windows

// Native desktop shell: a WebView2 window hosting the dashboard UI, plus the
// small Win32 touches a desktop app needs (single instance, remembered window
// placement, dark title bar, native folder picker, message boxes).
package main

import (
	"encoding/json"
	"log"
	"os"
	"path/filepath"
	"syscall"
	"unsafe"

	webview2 "github.com/jchv/go-webview2"
	"github.com/jchv/go-webview2/webviewloader"
	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
)

const (
	windowTitle   = "Spread Sentinel"
	windowClass   = "webview" // class registered by go-webview2
	iconResource  = 1         // RT_GROUP_ICON #1 from winres/winres.json
	instanceMutex = `Local\SpreadSentinelDashboard`
)

var (
	user32  = windows.NewLazySystemDLL("user32.dll")
	ole32   = windows.NewLazySystemDLL("ole32.dll")
	shell32 = windows.NewLazySystemDLL("shell32.dll")
	dwmapi  = windows.NewLazySystemDLL("dwmapi.dll")

	procMessageBoxW                 = user32.NewProc("MessageBoxW")
	procFindWindowW                 = user32.NewProc("FindWindowW")
	procShowWindow                  = user32.NewProc("ShowWindow")
	procIsIconic                    = user32.NewProc("IsIconic")
	procSetForegroundWindow         = user32.NewProc("SetForegroundWindow")
	procGetWindowPlacement          = user32.NewProc("GetWindowPlacement")
	procSetWindowPlacement          = user32.NewProc("SetWindowPlacement")
	procMonitorFromRect             = user32.NewProc("MonitorFromRect")
	procGetDpiForSystem             = user32.NewProc("GetDpiForSystem")
	procGetSystemMetrics            = user32.NewProc("GetSystemMetrics")
	procSetWindowLongPtrW           = user32.NewProc("SetWindowLongPtrW")
	procCallWindowProcW             = user32.NewProc("CallWindowProcW")
	procDestroyWindow               = user32.NewProc("DestroyWindow")
	procCoCreateInstance            = ole32.NewProc("CoCreateInstance")
	procSHCreateItemFromParsingName = shell32.NewProc("SHCreateItemFromParsingName")
	procDwmSetWindowAttribute       = dwmapi.NewProc("DwmSetWindowAttribute")
)

const (
	swRestore       = 9
	swShowNormal    = 1
	swShowMinimized = 2
	swShowMaximized = 3
	wpfRestoreToMax = 2
	wmClose         = 0x0010
	wmEndSession    = 0x0016
	mbIconError     = 0x10
	mbIconInfo      = 0x40
	mbSetForeground = 0x10000
)

// ---------------------------------------------------------------- startup checks

func webView2Available() (bool, string) {
	v, err := webviewloader.GetInstalledVersion()
	if err != nil {
		return false, err.Error()
	}
	if v == "" {
		return false, "the Microsoft Edge WebView2 Runtime is not installed"
	}
	log.Printf("WebView2 runtime %s", v)
	return true, ""
}

// focusExistingWindow implements single-instance: if the dashboard is already
// open, bring its window to the front and report true so this copy exits.
func focusExistingWindow() bool {
	name, _ := windows.UTF16PtrFromString(instanceMutex)
	if _, err := windows.CreateMutex(nil, false, name); err != windows.ERROR_ALREADY_EXISTS {
		return false // first instance; the mutex lives until the process exits
	}
	hwnd := findOurWindow()
	if hwnd == 0 {
		return false
	}
	if r, _, _ := procIsIconic.Call(hwnd); r != 0 {
		_, _, _ = procShowWindow.Call(hwnd, swRestore)
	}
	_, _, _ = procSetForegroundWindow.Call(hwnd)
	return true
}

func findOurWindow() uintptr {
	cls, _ := windows.UTF16PtrFromString(windowClass)
	title, _ := windows.UTF16PtrFromString(windowTitle)
	hwnd, _, _ := procFindWindowW.Call(uintptr(unsafe.Pointer(cls)), uintptr(unsafe.Pointer(title)))
	return hwnd
}

// ---------------------------------------------------------------- window

func runDesktop(url string, debug bool) bool {
	cfgMu.Lock()
	saved := cfg.Window
	var ui struct {
		Theme string `json:"theme"`
	}
	_ = json.Unmarshal(cfg.UI, &ui)
	cfgMu.Unlock()

	// paint the page background while it loads (no flash of the wrong colour)
	dark := ui.Theme == "dark" || (ui.Theme != "light" && windowsUsesDarkTheme())
	if dark {
		_ = os.Setenv("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", "FF111113")
	} else {
		_ = os.Setenv("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", "FFFFFFFF")
	}

	scale := systemScale()
	sw, _, _ := procGetSystemMetrics.Call(0) // SM_CXSCREEN
	sh, _, _ := procGetSystemMetrics.Call(1) // SM_CYSCREEN
	width := min(uint(1440*scale), uint(float64(sw)*0.92))
	height := min(uint(900*scale), uint(float64(sh)*0.88))

	w := webview2.NewWithOptions(webview2.WebViewOptions{
		Debug:     debug,
		DataPath:  filepath.Join(appDataDir(), "WebView2"),
		AutoFocus: true,
		WindowOptions: webview2.WindowOptions{
			Title:  windowTitle,
			Width:  width,
			Height: height,
			IconId: iconResource,
			Center: true,
		},
	})
	if w == nil {
		// the native window may exist even though WebView2 failed to attach
		if hwnd := findOurWindow(); hwnd != 0 {
			_, _, _ = procDestroyWindow.Call(hwnd)
		}
		return false
	}
	hwnd := uintptr(w.Window())
	themeTitleBar(hwnd, dark)
	restorePlacement(hwnd, saved)
	w.SetSize(int(900*scale), int(560*scale), webview2.HintMin)
	hookWindowProc(hwnd)

	// pickFolder(start) opens the native folder dialog. It runs from the
	// dispatch queue rather than inside the WebView2 message callback (modal
	// loops inside WebView2 events are unsafe) and answers by calling
	// window.__folderPicked(path) in the page ("" when cancelled).
	_ = w.Bind("pickFolder", func(start string) {
		w.Dispatch(func() {
			path := pickFolder(hwnd, start)
			b, _ := json.Marshal(path)
			w.Dispatch(func() { w.Eval("window.__folderPicked && window.__folderPicked(" + string(b) + ")") })
		})
	})

	// setTheme(dark) keeps the title bar in step with the page's theme
	_ = w.Bind("setTheme", func(dark bool) {
		w.Dispatch(func() { themeTitleBar(hwnd, dark) })
	})

	w.Navigate(url)
	w.Run()
	return true
}

// windowsUsesDarkTheme reads the "app mode" from Windows personalization.
func windowsUsesDarkTheme() bool {
	k, err := registry.OpenKey(registry.CURRENT_USER, `Software\Microsoft\Windows\CurrentVersion\Themes\Personalize`, registry.QUERY_VALUE)
	if err != nil {
		return false
	}
	defer k.Close()
	v, _, err := k.GetIntegerValue("AppsUseLightTheme")
	return err == nil && v == 0
}

func systemScale() float64 {
	if procGetDpiForSystem.Find() != nil {
		return 1
	}
	dpi, _, _ := procGetDpiForSystem.Call()
	if dpi == 0 {
		return 1
	}
	return float64(dpi) / 96
}

// themeTitleBar colours the title bar like the page background.
func themeTitleBar(hwnd uintptr, dark bool) {
	if dwmapi.Load() != nil {
		return
	}
	on, caption := int32(0), uint32(0x00ffffff) // white
	if dark {
		on, caption = 1, 0x00131111 // #111113 as 0x00BBGGRR
	}
	_, _, _ = procDwmSetWindowAttribute.Call(hwnd, 20, uintptr(unsafe.Pointer(&on)), 4)      // DWMWA_USE_IMMERSIVE_DARK_MODE
	_, _, _ = procDwmSetWindowAttribute.Call(hwnd, 35, uintptr(unsafe.Pointer(&caption)), 4) // DWMWA_CAPTION_COLOR (Win11)
}

// ---------------------------------------------------------------- placement

type rect struct{ Left, Top, Right, Bottom int32 }

type windowPlacement struct {
	Length  uint32
	Flags   uint32
	ShowCmd uint32
	MinPos  [2]int32
	MaxPos  [2]int32
	Normal  rect
}

func restorePlacement(hwnd uintptr, p *WindowPlacement) {
	if p == nil {
		return
	}
	rc := rect{p.Left, p.Top, p.Right, p.Bottom}
	if rc.Right-rc.Left < 300 || rc.Bottom-rc.Top < 200 {
		return
	}
	// skip if the saved spot is off every monitor (e.g. a disconnected screen)
	if m, _, _ := procMonitorFromRect.Call(uintptr(unsafe.Pointer(&rc)), 0); m == 0 {
		return
	}
	var wp windowPlacement
	wp.Length = uint32(unsafe.Sizeof(wp))
	_, _, _ = procGetWindowPlacement.Call(hwnd, uintptr(unsafe.Pointer(&wp)))
	wp.Normal = rc
	wp.ShowCmd = swShowNormal
	if p.Maximized {
		wp.ShowCmd = swShowMaximized
	}
	_, _, _ = procSetWindowPlacement.Call(hwnd, uintptr(unsafe.Pointer(&wp)))
}

func savePlacement(hwnd uintptr) {
	var wp windowPlacement
	wp.Length = uint32(unsafe.Sizeof(wp))
	if r, _, _ := procGetWindowPlacement.Call(hwnd, uintptr(unsafe.Pointer(&wp))); r == 0 {
		return
	}
	maxed := wp.ShowCmd == swShowMaximized || (wp.ShowCmd == swShowMinimized && wp.Flags&wpfRestoreToMax != 0)
	cfgMu.Lock()
	defer cfgMu.Unlock()
	cfg.Window = &WindowPlacement{
		Left: wp.Normal.Left, Top: wp.Normal.Top, Right: wp.Normal.Right, Bottom: wp.Normal.Bottom,
		Maximized: maxed,
	}
	saveConfig()
}

var origWndProc uintptr

// hookWindowProc subclasses the go-webview2 window so the placement is saved
// when the window closes (or Windows shuts down) while it still exists.
func hookWindowProc(hwnd uintptr) {
	cb := windows.NewCallback(func(h, msg, wp, lp uintptr) uintptr {
		if msg == wmClose || (msg == wmEndSession && wp != 0) {
			savePlacement(h)
		}
		r, _, _ := procCallWindowProcW.Call(origWndProc, h, msg, wp, lp)
		return r
	})
	gwlpWndProc := ^uintptr(3) // GWLP_WNDPROC (-4)
	origWndProc, _, _ = procSetWindowLongPtrW.Call(hwnd, gwlpWndProc, cb)
}

// ---------------------------------------------------------------- folder picker

// comObject is any COM interface pointer; methods are called by vtable index.
type comObject struct{ vtbl *[32]uintptr }

func (o *comObject) call(idx int, args ...uintptr) uintptr {
	r, _, _ := syscall.SyscallN(o.vtbl[idx], append([]uintptr{uintptr(unsafe.Pointer(o))}, args...)...)
	return r
}

func (o *comObject) release() { o.call(2) }

var (
	clsidFileOpenDialog = windows.GUID{Data1: 0xDC1C5A9C, Data2: 0xE88A, Data3: 0x4DDE, Data4: [8]byte{0xA5, 0xA1, 0x60, 0xF8, 0x2A, 0x20, 0xAE, 0xF7}}
	iidIFileOpenDialog  = windows.GUID{Data1: 0xD57C7288, Data2: 0xD4AD, Data3: 0x4768, Data4: [8]byte{0xBE, 0x02, 0x9D, 0x96, 0x95, 0x32, 0xD9, 0x60}}
	iidIShellItem       = windows.GUID{Data1: 0x43826D1E, Data2: 0xE718, Data3: 0x42EE, Data4: [8]byte{0xBC, 0x55, 0xA1, 0xE2, 0x61, 0xC3, 0x7B, 0xFE}}
)

// IFileOpenDialog / IShellItem vtable slots
const (
	fdShow           = 3
	fdSetOptions     = 9
	fdGetOptions     = 10
	fdSetFolder      = 12
	fdSetTitle       = 17
	fdGetResult      = 20
	siGetDisplayName = 5

	fosPickFolders     = 0x20
	fosForceFileSystem = 0x40
	fosPathMustExist   = 0x800
	sigdnFileSysPath   = 0x80058000
)

// pickFolder shows the standard Windows "Select folder" dialog and returns the
// chosen path, or "" if cancelled. Must run on the UI (COM STA) thread.
func pickFolder(owner uintptr, start string) string {
	var dlg *comObject
	hr, _, _ := procCoCreateInstance.Call(
		uintptr(unsafe.Pointer(&clsidFileOpenDialog)), 0, 1, // CLSCTX_INPROC_SERVER
		uintptr(unsafe.Pointer(&iidIFileOpenDialog)), uintptr(unsafe.Pointer(&dlg)))
	if hr != 0 || dlg == nil {
		log.Printf("folder dialog unavailable: hr=%08x", hr)
		return ""
	}
	defer dlg.release()

	var opts uint32
	dlg.call(fdGetOptions, uintptr(unsafe.Pointer(&opts)))
	dlg.call(fdSetOptions, uintptr(opts|fosPickFolders|fosForceFileSystem|fosPathMustExist))
	title, _ := windows.UTF16PtrFromString("Select the SpreadSentinel data folder")
	dlg.call(fdSetTitle, uintptr(unsafe.Pointer(title)))

	if start != "" {
		if p, err := windows.UTF16PtrFromString(start); err == nil {
			var item *comObject
			hr, _, _ := procSHCreateItemFromParsingName.Call(uintptr(unsafe.Pointer(p)), 0,
				uintptr(unsafe.Pointer(&iidIShellItem)), uintptr(unsafe.Pointer(&item)))
			if hr == 0 && item != nil {
				dlg.call(fdSetFolder, uintptr(unsafe.Pointer(item)))
				item.release()
			}
		}
	}

	if hr := dlg.call(fdShow, owner); hr != 0 {
		return "" // cancelled
	}
	var item *comObject
	if hr := dlg.call(fdGetResult, uintptr(unsafe.Pointer(&item))); hr != 0 || item == nil {
		return ""
	}
	defer item.release()
	var psz *uint16
	if hr := item.call(siGetDisplayName, sigdnFileSysPath, uintptr(unsafe.Pointer(&psz))); hr != 0 || psz == nil {
		return ""
	}
	defer windows.CoTaskMemFree(unsafe.Pointer(psz))
	return windows.UTF16PtrToString(psz)
}

// ---------------------------------------------------------------- message boxes

func messageBox(text string, flags uintptr) {
	t, _ := windows.UTF16PtrFromString(text)
	c, _ := windows.UTF16PtrFromString(windowTitle)
	_, _, _ = procMessageBoxW.Call(0, uintptr(unsafe.Pointer(t)), uintptr(unsafe.Pointer(c)), flags|mbSetForeground)
}

func infoBox(text string)  { messageBox(text, mbIconInfo) }
func errorBox(text string) { messageBox(text, mbIconError) }
