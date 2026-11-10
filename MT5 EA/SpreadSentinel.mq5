//+------------------------------------------------------------------+
//|                                               SpreadSentinel.mq5 |
//|  Multi-symbol spread recorder + news-event logger                |
//|                                                                  |
//|  Attach to ONE chart (any symbol, any timeframe). It records the |
//|  spread of every tracked instrument and logs MT5 economic-       |
//|  calendar events, writing both to the shared Common Files folder |
//|  so SpreadDashboard.exe can read every terminal on this machine. |
//|                                                                  |
//|  Output (per terminal/account):                                  |
//|    Common\Files\SpreadSentinel\<Broker>_<Login>\                 |
//|        info.csv               broker / account / server / format |
//|        symbols.csv            core,resolved,digits,point,pip_pts,|
//|                               category,base,profit,description   |
//|        spreads_YYYYMMDD.csv   epoch_gmt,symbol,spread_points     |
//|        events_YYYYMMDD.csv    epoch_gmt,currency,importance,name |
//|                                                                  |
//|  Version 1.31                                                    |
//|   - alive.txt heartbeat every 30 s, so the dashboard can tell a  |
//|     stopped EA from closed markets.                              |
//|  Version 1.30                                                    |
//|   - Track every instrument the broker offers (or Market Watch).  |
//|   - Spread rows are written when a spread CHANGES, plus a        |
//|     heartbeat every 5 min while the instrument is quoting. Each  |
//|     row holds until the next row of that symbol (at most         |
//|     step_cap seconds), so 1-second resolution is kept at a       |
//|     fraction of the file size.                                   |
//|   - Backfill runs in the background: live recording starts at    |
//|     once. Today is rebuilt first, then older days (written to    |
//|     .part files and renamed when complete).                      |
//|  Version 1.20                                                    |
//|   - Backfill from broker tick history with auto-DST detection.   |
//+------------------------------------------------------------------+
#property copyright "Galib / Claude"
#property version   "1.31"
#property strict

//--- track modes (values 0-2 unchanged from v1.20 so saved inputs keep working)
enum ENUM_TRACK_MODE
  {
   TRACK_MAJORS_7 = 0,   // 7 USD majors
   TRACK_ALL_28   = 1,   // All 28 major crosses
   TRACK_CUSTOM   = 2,   // Custom list (input below)
   TRACK_ALL      = 3,   // All broker instruments
   TRACK_WATCH    = 4    // Instruments in Market Watch
  };

enum ENUM_MIN_IMPORTANCE
  {
   IMP_LOW      = 1,     // Low and above
   IMP_MODERATE = 2,     // Moderate and above
   IMP_HIGH     = 3      // High only
  };

//--- inputs ---------------------------------------------------------
input group "=== Tracking ==="
input ENUM_TRACK_MODE   InpTrackMode          = TRACK_ALL;      // Instruments to track
input string            InpExclude            = "";             // Skip names/groups containing (comma list, e.g. Shares,Stocks)
input int               InpMaxSymbols         = 1000;           // Max instruments (All / Market Watch modes)
input bool              InpIncludeGold        = false;          // Also track XAUUSD (7 / 28 / custom modes)
input string            InpCustomSymbols      = "";             // Custom list (comma separated, core names)
input int               InpSampleMs           = 1000;           // Sampling interval, ms (min 250)

input group "=== News calendar ==="
input bool              InpUseCalendar        = true;           // Log economic calendar events
input ENUM_MIN_IMPORTANCE InpMinImportance    = IMP_MODERATE;   // Minimum importance to log
input int               InpCalendarRefreshMin = 15;             // Calendar refresh, minutes
input bool              InpCalendarIsServerTime = true;         // Calendar times are server time (convert to GMT)

input group "=== Backfill (tick history) ==="
input int               InpBackfillDays       = 3;               // Days to backfill from tick history (0 = off)
input bool              InpBackfillRebuild    = false;           // Rebuild past days even if file exists
input bool              InpAutoDst            = true;            // Auto-detect historical server-GMT offset (DST)

input group "=== Output / panel ==="
input string            InpSourceTag          = "";             // Folder name override (blank = Broker_Login)
input bool              InpShowPanel          = true;           // Show on-chart status panel
input int               InpPanelX             = 10;             // Panel X offset
input int               InpPanelY             = 20;             // Panel Y offset

//--- constants ------------------------------------------------------
#define APP_TAG       "SpreadSentinel"
#define EA_VERSION    "1.31"
#define PANEL_PREFIX  "SSNT_"
#define HEARTBEAT_SEC 300            // re-write an unchanged spread this often while quoting
#define STEP_CAP_SEC  420            // a row is valid for at most this long (heartbeat + slack)

string g_majors8cur[8] = {"EUR","GBP","AUD","NZD","USD","CAD","CHF","JPY"};

// currency / metal codes used to recognise FX-style names (EURUSDm -> EURUSD)
string g_ccyCodes[] =
  {
   "EUR","GBP","AUD","NZD","USD","CAD","CHF","JPY","SGD","HKD","NOK","SEK","DKK",
   "PLN","HUF","CZK","TRY","ZAR","MXN","CNH","CNY","RUB","ILS","THB","INR","BRL",
   "KRW","TWD","XAU","XAG","XPT","XPD"
  };

string g_majors7[7] =
  {"EURUSD","GBPUSD","AUDUSD","NZDUSD","USDCHF","USDCAD","USDJPY"};

string g_all28[28] =
  {
   "EURUSD","EURGBP","EURAUD","EURNZD","EURCAD","EURCHF","EURJPY",
   "GBPUSD","GBPAUD","GBPNZD","GBPCAD","GBPCHF","GBPJPY",
   "AUDUSD","AUDNZD","AUDCAD","AUDCHF","AUDJPY",
   "NZDUSD","NZDCAD","NZDCHF","NZDJPY",
   "USDCAD","USDCHF","USDJPY",
   "CADCHF","CADJPY","CHFJPY"
  };

