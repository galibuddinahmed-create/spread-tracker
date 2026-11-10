# Builds SpreadDashboard.exe (desktop app) into the parent folder.
# Requires Go 1.26+ on PATH (https://go.dev/dl/). No C compiler needed.
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $env:CGO_ENABLED = '0'
    # icon, version info and DPI-aware manifest -> rsrc_windows_amd64.syso
    go run github.com/tc-hib/go-winres@v0.3.3 make --in winres/winres.json --arch amd64
    go build -trimpath -ldflags "-s -w -H windowsgui" -o ..\SpreadDashboard.exe .
    Write-Host "Built $(Resolve-Path ..\SpreadDashboard.exe)"
} finally {
    Pop-Location
}
