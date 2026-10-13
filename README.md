# Spread Sentinel — EA + Dashboard User Guide (EA v1.30, Dashboard v2.10)

Two components that work together:

1. **SpreadSentinel.mq5** (`mt5\` folder) — an EA you attach to ONE chart in
   each MT5 terminal. It records the spread of every instrument the broker
   offers (or a list you choose) and logs MT5 economic-calendar events.
2. **SpreadDashboard.exe** — a standalone Windows desktop app (single file, no
   installs). It reads the data from EVERY terminal on the machine at once and
   shows charts, statistics, broker comparisons and news-impact analysis.

How they connect: the EA writes to the **shared Common folder**
(`C:\Users\<you>\AppData\Roaming\MetaQuotes\Terminal\Common\Files\SpreadSentinel\`),
which all MT5 terminals on the same machine share. Each terminal gets its own
subfolder named `Broker_Login`, so brokers never mix — but the dashboard sees
all of them and can overlay and compare them.

---

## Part 1 — Install the EA (repeat per terminal)

1. MetaEditor → open `SpreadSentinel.mq5` → Compile (F7). No DLLs, no
   WebRequest permissions needed.
2. In MT5, drag it onto ANY one chart (symbol/timeframe irrelevant — it does
   not trade and never opens orders).
3. Inputs:
   - **Instruments to track**:
     - `All broker instruments` (default) — everything the broker lists:
       forex, exotics, metals, indices, commodities, crypto, stocks. They are
       added to Market Watch so the terminal receives their quotes.
     - `Instruments in Market Watch` — only what you have in Market Watch.
     - `7 USD majors` / `All 28 major crosses` / `Custom list` as before
       (with the optional **Also track XAUUSD**).
   - **Skip names/groups containing**: comma list to leave things out, e.g.
     `Shares,Stocks` drops every share CFD. Matched against the symbol name and
     the broker's group path.
   - **Max instruments** (default 1000): safety cap for huge broker lists.
   - **Sampling interval**: 1000 ms default.
   - **News calendar**: on by default, Moderate+ importance. Events are logged
     for the 8 majors plus every currency a tracked instrument uses (MXN, ZAR,
     …). If the server has the calendar disabled, the panel shows
     `Calendar: unavailable` and recording simply continues.
   - **Folder name override**: leave blank — it auto-names the folder
     `Broker_Login`.
4. The on-chart panel shows mode, instrument count, rows written, calendar
   status, backfill progress and the output folder. If "Connection: OFFLINE"
   appears, sampling is paused until the terminal reconnects.

Clean names: suffixes and prefixes are stripped so brokers line up in the
dashboard (`EURUSD.r`, `EURUSDm`, `_EURUSD` → `EURUSD`, `US30.cash` → `US30`,
`USOILm` → `USOIL`). The broker's own category, base/profit currency and
description are saved with each instrument.

Upgrading from v1.20: MT5 resets the inputs when an EA's input list changes,
so a v1.20 chart picks up the new default (`All broker instruments`). Past
days recorded by v1.20 only contain the pairs you tracked then; switch on
*Rebuild past days* once if you want them refilled with every instrument.

### How spreads are recorded (new in v1.30)

Every second the EA reads each instrument's spread and writes a row **only
when it changed**, plus a heartbeat row every 5 minutes while the instrument
is quoting. A row means "from this second the spread was N points" and holds
until that instrument's next row — at most 7 minutes (`step_cap` in
`info.csv`), so a stopped terminal or a closed market shows as a gap instead
of a flat line. This keeps full 1-second resolution at a fraction of the size
of writing every instrument every second, which is what makes tracking a whole
broker practical. Closed markets (stocks overnight, weekends) write nothing.

### Backfill from tick history

On startup the EA rebuilds recent days from broker **tick history**, keeping
the **maximum** spread in each second so news spikes are never lost.

- Runs **in the background**: live recording starts immediately and the
  backfill works through the queue alongside it (progress on the panel, e.g.
  `Backfill: 812/1004 (80%)  GBPJPY 20261012`).
- **Today first**, then older days. Past days are written to
  `spreads_YYYYMMDD.part` and renamed to `.csv` only when complete, so an
  interrupted run never leaves a half-filled day behind.
- **Days to backfill** (default 3, 0 = off). Past days that already have a
  file are skipped; today is always rebuilt (which also repairs gaps from the
  terminal being offline earlier in the day).
- **Rebuild past days even if file exists** (default off): one-shot repair
  switch — turn it on once, let it finish, turn it back off.
- First run with *All broker instruments* downloads tick history for every
  instrument: expect it to take a while (minutes to an hour per terminal) and
  the terminal's tick cache to grow by a few GB. Later restarts only rebuild
  today. Days the broker can't supply are skipped and journaled.

### Automatic DST correction

Tick timestamps come from MT5 in *server time*, and the server's GMT offset
changes with daylight saving. The EA calibrates the offset **per week** from
the broker's own ticks: the FX week always ends Friday 17:00 New York, so the
last tick before each weekend gap (on EURUSD) gives that week's offset,
snapped to a whole hour. Every detected week is journaled; a week that can't
be measured falls back to the current offset and says so. Controlled by
*"Auto-detect historical server-GMT offset"* (on by default).

Calendar event times use the *"Calendar times are server time"* toggle — the
easy visual check is that event markers sit on the spread spikes in the Chart
tab.

---

## Part 2 — Run the dashboard

1. Copy `SpreadDashboard.exe` anywhere (PC or VPS) and double-click it. Pin it
   to the taskbar or Start like any other app.
2. It opens in its own window, auto-detects the Common folder and shows your
   data. Opening it again while it is running brings the window to the front.
3. Portable-mode terminals or a different folder: **Settings (gear) → Data
   folder → Browse…**. Picking a single terminal's folder is fine — the app
   corrects it to the `SpreadSentinel` folder above it.
4. Everything you choose (brokers, instruments, tab, units, time window,
   window size/position) is remembered in `config.json` next to the exe.

Keyboard: **F5** / **Ctrl+R** rescan · **/** search instruments · **Esc**
close settings.

### Sidebar
- **Brokers** — one card per terminal with its line style (solid, dashed,
  dotted, …), instrument count and a live dot (green = wrote data in the last
  2 minutes). A terminal that starts recording while the app is open appears
  and is ticked automatically.
- **Day & time window** — day picker with ‹ › arrows, session presets (Asia,
  London, New York, Overlap, Rollover) and free HH:MM boxes (GMT).
- **Instruments** — grouped by the broker's categories (Forex, Indices,
  Crypto, Equities, …) with search, per-group tick boxes, *FX majors*, *All*,
  *None* and *Selected only*.

### Top cards
Series with data · **Biggest spike** (peak ÷ the instrument's typical spread,
so FX, indices and crypto compare fairly) · **Most spikes** · **Next event**
(countdown on today's date).

### Chart
Peak spread per time bucket — one colour per instrument, one line style per
broker. **Drag across the chart to zoom** into that time range; double-click
or *Reset zoom* to go back. Dashed vertical lines are calendar events (red =
high, orange = medium); hover the top of a line for details. Click legend
entries to hide/show lines. Y-axis modes: **Absolute**, **Clip spikes** (cap
at the 99th percentile) and **Relative** (each line ÷ its typical spread — the
way to compare EURUSD, US30 and BTCUSD on one chart). Up to 60 lines are
drawn at once.

### Statistics
Per instrument, per broker, over the window: time-weighted **average**,
median, P95, **peak** (with exact time), last value, **spikes** and coverage
(how long data existed). Click any header to sort; filter box; the cheapest
broker per instrument is tagged *lowest*. **Export CSV** saves the visible
rows (with min values too) for Excel or a backtester.

A spike is an episode where the spread exceeded N× the window median (N in
Settings, default 3) **and** at least 1 pip (FX) / 1 point above it, so
raw-spread accounts that sit at 0 don't count every flicker.

### Compare brokers
Instruments × brokers side by side for the average, median, P95 or peak;
lowest per instrument in green, highest in red, the gap between them, and how
many instruments each broker is cheapest on. Needs two or more brokers.

### News impact
One card per calendar event that affects your selected instruments — an
instrument is affected when the event's currency is its base or profit
currency (EURUSD and GER40 react to EUR news; US30, XAUUSD and BTCUSD to
USD). For each instrument and broker:
- **Baseline** — median spread 15 → 5 minutes before the event
- **Peak** — maximum from 2 min before to 5 min after, and when it happened
- **Peak ÷ baseline**
- **Settled after** — seconds after the event until the spread held at or
  below 1.5× baseline (or baseline + ½ pip, whichever is larger) for 30
  consecutive seconds;
  "+0s" = it never really moved, "not in data" = not settled within an hour
- **Stay out ≈** on the card = the slowest settle across the rows

### Units & settings
- **Pips / price** (default): FX in pips (JPY pairs handled), everything else
  as a price difference (US30 1.87, BTCUSD 26.6, XAUUSD 0.24). **Points**:
  raw broker points everywhere.
- **GMT / Local** display; data and the time-window boxes are always GMT.
- Auto-refresh every 10 s, spike threshold, minimum news importance.

### WebView2 / VPS note
The window is drawn by Microsoft Edge WebView2, built into Windows 10/11.
Some Windows Server VPS images don't have it; the app then says so and opens
the dashboard in your browser at `http://127.0.0.1:8787` instead, with a small
"click OK to stop" box. To get the desktop window there, install the free
Evergreen WebView2 Runtime: https://go.microsoft.com/fwlink/p/?LinkId=2124703

Command-line options: `--browser` (always use browser mode), `--no-browser`,
`--port N` (browser-mode port), `--debug` (WebView2 dev tools). Nothing is
exposed to the network: the window talks to a server bound to 127.0.0.1 on a
random free port. Log file: `%LOCALAPPDATA%\SpreadSentinel\dashboard.log`.

---

## Rebuilding the app

Source is in `app\` (Go + WebView2, no C compiler needed). Install Go 1.26+
from https://go.dev/dl/, then in PowerShell:

    cd app
    .\build.ps1

This writes a fresh `SpreadDashboard.exe` next to this README. The page is
`app\assets\index.html`; `app\data.go` reads the EA files, `app\api.go`
computes the numbers, `app\desktop_windows.go` is the native window.

---

## Notes & known caveats

- **Disk usage**: with *All broker instruments* expect roughly 30–100 MB per
  terminal per day (busy exotics and crypto change spread almost every
  second; quiet instruments write only heartbeats). Files rotate daily
  (`spreads_YYYYMMDD.csv`); delete old days whenever you like. Use the skip
  list (e.g. `Shares,Stocks`) to slim it down.
- **Calendar timezone**: if event markers look shifted by exactly your
  broker's GMT offset, set the EA input *"Calendar times are server time"* to
  `false`.
- **Weekends / closed markets** show as gaps: v1.30 only writes while an
  instrument is quoting. The Friday close, Sunday open and daily rollover
  widening are all captured.
- Data folders still written by EA v1.20 (a row every second) load fine;
  their rows are read with a 60-second hold instead of v1.30's 7 minutes.
- The CSVs are plain text (`epoch_gmt,symbol,spread_points`) and import
  straight into Excel or Python.