//--- tracked instruments (parallel arrays) ----------------------------
string   g_core[];                   // clean name used in the files (EURUSD)
string   g_resolved[];               // broker name (EURUSD.r etc.)
string   g_category[];               // broker group path (Forex/Majors)
string   g_base[];                   // base currency
string   g_profit[];                 // profit currency
string   g_desc[];                   // broker description
int      g_pipPoints[];              // points per pip
long     g_lastSp[];                 // last written spread (-1 = none yet in this file)
long     g_lastRowT[];               // GMT time of last written row
int      g_symCount        = 0;
string   g_excl[];                   // exclusion patterns (upper case)
string   g_calCcy[];                 // currencies whose calendar events are logged

string   g_folder          = "";     // SpreadSentinel\Broker_Login
int      g_spreadHandle    = INVALID_HANDLE;
string   g_spreadDay       = "";     // YYYYMMDD currently open for live rows
long     g_rowsWritten     = 0;
datetime g_lastWriteGMT    = 0;
datetime g_liveStartGMT    = 0;      // live recording start; today's backfill stops here

bool     g_calendarOK      = false;
int      g_eventsLogged    = 0;
datetime g_lastCalRefresh  = 0;
string   g_calStatus       = "disabled";

bool     g_wasConnected    = true;

//--- backfill state -------------------------------------------------
#define BF_CHUNK_SEC   14400         // 4-hour tick chunks
#define BF_MAX_RETRY   3
#define BF_BUDGET_MS   350           // max work per timer tick

struct BFJob
  {
   int      sym;                     // index into the symbol arrays
   datetime dayStart;                // GMT 00:00 of the day
  };

BFJob    g_bfJobs[];
int      g_bfTotal         = 0;
int      g_bfIndex         = 0;
int      g_bfChunk         = 0;
int      g_bfRetries       = 0;
bool     g_bfActive        = false;
bool     g_bfJobFresh      = true;
int      g_bfHandle        = INVALID_HANDLE;   // past-day .part file being written
datetime g_bfFileDay       = 0;                // GMT day of g_bfHandle
long     g_bfRows          = 0;
string   g_bfStatus        = "off";
long     g_tzOffset        = 0;      // server time - GMT, seconds (current)
int      g_bfSec[86400];             // per-second max spread for current job

//--- per-week historical offset cache (auto-DST)
datetime g_wkFriday[];               // 00:00 GMT of the week's Friday
long     g_wkOffset[];               // detected server-GMT offset for that week
int      g_wkCount         = 0;
string   g_dstProbe        = "";     // symbol used for week-close detection

//+------------------------------------------------------------------+
//| Helpers                                                          |
//+------------------------------------------------------------------+
string Sanitize(const string s)
  {
   string out = s;
   string bad = "\\/:*?\"<>| ,";
   for(int i = 0; i < StringLen(bad); i++)
      StringReplace(out, StringSubstr(bad, i, 1), "_");
   return out;
  }

string CsvText(const string s)
  {
   string out = s;
   StringReplace(out, ",", ";");
   StringReplace(out, "\r", " ");
   StringReplace(out, "\n", " ");
   return out;
  }

string DayStringGMT(datetime t)
  {
   string d = TimeToString(t, TIME_DATE);   // yyyy.mm.dd
   StringReplace(d, ".", "");
   return d;                                 // yyyymmdd
  }

bool IsUpper(const ushort c) { return c >= 'A' && c <= 'Z'; }
bool IsLower(const ushort c) { return c >= 'a' && c <= 'z'; }
bool IsDigit(const ushort c) { return c >= '0' && c <= '9'; }

bool IsCcyCode(const string c)
  {
   for(int i = 0; i < ArraySize(g_ccyCodes); i++)
      if(g_ccyCodes[i] == c) return true;
   return false;
  }

// Clean, broker-neutral name so the same instrument lines up across brokers:
// EURUSD.r / EURUSDm / _EURUSD -> EURUSD, US30.cash -> US30, USOILm -> USOIL
string CoreName(const string name)
  {
   string s = name;
   while(StringLen(s) > 1)
     {
      ushort c = StringGetCharacter(s, 0);
      if(IsUpper(c) || IsLower(c) || IsDigit(c)) break;
      s = StringSubstr(s, 1);                       // #AAPL, _EURUSD
     }
   string up = s;
   StringToUpper(up);
   if(StringLen(up) >= 6 && IsCcyCode(StringSubstr(up, 0, 3)) && IsCcyCode(StringSubstr(up, 3, 3)))
      if(StringLen(s) == 6 || !IsUpper(StringGetCharacter(s, 6)))
         return StringSubstr(up, 0, 6);

   for(int i = 1; i < StringLen(s); i++)
     {
      ushort c = StringGetCharacter(s, i);
      if(c == '.' || c == '_') { s = StringSubstr(s, 0, i); break; }
     }
   int n = StringLen(s);
   if(n >= 3 && IsLower(StringGetCharacter(s, n - 1)))
     {
      ushort prev = StringGetCharacter(s, n - 2);
      bool bodyUpper = true;
      for(int i = 0; i < n - 1; i++) if(IsLower(StringGetCharacter(s, i))) { bodyUpper = false; break; }
      if(bodyUpper && (IsUpper(prev) || IsDigit(prev)))
         s = StringSubstr(s, 0, n - 1);             // single lower-case broker suffix
     }
   return s;
  }

bool CoreTaken(const string core)
  {
   for(int i = 0; i < g_symCount; i++) if(g_core[i] == core) return true;
   return false;
  }

bool ResolvedTaken(const string res)
  {
   for(int i = 0; i < g_symCount; i++) if(g_resolved[i] == res) return true;
   return false;
  }

// Resolve a core name like EURUSD to the broker symbol (suffix/prefix aware)
string ResolveSymbol(const string core)
  {
   if(SymbolSelect(core, true))
      return core;                           // exact match exists

   string best = "";
   int bestLen = 1000;
   int total = SymbolsTotal(false);
   for(int i = 0; i < total; i++)
     {
      string name = SymbolName(i, false);
      string upper = name;
      StringToUpper(upper);
      if(StringFind(upper, core) >= 0)
        {
         int len = StringLen(name);
         if(len < bestLen)                    // shortest match wins
           {
            best = name;
            bestLen = len;
           }
        }
     }
   if(best != "" && SymbolSelect(best, true))
      return best;
   return "";
  }

