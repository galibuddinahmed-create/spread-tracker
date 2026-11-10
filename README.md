# Spread Sentinel — EA + Dashboard User Guide (EA v1.31, Dashboard v4.0)

Two components that work together:

1. **SpreadSentinel.mq5** (`MT5 EA\` folder) — an EA you attach to ONE chart
   in each MT5 terminal. It records the spread of every instrument the broker
   offers (or a list you choose) and logs MT5 economic-calendar events.
2. **SpreadDashboard.exe** — a native Windows desktop app (one file, nothing to
   install). It reads the data from EVERY terminal on the machine at once and
   shows charts, statistics, broker comparisons and news-impact analysis.

What is in this folder:

| | |
|---|---|
| `SpreadDashboard.exe` | The app. Double-click to open. |
| `config.json` | The app's settings and your watchlist. Keep it next to the exe. |
| `MT5 EA\` | The EA for MetaTrader 5 (`.ex5` to use, `.mq5` source). |
| `source\` | Source code, only needed to change or rebuild the app. |
| `README.md` | This guide. |

On GitHub the code is in the repository and the ready-to-run
`SpreadDashboard.exe` and `SpreadSentinel.ex5` are on the
[Releases](../../releases/latest) page.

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
   status, backfill progress and the output folder. Every 30 s the EA also
   updates `alive.txt` (v1.31+), so the dashboard knows it is running even
   when every market is closed. If "Connection: OFFLINE"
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
2. It opens in its own window, finds the Common folder and shows your data.
   Opening it again while it is running brings the window to the front. It is
   a native Windows app (C# / WPF with the Windows 11 look, light or dark
   following Windows) with no browser or web engine inside; the .NET runtime is
   built into the exe, so nothing needs to be installed, including on a VPS.
3. Portable-mode terminals or a different folder: **Settings → Data folder →
   Browse…**. Picking a single terminal's folder is fine — the app corrects it
   to the `SpreadSentinel` folder above it.
4. Your watchlist and settings are kept in `config.json` next to the exe.

The app learns what is *usual* for every instrument from the days you have
recorded: it summarizes each past day once (in the background, cached in
`%LOCALAPPDATA%\SpreadSentinel\cache-v2`), so the first start after a lot of new
data takes a few seconds and everything after is instant.

### Overview
One terminal at a time (switch at the top right — the dot is green while the
EA is recording). A one-line headline says what matters right now, e.g.
*"2 instruments are wider than usual in your watchlist: XAUUSD ×3.3, US30
×2.3"* and when the next release is.

The table has one row per instrument:
- **Now** — the current spread
- **Usual now** — its usual spread *at this hour of the day*, learned from the
  last 5 trading days (so normal rollover widening is not flagged)
- **Status** — *normal*, **×1.8 usual** (amber) or **×3.2 usual** (red);
  *closed* when the instrument isn't quoting
- **Last 12 h** — a small chart of the recent spread
- **Peak today** — the highest spread today and when

Filter with **Watchlist** (star any instrument), **All** or the broker's
categories, search by name, sort by *Unusual first*, *Name* or *Biggest peak
today*. Click a row for the details.

### Instrument details
Click a row and its details open in a pane beside the list (drag the divider
to resize; ↑ ↓ step through rows, **Esc** closes, **S** stars). While the pane
is open the list shows the essential columns only:
- **Now** at every terminal that has it, each against its usual spread
- **Last 24 hours** chart with every terminal overlaid and the releases that
  affect it marked; ‹ › step back through past days
- **Usual spread by hour** — the typical spread for each hour of the day (dark)
  and its busy moments (light), with the cheapest stretch of the day named
- **Brokers** — now, today's average, the 5-day average, the worst 5% and
  today's peak per terminal; the cheapest is marked
- **After news** — how fast this instrument's spread settles after releases
  (*"usually back to normal 1m 48s after a release, after widening about
  ×11"*) and the recent releases one by one

### News
- **Coming up** (next 48 hours) — each release with what to expect, learned
  from earlier releases of the same event (or similar news in that currency):
  *"usually settles in 2m 06s, widening ×11"*, and which of your watchlist
  instruments it affects
- **Past releases** — how long spreads took to settle (median, and the
  slowest), the biggest widening; click one to see every instrument and
  terminal

An instrument is affected when the release's currency is its base or profit
currency (EURUSD and GER40 react to EUR news; US30, XAUUSD and BTCUSD to USD).
*Settled* = the spread held at or below 1.5× its level before the release (or
½ pip above it, whichever is larger) for 30 seconds.

### Compare
What your watchlist (or every instrument two terminals share) costs at each
terminal: the **average**, **typical** (median) or **worst 5%** spread over
the last days or today. The lowest per row gets a green dot, the others show
how much more they cost (+36%), and the last row counts where each terminal
is cheapest. Values are converted to pips/price first, so terminals that
quote an instrument with different decimals still compare correctly.

### Settings
Data folder · spreads in **pips & price** (FX in pips, everything else as a
price difference: US30 1.87, BTCUSD 26.6) or raw **points** · **local** or
**GMT** times · **System / Light / Dark** appearance · how many trading days
"usual" is learned from (3–20) · news importance (medium & high, or high
only).

Keyboard: **F5** rescan · **/** search · **↑ ↓** step through instruments ·
**S** star · **Esc** close.

Log file: `%LOCALAPPDATA%\SpreadSentinel\dashboard.log`. The app only reads
files; it opens no network connections.

---

## Rebuilding the app

The app's source is in `source\SpreadDashboard\` (C# / WPF on .NET 10). Install
the .NET 10 SDK from https://dotnet.microsoft.com/download, then in PowerShell:

    cd source\SpreadDashboard
    dotnet publish -c Release -o publish

This produces one self-contained `publish\SpreadDashboard.exe` (the .NET
runtime is inside it); copy it over the one at the top of this folder. Layout:
`Engine\Data.cs` reads the EA files, `Engine\Summaries.cs` builds the per-day
summaries, `Engine\Queries.cs` answers each screen, `Views\` holds the screens
and `Controls\Charts.cs` draws the charts.

`source\old-web-version\` holds the previous dashboard (a WebView2 /
browser-engine version). It is no longer used and can be deleted.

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