string SymbolCategory(const string sym)
  {
   string path = SymbolInfoString(sym, SYMBOL_PATH);
   StringReplace(path, "\\", "/");
   int cut = -1;
   for(int i = StringLen(path) - 1; i >= 0; i--)
      if(StringGetCharacter(path, i) == '/') { cut = i; break; }
   string cat = (cut > 0) ? StringSubstr(path, 0, cut) : "";
   if(cat == "")
     {
      ENUM_SYMBOL_CALC_MODE m = (ENUM_SYMBOL_CALC_MODE)SymbolInfoInteger(sym, SYMBOL_TRADE_CALC_MODE);
      if(m == SYMBOL_CALC_MODE_FOREX || m == SYMBOL_CALC_MODE_FOREX_NO_LEVERAGE) cat = "Forex";
      else if(m == SYMBOL_CALC_MODE_CFD || m == SYMBOL_CALC_MODE_CFDINDEX ||
              m == SYMBOL_CALC_MODE_CFDLEVERAGE)                                cat = "CFD";
      else                                                                      cat = "Other";
     }
   return CsvText(cat);
  }

bool Excluded(const string sym)
  {
   if(ArraySize(g_excl) == 0) return false;
   string hay = sym + " " + SymbolInfoString(sym, SYMBOL_PATH);
   StringToUpper(hay);
   for(int i = 0; i < ArraySize(g_excl); i++)
      if(StringFind(hay, g_excl[i]) >= 0) return true;
   return false;
  }

void AddSymbol(const string core, const string res)
  {
   int i = g_symCount;
   ArrayResize(g_core, i + 1, 64);     ArrayResize(g_resolved, i + 1, 64);
   ArrayResize(g_category, i + 1, 64); ArrayResize(g_base, i + 1, 64);
   ArrayResize(g_profit, i + 1, 64);   ArrayResize(g_desc, i + 1, 64);
   ArrayResize(g_pipPoints, i + 1, 64); ArrayResize(g_lastSp, i + 1, 64);
   ArrayResize(g_lastRowT, i + 1, 64);

   int digits      = (int)SymbolInfoInteger(res, SYMBOL_DIGITS);
   g_core[i]       = core;
   g_resolved[i]   = res;
   g_category[i]   = SymbolCategory(res);
   g_base[i]       = SymbolInfoString(res, SYMBOL_CURRENCY_BASE);
   g_profit[i]     = SymbolInfoString(res, SYMBOL_CURRENCY_PROFIT);
   g_desc[i]       = CsvText(SymbolInfoString(res, SYMBOL_DESCRIPTION));
   g_pipPoints[i]  = (digits == 3 || digits == 5) ? 10 : 1;
   g_lastSp[i]     = -1;
   g_lastRowT[i]   = 0;
   g_symCount++;
  }

//+------------------------------------------------------------------+
//| Build the tracked-symbol list                                    |
//+------------------------------------------------------------------+
void BuildFromList(string &wanted[])
  {
   for(int i = 0; i < ArraySize(wanted); i++)
     {
      if(CoreTaken(wanted[i])) continue;         // ALL_28 shares pairs with majors
      string res = ResolveSymbol(wanted[i]);
      if(res == "")
        {
         PrintFormat("%s: symbol %s NOT found at this broker - skipped", APP_TAG, wanted[i]);
         continue;
        }
      AddSymbol(wanted[i], res);
     }
  }

void BuildFromBroker(const bool marketWatchOnly)
  {
   int total = SymbolsTotal(marketWatchOnly);
   int skipped = 0;
   for(int i = 0; i < total; i++)
     {
      string name = SymbolName(i, marketWatchOnly);
      if(name == "" || ResolvedTaken(name)) continue;
      if(SymbolInfoInteger(name, SYMBOL_CUSTOM)) { skipped++; continue; }
      if((ENUM_SYMBOL_TRADE_MODE)SymbolInfoInteger(name, SYMBOL_TRADE_MODE) == SYMBOL_TRADE_MODE_DISABLED)
        { skipped++; continue; }
      if(Excluded(name)) { skipped++; continue; }
      if(g_symCount >= MathMax(1, InpMaxSymbols))
        {
         PrintFormat("%s: instrument limit %d reached - raise 'Max instruments' to track the rest",
                     APP_TAG, InpMaxSymbols);
         break;
        }
      if(!marketWatchOnly && !SymbolSelect(name, true)) { skipped++; continue; }

      string core = CoreName(name);
      if(core == "" || CoreTaken(core)) core = Sanitize(name);
      if(CoreTaken(core)) core = core + "_" + (string)i;
      AddSymbol(core, name);
     }
   if(skipped > 0)
      PrintFormat("%s: %d instruments skipped (custom, trading disabled or excluded)", APP_TAG, skipped);
  }

bool BuildSymbolList()
  {
   g_symCount = 0;

   string parts[];
   int k = StringSplit(InpExclude, ',', parts);
   ArrayResize(g_excl, 0);
   for(int i = 0; i < k; i++)
     {
      string s = parts[i];
      StringTrimLeft(s); StringTrimRight(s); StringToUpper(s);
      if(s == "") continue;
      int n = ArraySize(g_excl);
      ArrayResize(g_excl, n + 1);
      g_excl[n] = s;
     }

   if(InpTrackMode == TRACK_ALL || InpTrackMode == TRACK_WATCH)
      BuildFromBroker(InpTrackMode == TRACK_WATCH);
   else
     {
      string wanted[];
      if(InpTrackMode == TRACK_MAJORS_7)
        {
         ArrayResize(wanted, 7);
         for(int i = 0; i < 7; i++) wanted[i] = g_majors7[i];
        }
      else if(InpTrackMode == TRACK_ALL_28)
        {
         ArrayResize(wanted, 28);
         for(int i = 0; i < 28; i++) wanted[i] = g_all28[i];
        }
      else
        {
         string cp[];
         int m = StringSplit(InpCustomSymbols, ',', cp);
         for(int i = 0; i < m; i++)
           {
            string s = cp[i];
            StringTrimLeft(s); StringTrimRight(s); StringToUpper(s);
            if(StringLen(s) < 3) continue;
            int n = ArraySize(wanted);
            ArrayResize(wanted, n + 1);
            wanted[n] = s;
           }
        }
      if(InpIncludeGold)
        {
         int n = ArraySize(wanted);
         ArrayResize(wanted, n + 1);
         wanted[n] = "XAUUSD";
        }
      BuildFromList(wanted);
     }

   // calendar currencies: the majors plus every currency a tracked instrument uses
   ArrayResize(g_calCcy, 0);
   for(int i = 0; i < 8; i++) AddCalCurrency(g_majors8cur[i]);
   for(int i = 0; i < g_symCount; i++)
     {
      AddCalCurrency(g_base[i]);
      AddCalCurrency(g_profit[i]);
     }

   PrintFormat("%s: tracking %d instruments", APP_TAG, g_symCount);
   return (g_symCount > 0);
  }

void AddCalCurrency(const string c)
  {
   if(StringLen(c) != 3) return;
   for(int i = 0; i < ArraySize(g_calCcy); i++) if(g_calCcy[i] == c) return;
   int n = ArraySize(g_calCcy);
   ArrayResize(g_calCcy, n + 1);
   g_calCcy[n] = c;
  }

string ModeText()
  {
   string mode = (InpTrackMode == TRACK_MAJORS_7 ? "7 majors"  :
                  InpTrackMode == TRACK_ALL_28   ? "28 crosses" :
                  InpTrackMode == TRACK_CUSTOM   ? "custom"     :
                  InpTrackMode == TRACK_ALL      ? "all broker" : "market watch");
   if(InpIncludeGold && InpTrackMode <= TRACK_CUSTOM) mode += " +XAU";
   return mode;
  }

//+------------------------------------------------------------------+
//| Static output files (info.csv / symbols.csv)                     |
//+------------------------------------------------------------------+
bool WriteStaticFiles()
  {
   string broker = AccountInfoString(ACCOUNT_COMPANY);
   long   login  = AccountInfoInteger(ACCOUNT_LOGIN);
   string server = AccountInfoString(ACCOUNT_SERVER);

   string tag = (InpSourceTag != "") ? Sanitize(InpSourceTag)
                                     : Sanitize(broker) + "_" + (string)login;
   g_folder = APP_TAG + "\\" + tag;

   int h = FileOpen(g_folder + "\\info.csv",
                    FILE_WRITE | FILE_TXT | FILE_ANSI | FILE_COMMON);
   if(h == INVALID_HANDLE)
     {
      PrintFormat("%s: cannot create info.csv in Common folder (err %d)", APP_TAG, GetLastError());
      return false;
     }
   FileWriteString(h, "key,value\n");
   FileWriteString(h, "broker,"     + CsvText(broker) + "\n");
   FileWriteString(h, "account,"    + (string)login + "\n");
   FileWriteString(h, "server,"     + CsvText(server) + "\n");
   FileWriteString(h, "ea_version," + EA_VERSION + "\n");
   FileWriteString(h, "mode,"       + ModeText() + "\n");
   FileWriteString(h, "format,steps\n");
   FileWriteString(h, "step_cap,"   + (string)STEP_CAP_SEC + "\n");
   FileClose(h);

   h = FileOpen(g_folder + "\\symbols.csv",
                FILE_WRITE | FILE_TXT | FILE_ANSI | FILE_COMMON);
   if(h == INVALID_HANDLE) return false;
   FileWriteString(h, "core,resolved,digits,point,pip_points,category,base,profit,description\n");
   string block = "";
   for(int i = 0; i < g_symCount; i++)
     {
      int    digits = (int)SymbolInfoInteger(g_resolved[i], SYMBOL_DIGITS);
      double point  = SymbolInfoDouble(g_resolved[i], SYMBOL_POINT);
      block += StringFormat("%s,%s,%d,%s,%d,%s,%s,%s,%s\n",
                            g_core[i], g_resolved[i], digits,
                            DoubleToString(point, digits), g_pipPoints[i],
                            g_category[i], g_base[i], g_profit[i], g_desc[i]);
     }
   FileWriteString(h, block);
   FileClose(h);
   return true;
  }

//+------------------------------------------------------------------+
//| Live spread file (daily rotation, kept open with shared read)    |
//+------------------------------------------------------------------+
bool OpenSpreadFile(const string day, const bool truncate)
  {
   if(g_spreadHandle != INVALID_HANDLE)
     {
      FileClose(g_spreadHandle);
      g_spreadHandle = INVALID_HANDLE;
     }
   string path = g_folder + "\\spreads_" + day + ".csv";
   bool fresh = truncate || !FileIsExist(path, FILE_COMMON);

   int flags = FILE_WRITE | FILE_TXT | FILE_ANSI | FILE_SHARE_READ | FILE_COMMON;
   if(!truncate) flags |= FILE_READ;               // READ|WRITE opens without truncating
   g_spreadHandle = FileOpen(path, flags);
   if(g_spreadHandle == INVALID_HANDLE)
     {
      PrintFormat("%s: cannot open %s (err %d)", APP_TAG, path, GetLastError());
      return false;
     }
   FileSeek(g_spreadHandle, 0, SEEK_END);
   if(fresh)
      FileWriteString(g_spreadHandle, "epoch_gmt,symbol,spread_points\n");
   g_spreadDay = day;
   // every instrument gets a fresh first row in a new file
   for(int i = 0; i < g_symCount; i++) { g_lastSp[i] = -1; g_lastRowT[i] = 0; }
   PrintFormat("%s: writing %s", APP_TAG, path);
   return true;
  }

// Is the instrument quoting? (last quote within the heartbeat window)
bool Quoting(const string sym)
  {
   long q = SymbolInfoInteger(sym, SYMBOL_TIME);    // server time of last quote
   return q > 0 && (long)TimeTradeServer() - q <= HEARTBEAT_SEC;
  }

//+------------------------------------------------------------------+
//| One sampling pass: write changed spreads (+ heartbeats)          |
//+------------------------------------------------------------------+
void SampleSpreads()
  {
   if(!TerminalInfoInteger(TERMINAL_CONNECTED))
     {
      if(g_wasConnected)
         PrintFormat("%s: terminal disconnected - sampling paused", APP_TAG);
      g_wasConnected = false;
      return;
     }
   if(!g_wasConnected)
     {
      PrintFormat("%s: connection restored - sampling resumed", APP_TAG);
      g_wasConnected = true;
     }

   datetime now = TimeGMT();
   string day = DayStringGMT(now);
   if(day != g_spreadDay)
      if(!OpenSpreadFile(day, false))
         return;
   if(g_spreadHandle == INVALID_HANDLE) return;

   string block = "";
   int rows = 0, inBlock = 0;
   for(int i = 0; i < g_symCount; i++)
     {
      long sp = SymbolInfoInteger(g_resolved[i], SYMBOL_SPREAD);
      bool write;
      if(g_lastSp[i] < 0)                          // first row in this file
         write = Quoting(g_resolved[i]);
      else if(sp != g_lastSp[i])                   // spread changed
         write = true;
      else                                         // unchanged: heartbeat while quoting
         write = ((long)now - g_lastRowT[i] >= HEARTBEAT_SEC) && Quoting(g_resolved[i]);
      if(!write) continue;

      block += StringFormat("%I64d,%s,%I64d\n", (long)now, g_core[i], sp);
      g_lastSp[i]   = sp;
      g_lastRowT[i] = (long)now;
      rows++;
      if(++inBlock >= 2000)
        {
         FileWriteString(g_spreadHandle, block);
         block = "";
         inBlock = 0;
        }
     }
   if(block != "") FileWriteString(g_spreadHandle, block);
   if(rows > 0)
     {
      FileFlush(g_spreadHandle);
      g_rowsWritten += rows;
     }
   g_lastWriteGMT = now;
  }

//+------------------------------------------------------------------+
//| Calendar                                                         |
//+------------------------------------------------------------------+
bool CurrencyTracked(const string cur)
  {
   for(int i = 0; i < ArraySize(g_calCcy); i++)
      if(cur == g_calCcy[i]) return true;
   return false;
  }

void RefreshCalendar()
  {
   if(!InpUseCalendar) return;

   datetime srvNow = TimeTradeServer();
   datetime from   = srvNow - (datetime)((MathMax(1, InpBackfillDays) + 1) * 86400);
   datetime to     = srvNow + 2 * 86400;   // +2 days ahead

   MqlCalendarValue values[];
   ResetLastError();
   if(!CalendarValueHistory(values, from, to))
     {
      int err = GetLastError();
      if(g_calStatus != "unavailable")
         PrintFormat("%s: calendar unavailable at this broker (err %d) - news logging off", APP_TAG, err);
      g_calStatus = "unavailable";
      g_calendarOK = false;
      return;
     }

   long offset = (long)(InpCalendarIsServerTime ? (TimeTradeServer() - TimeGMT()) : 0);

   // collect into per-day buckets keyed by GMT day string
   string days[];  string bodies[];  int dayCount = 0;
   int total = ArraySize(values);
   int logged = 0;

   for(int i = 0; i < total; i++)
     {
      MqlCalendarEvent ev;
      if(!CalendarEventById(values[i].event_id, ev)) continue;
      if((int)ev.importance < (int)InpMinImportance) continue;

      MqlCalendarCountry country;
      if(!CalendarCountryById(ev.country_id, country)) continue;
      if(!CurrencyTracked(country.currency)) continue;

      datetime tGMT = (datetime)((long)values[i].time - offset);
      string day = DayStringGMT(tGMT);

      int slot = -1;
      for(int d = 0; d < dayCount; d++) if(days[d] == day) { slot = d; break; }
      if(slot < 0)
        {
         ArrayResize(days,   dayCount + 1);
         ArrayResize(bodies, dayCount + 1);
         slot = dayCount++;
         days[slot] = day;
         bodies[slot] = "epoch_gmt,currency,importance,name\n";
        }

      bodies[slot] += StringFormat("%I64d,%s,%d,%s\n",
                                   (long)tGMT, country.currency,
                                   (int)ev.importance, CsvText(ev.name));
      logged++;
     }

   for(int d = 0; d < dayCount; d++)
     {
      int h = FileOpen(g_folder + "\\events_" + days[d] + ".csv",
                       FILE_WRITE | FILE_TXT | FILE_ANSI |
                       FILE_SHARE_READ | FILE_COMMON);
      if(h == INVALID_HANDLE) continue;
      FileWriteString(h, bodies[d]);
      FileClose(h);
     }

   g_calendarOK   = true;
   g_calStatus    = "ok";
   g_eventsLogged = logged;
   g_lastCalRefresh = TimeGMT();
  }

//+------------------------------------------------------------------+
//| Auto-DST: per-week server-GMT offset from the Friday NY close    |
//|                                                                  |
//| The FX week always ends Friday 17:00 New York. US DST rules are  |
//| deterministic (2nd Sunday of March -> 1st Sunday of November),   |
//| so the true UTC of every historical close is computable. The     |
//| last tick before the weekend gap gives the server's timestamp    |
//| of that same moment; the difference, snapped to a whole hour,    |
//| is that week's server-GMT offset.                                |
//+------------------------------------------------------------------+
#define WK_UNKNOWN  LONG_MIN

// 00:00 GMT of the Friday that closes the week containing dayStart
datetime FridayOfWeek(const datetime dayStart)
  {
   long epochDay = (long)dayStart / 86400;
   int  dow      = (int)((epochDay + 4) % 7);     // 0=Sun .. 6=Sat
   if(dow == 6)
      return dayStart - 86400;                    // Saturday: week just closed
   return dayStart + (datetime)((5 - dow) * 86400);
  }

// Is US daylight saving active on this (Friday) date?
bool IsUsDst(const datetime t)
  {
   MqlDateTime st;
   TimeToStruct(t, st);
   if(st.mon > 3 && st.mon < 11)  return true;
   if(st.mon < 3 || st.mon > 11)  return false;

   MqlDateTime f;
   ZeroMemory(f);
   f.year = st.year;
   f.mon  = st.mon;
   f.day  = 1;
   datetime first = StructToTime(f);
   TimeToStruct(first, f);                        // fills day_of_week
   int firstSunday = 1 + ((7 - f.day_of_week) % 7);

   if(st.mon == 3)
      return st.day >= firstSunday + 7;           // from 2nd Sunday of March
   return st.day < firstSunday;                   // until 1st Sunday of November
  }

// Measure the offset for the week ending fridayStart; WK_UNKNOWN on failure
long DetectWeekOffset(const datetime fridayStart)
  {
   long trueClose = (long)fridayStart + (IsUsDst(fridayStart) ? 21 : 22) * 3600;

   if(trueClose >= (long)TimeGMT())
      return g_tzOffset;                          // current week: offset is live

   MqlTick ticks[];
   ResetLastError();
   int n = CopyTicksRange(g_dstProbe, ticks, COPY_TICKS_INFO,
                          (ulong)(trueClose + g_tzOffset - 6 * 3600) * 1000,
                          (ulong)(trueClose + g_tzOffset + 6 * 3600) * 1000);
   if(n <= 0)
      return WK_UNKNOWN;                          // tick history doesn't reach

   long lastSrv  = (long)(ticks[n - 1].time_msc / 1000);   // last tick = close
   long raw      = lastSrv - trueClose;
   long snapped  = (long)MathRound((double)raw / 3600.0) * 3600;

   if(MathAbs(raw - snapped) > 1200)              // >20 min off a whole hour:
      return WK_UNKNOWN;                          // holiday/odd close - distrust
   if(MathAbs(snapped) > 14 * 3600)
      return WK_UNKNOWN;
   return snapped;
  }

// Cached per-week offset for any backfill day (falls back to current offset)
long WeekOffsetFor(const datetime dayStart)
  {
   if(!InpAutoDst || g_dstProbe == "")
      return g_tzOffset;

   datetime fri = FridayOfWeek(dayStart);
   for(int i = 0; i < g_wkCount; i++)
      if(g_wkFriday[i] == fri)
         return g_wkOffset[i];

   long off  = DetectWeekOffset(fri);
   bool fail = (off == WK_UNKNOWN);
   if(fail) off = g_tzOffset;

   ArrayResize(g_wkFriday, g_wkCount + 1);
   ArrayResize(g_wkOffset, g_wkCount + 1);
   g_wkFriday[g_wkCount] = fri;
   g_wkOffset[g_wkCount] = off;
   g_wkCount++;

   PrintFormat("%s: auto-DST week ending %s: server-GMT offset %+d h%s",
               APP_TAG, TimeToString(fri, TIME_DATE), (int)(off / 3600),
               fail ? "  (detection failed - using current offset)" : "");
   return off;
  }

//+------------------------------------------------------------------+
//| Backfill engine (runs alongside live recording)                  |
//|  - today first: seconds before live recording started, appended  |
//|    to today's live file                                          |
//|  - then older days, newest first, each written to                |
//|    spreads_YYYYMMDD.part and renamed to .csv once complete       |
//+------------------------------------------------------------------+
void BF_BuildQueue()
  {
   g_bfTotal = 0;
   ArrayResize(g_bfJobs, 0);
   if(InpBackfillDays <= 0) { g_bfStatus = "off"; return; }

   datetime today = (datetime)(((long)TimeGMT() / 86400) * 86400);

   for(int d = 0; d <= InpBackfillDays; d++)        // today first, then older
     {
      datetime dayStart = today - (datetime)(d * 86400);
      string   day      = DayStringGMT(dayStart);

      if(d > 0 && !InpBackfillRebuild &&
         FileIsExist(g_folder + "\\spreads_" + day + ".csv", FILE_COMMON))
         continue;                                   // past day already recorded

      int n = ArraySize(g_bfJobs);
      ArrayResize(g_bfJobs, n + g_symCount);
      for(int s = 0; s < g_symCount; s++)
        {
         g_bfJobs[n + s].sym      = s;
         g_bfJobs[n + s].dayStart = dayStart;
        }
     }
   g_bfTotal = ArraySize(g_bfJobs);
   if(g_bfTotal > 0)
     {
      // probe symbol for week-close detection: EURUSD if tracked, else first
      g_dstProbe = g_resolved[0];
      for(int s = 0; s < g_symCount; s++)
         if(g_core[s] == "EURUSD") { g_dstProbe = g_resolved[s]; break; }

      g_bfActive   = true;
      g_bfIndex    = 0;
      g_bfChunk    = 0;
      g_bfRetries  = 0;
      g_bfJobFresh = true;
      g_bfRows     = 0;
      g_bfStatus   = "starting";
      PrintFormat("%s: backfill queued - %d instrument-days from tick history, "
                  "running in the background (server-GMT offset %d s)",
                  APP_TAG, g_bfTotal, (int)g_tzOffset);
     }
   else
      g_bfStatus = "nothing to do";
  }

string PartPath(const datetime dayStart) { return g_folder + "\\spreads_" + DayStringGMT(dayStart) + ".part"; }
string CsvPath(const datetime dayStart)  { return g_folder + "\\spreads_" + DayStringGMT(dayStart) + ".csv"; }

bool g_bfAppend = false;             // g_bfHandle appends to a .csv instead of writing a .part

// finish the day being written: close it, and publish a .part file as .csv
void BF_CloseDayFile()
  {
   if(g_bfHandle == INVALID_HANDLE) return;
   FileClose(g_bfHandle);
   g_bfHandle = INVALID_HANDLE;
   if(!g_bfAppend &&
      !FileMove(PartPath(g_bfFileDay), FILE_COMMON, CsvPath(g_bfFileDay), FILE_COMMON | FILE_REWRITE))
      PrintFormat("%s: backfill could not publish %s (err %d)", APP_TAG,
                  CsvPath(g_bfFileDay), GetLastError());
   g_bfFileDay = 0;
  }

// handle to write a finished job's rows into
int BF_TargetHandle(const datetime dayStart)
  {
   if(DayStringGMT(dayStart) == g_spreadDay && g_spreadHandle != INVALID_HANDLE)
      return g_spreadHandle;                         // today: append to the live file

   if(g_bfHandle != INVALID_HANDLE && g_bfFileDay == dayStart)
      return g_bfHandle;
   BF_CloseDayFile();

   // the day live recording started on, after midnight passed mid-backfill:
   // append to its .csv; any older day is written to a .part file
   g_bfAppend = (DayStringGMT(dayStart) == DayStringGMT(g_liveStartGMT));
   string path = g_bfAppend ? CsvPath(dayStart) : PartPath(dayStart);
   int flags = FILE_WRITE | FILE_TXT | FILE_ANSI | FILE_SHARE_READ | FILE_COMMON;
   if(g_bfAppend) flags |= FILE_READ;
   g_bfHandle = FileOpen(path, flags);
   if(g_bfHandle == INVALID_HANDLE)
     {
      PrintFormat("%s: backfill cannot open %s (err %d)", APP_TAG, path, GetLastError());
      return INVALID_HANDLE;
     }
   if(g_bfAppend)
      FileSeek(g_bfHandle, 0, SEEK_END);
   else
      FileWriteString(g_bfHandle, "epoch_gmt,symbol,spread_points\n");
   g_bfFileDay = dayStart;
   return g_bfHandle;
  }

// write the finished job: rows where the per-second spread changes (+ heartbeats)
void BF_FlushJob()
  {
   BFJob job = g_bfJobs[g_bfIndex];

   int endSec = 86400;
   if((long)job.dayStart + 86400 > (long)g_liveStartGMT)
      endSec = (int)MathMax(0, (long)g_liveStartGMT - (long)job.dayStart);

   int h = INVALID_HANDLE;
   string block = "";
   int inBlock = 0, rows = 0, last = -1, lastSec = -HEARTBEAT_SEC;
   for(int i = 0; i < endSec; i++)
     {
      int v = g_bfSec[i];
      if(v < 0) continue;                            // no tick in this second
      if(v == last && i - lastSec < HEARTBEAT_SEC) continue;
      if(h == INVALID_HANDLE)
        {
         h = BF_TargetHandle(job.dayStart);
         if(h == INVALID_HANDLE) return;
        }
      block += StringFormat("%I64d,%s,%d\n", (long)job.dayStart + i, g_core[job.sym], v);
      last = v;
      lastSec = i;
      rows++;
      if(++inBlock >= 2000)                          // bounded string growth
        {
         FileWriteString(h, block);
         block = "";
         inBlock = 0;
        }
     }
   if(h == INVALID_HANDLE) return;                   // weekend / no ticks
   if(block != "") FileWriteString(h, block);
   FileFlush(h);
   g_bfRows += rows;
  }

// process one tick chunk of the current job; true = job complete
bool BF_ProcessChunk(bool &yield)
  {
   yield = false;
   BFJob job = g_bfJobs[g_bfIndex];

   if(g_bfJobFresh)
     {
      ArrayInitialize(g_bfSec, -1);
      g_bfJobFresh = false;
     }

   long gmtFrom = (long)job.dayStart + (long)g_bfChunk * BF_CHUNK_SEC;
   long dayEnd  = MathMin((long)job.dayStart + 86400, (long)g_liveStartGMT);
   long gmtTo   = MathMin(dayEnd, gmtFrom + BF_CHUNK_SEC);

   if(gmtFrom >= dayEnd)                             // nothing left in this day
     {
      BF_FlushJob();
      return true;
     }

   string  sym   = g_resolved[job.sym];
   double  point = SymbolInfoDouble(sym, SYMBOL_POINT);
   if(point <= 0) point = 0.00001;

   long off = WeekOffsetFor(job.dayStart);          // per-week server-GMT offset

   MqlTick ticks[];
   ResetLastError();
   int n = CopyTicksRange(sym, ticks, COPY_TICKS_INFO,
                          (ulong)(gmtFrom + off) * 1000,
                          (ulong)(gmtTo   + off) * 1000 - 1);
   if(n < 0)
     {
      g_bfRetries++;
      if(g_bfRetries > BF_MAX_RETRY)
        {
         PrintFormat("%s: backfill %s %s chunk %d failed (err %d) - chunk skipped",
                     APP_TAG, g_core[job.sym], DayStringGMT(job.dayStart),
                     g_bfChunk, GetLastError());
         g_bfRetries = 0;
         g_bfChunk++;
        }
      else
         yield = true;                               // give terminal time to sync
      return false;
     }
   g_bfRetries = 0;

   for(int i = 0; i < n; i++)
     {
      if(ticks[i].bid <= 0 || ticks[i].ask <= 0 || ticks[i].ask < ticks[i].bid)
         continue;
      long sec = (long)(ticks[i].time_msc / 1000) - off - (long)job.dayStart;
      if(sec < 0 || sec >= 86400) continue;
      int pts = (int)MathRound((ticks[i].ask - ticks[i].bid) / point);
      if(pts > g_bfSec[(int)sec]) g_bfSec[(int)sec] = pts;
     }
   g_bfChunk++;
   return false;
  }

void BF_Finish()
  {
   BF_CloseDayFile();
   g_bfActive = false;
   g_bfStatus = StringFormat("done (%I64d rows)", g_bfRows);
   PrintFormat("%s: backfill complete - %I64d rows written", APP_TAG, g_bfRows);
  }

void BF_Run()
  {
   uint t0 = GetTickCount();
   while(g_bfActive && GetTickCount() - t0 < BF_BUDGET_MS)
     {
      if(g_bfIndex >= g_bfTotal)
        {
         BF_Finish();
         return;
        }
      BFJob job = g_bfJobs[g_bfIndex];
      g_bfStatus = StringFormat("%d/%d (%d%%)  %s %s",
                                g_bfIndex + 1, g_bfTotal, (g_bfIndex * 100) / g_bfTotal,
                                g_core[job.sym], DayStringGMT(job.dayStart));
      bool yield = false;
      if(BF_ProcessChunk(yield))
        {
         g_bfIndex++;
         g_bfChunk    = 0;
         g_bfJobFresh = true;
         // publish a past day as soon as its last instrument is done
         if(g_bfIndex >= g_bfTotal || g_bfJobs[g_bfIndex].dayStart != job.dayStart)
            if(g_bfFileDay == job.dayStart)
               BF_CloseDayFile();
        }
      if(yield) break;                               // retry next timer tick
     }
   if(g_bfActive && g_bfIndex >= g_bfTotal)
      BF_Finish();
  }

//+------------------------------------------------------------------+
//| On-chart status panel                                            |
//+------------------------------------------------------------------+
void PanelLabel(const string id, const int line, const string text, const color clr)
  {
   string name = PANEL_PREFIX + id;
   if(ObjectFind(0, name) < 0)
     {
      ObjectCreate(0, name, OBJ_LABEL, 0, 0, 0);
      ObjectSetInteger(0, name, OBJPROP_CORNER, CORNER_LEFT_UPPER);
      ObjectSetInteger(0, name, OBJPROP_XDISTANCE, InpPanelX + 8);
      ObjectSetInteger(0, name, OBJPROP_YDISTANCE, InpPanelY + 6 + line * 16);
      ObjectSetInteger(0, name, OBJPROP_FONTSIZE, 8);
      ObjectSetString (0, name, OBJPROP_FONT, "Consolas");
      ObjectSetInteger(0, name, OBJPROP_SELECTABLE, false);
      ObjectSetInteger(0, name, OBJPROP_HIDDEN, true);
     }
   ObjectSetString (0, name, OBJPROP_TEXT, text);
   ObjectSetInteger(0, name, OBJPROP_COLOR, clr);
  }

void UpdatePanel()
  {
   if(!InpShowPanel) return;

   string bg = PANEL_PREFIX + "BG";
   if(ObjectFind(0, bg) < 0)
     {
      ObjectCreate(0, bg, OBJ_RECTANGLE_LABEL, 0, 0, 0);
      ObjectSetInteger(0, bg, OBJPROP_CORNER, CORNER_LEFT_UPPER);
      ObjectSetInteger(0, bg, OBJPROP_XDISTANCE, InpPanelX);
      ObjectSetInteger(0, bg, OBJPROP_YDISTANCE, InpPanelY);
      ObjectSetInteger(0, bg, OBJPROP_XSIZE, 360);
      ObjectSetInteger(0, bg, OBJPROP_YSIZE, 6 + 16 * 9 + 6);
      ObjectSetInteger(0, bg, OBJPROP_BGCOLOR, C'20,24,32');
      ObjectSetInteger(0, bg, OBJPROP_BORDER_TYPE, BORDER_FLAT);
      ObjectSetInteger(0, bg, OBJPROP_COLOR, C'70,80,100');
      ObjectSetInteger(0, bg, OBJPROP_BACK, false);
      ObjectSetInteger(0, bg, OBJPROP_SELECTABLE, false);
      ObjectSetInteger(0, bg, OBJPROP_HIDDEN, true);
     }

   PanelLabel("T",  0, "SPREAD SENTINEL v" + EA_VERSION, clrWhite);
   PanelLabel("L1", 1, "Mode      : " + ModeText() + "  (" + (string)g_symCount + " instruments)", clrSilver);
   PanelLabel("L2", 2, "Sampling  : " + (string)MathMax(250, InpSampleMs) + " ms, changes only", clrSilver);
   PanelLabel("L3", 3, "Rows      : " + (string)g_rowsWritten, clrSilver);
   PanelLabel("L4", 4, "Last pass : " + (g_lastWriteGMT > 0 ?
                        TimeToString(g_lastWriteGMT, TIME_DATE | TIME_SECONDS) + " GMT" : "-"),
                        g_wasConnected ? clrSilver : clrOrangeRed);
   PanelLabel("L5", 5, "Calendar  : " + g_calStatus +
                        (g_calendarOK ? "  (" + (string)g_eventsLogged + " events)" : ""),
                        g_calendarOK ? clrLime : (InpUseCalendar ? clrOrange : clrGray));
   PanelLabel("L6", 6, "Folder    : " + g_folder, clrDarkGray);
   PanelLabel("L7", 7, "Backfill  : " + g_bfStatus,
                        g_bfActive ? clrGold : clrSilver);
   PanelLabel("L8", 8, "Connection: " + (g_wasConnected ? "online" : "OFFLINE"),
                        g_wasConnected ? clrLime : clrOrangeRed);
  }

//+------------------------------------------------------------------+
//| Standard handlers                                                |
//+------------------------------------------------------------------+
int OnInit()
  {
   if(!BuildSymbolList())
     {
      Print(APP_TAG, ": no instruments to track - check the mode / exclusion list");
      return INIT_FAILED;
     }
   if(!WriteStaticFiles())
      return INIT_FAILED;

   g_tzOffset     = (long)(TimeTradeServer() - TimeGMT());
   g_liveStartGMT = TimeGMT();

   // today's file is rebuilt: tick history fills everything before now,
   // live recording appends from now on
   if(!OpenSpreadFile(DayStringGMT(g_liveStartGMT), InpBackfillDays > 0))
      return INIT_FAILED;

   BF_BuildQueue();
   RefreshCalendar();

   int ms = MathMax(250, InpSampleMs);
   EventSetMillisecondTimer(ms);

   PrintFormat("%s v%s: started, %d instruments (%s). Folder=Common\\Files\\%s  Sample=%dms  Calendar=%s",
               APP_TAG, EA_VERSION, g_symCount, ModeText(), g_folder, ms, g_calStatus);
   UpdatePanel();
   return INIT_SUCCEEDED;
  }

void OnDeinit(const int reason)
  {
   EventKillTimer();
   if(g_spreadHandle != INVALID_HANDLE)
     {
      FileClose(g_spreadHandle);
      g_spreadHandle = INVALID_HANDLE;
     }
   if(g_bfHandle != INVALID_HANDLE)                  // unfinished day stays as .part
     {
      FileClose(g_bfHandle);
      g_bfHandle = INVALID_HANDLE;
     }
   ObjectsDeleteAll(0, PANEL_PREFIX);
   PrintFormat("%s: stopped (reason %d). Rows written this session: %I64d",
               APP_TAG, reason, g_rowsWritten);
  }

// alive.txt tells the dashboard the EA is running even while every market is
// closed and no spread rows are written (weekends, holidays)
datetime g_lastAlive = 0;

void WriteAlive()
  {
   datetime now = TimeGMT();
   if(now - g_lastAlive < 30) return;
   g_lastAlive = now;
   int h = FileOpen(g_folder + "\\alive.txt", FILE_WRITE | FILE_TXT | FILE_ANSI | FILE_SHARE_READ | FILE_COMMON);
   if(h == INVALID_HANDLE) return;
   FileWriteString(h, StringFormat("%I64d,%s,%s\n", (long)now, EA_VERSION,
                                   TerminalInfoInteger(TERMINAL_CONNECTED) ? "connected" : "offline"));
   FileClose(h);
  }

void OnTimer()
  {
   WriteAlive();
   SampleSpreads();
   if(g_bfActive)
      BF_Run();

   if(InpUseCalendar &&
      TimeGMT() - g_lastCalRefresh >= (datetime)(MathMax(1, InpCalendarRefreshMin) * 60))
      RefreshCalendar();

   UpdatePanel();
  }

void OnTick()
  {
   // Recorder is timer-driven; ticks of the host chart are not needed.
  }
//+------------------------------------------------------------------+
