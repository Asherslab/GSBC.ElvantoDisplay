// Elvanto run sheet on a Sunton ESP32-8048S070 (7" 800x480 RGB), shown in portrait.
// Shows the next service with a plan, from the on-site server, as a scrollable list. The server pushes
// changes (run sheet, shared progress) over server-sent events; see the events task.

#include <Arduino.h>
#include <WiFi.h>
#include <WiFiClientSecure.h>
#include <HTTPClient.h>
#include <ArduinoJson.h>
#include <Wire.h>
#include <LittleFS.h>
#include <SD.h>
#include <SPI.h>
#define LGFX_USE_V1
#include <LovyanGFX.hpp>
#include <esp_lcd_panel_rgb.h>
#include <esp_lcd_panel_ops.h>
#include <vector>
#include <algorithm>
#include <HTTPUpdate.h>
#include <esp_ota_ops.h>
#include <mbedtls/sha256.h>
#include <mbedtls/platform.h>
#include <lgfx/utility/lgfx_qrcode.h>
#if __has_include("secrets.h")
#include "secrets.h"  // local builds only: the config for a screen that has none (see loadConfig)
#endif

// Set by CI from the release tag (e.g. "1.0.3"); empty for local builds, which any release replaces.
#ifndef FW_VERSION
#define FW_VERSION ""
#endif
static const char *OTA_REPO = "Asherslab/GSBC.ElvantoDisplay";
static const uint32_t OTA_CHECK_MS = 6 * 3600 * 1000UL;

// WiFi credentials and the server's LAN address, read from /config.json (SD card, else internal flash).
static const char *DEFAULT_SERVER = "192.168.3.150";        // the on-site k3s node
static const char *DEFAULT_HOST = "elvanto-display.adp.au";  // its old plain-HTTP host (kept in config.json, no longer used)
// channel: which GitHub releases to install. "stable" (the latest release), "beta" (the newest
// release of any kind, pre-releases from other branches included) or "off" (never update).
struct Config { String ssid, pass, server, host, channel = "stable"; };
static Config conf;

// ---------- display ----------
//
// The panel is driven with no framebuffer: ESP-IDF's RGB driver streams from two small SRAM
// "bounce" buffers, and onBounce() refills them straight from the pre-rendered list at the
// current scroll offset. Scrolling costs nothing beyond what the panel reads anyway, and the
// offset is latched once per frame, so there is no tearing.

// Sprites are drawn in portrait (rotation 1) but stored in the panel's native landscape layout:
// portrait (x, y) lands at native (width-1-y, x), so each portrait column is one native row.
static LGFX_Sprite contentSpr[2], headerSpr[2], tabsSpr[2], meas;
static int contentCur = 0, headerCur = 0, tabsCur = 0;

static const int W = 480, H = 800, HEADER_H = 136, TABS_H = 52;
// A station's screen has tabs above the header (Schedule | Checklist, or Schedule | Overview), and its content is
// that much shorter: VIEW_H is the content's height as things stand, tabsH the tabs' (0 or TABS_H). See setTabs.
static int tabsH = 0;
static int VIEW_H = H - HEADER_H;
static inline int topH() { return tabsH + HEADER_H; }
static const int TEXT_X = 20;  // left edge of item text (clear of the current-item bar)

// Sprites are 4-bit palette images: these are palette indices, expanded to RGB565 by onBounce().
enum : uint8_t { C_BG, C_HEADER, C_TEXT, C_DIM, C_FAINT, C_ACCENT, C_SONG, C_RULE, C_HEADING, C_LIVE, C_ERR, C_OK, C_WARN,
                 C_ST0, C_ST1, C_ST2 };  // the last three: stations' colours (stationColour)
static const uint8_t PALETTE[][3] = {
  {14, 17, 22}, {22, 27, 34}, {236, 239, 244}, {150, 158, 170}, {80, 88, 100}, {255, 184, 64},
  {120, 190, 255}, {38, 44, 54}, {30, 36, 46}, {48, 40, 22}, {255, 120, 100}, {90, 205, 120}, {240, 210, 70},
};

// Station slots: what each of the palette's last three entries holds now (stationColour), and how many the checklist
// took (parseChecklist); the rest are free for the roster's glass (rosterGlass).
static String slotHex[3];
static int clSlots = 0;
static uint8_t stationColour(int slot, const String &hex);
static bool haveChecklist = false;  // this screen has a station (so it has tabs)

// ---------- model ----------

struct Item {
  String id;     // Elvanto's item id (what progress points at)
  bool heading;
  String when;   // before | during | after
  String title;
  String song;   // verses note (or arrangement sequence) and key
  String desc;
  int durSec;
  time_t start;  // computed
};

struct Plan {
  String service;  // Elvanto's service id
  String name;
  time_t start = 0;
  int totalSec = 0;
  std::vector<Item> items;
  String sig;      // change detection
  String version;  // the server's version of it (what /events compares against)
};

static Plan plan;               // owned by the UI loop
static Plan incoming;           // filled by fetch task
static volatile bool hasIncoming = false;
static String status = "Connecting...";
// Run sheet fetches that failed since boot and the last one's reason, for the fleet page (postState; under `lock`).
static uint32_t fetchFails = 0;
static String lastFetchErr;
static time_t lastOk = 0;
static SemaphoreHandle_t lock;
static bool rosterMode = false;  // the roster screen is up (see openRoster)
static bool checklistMode = false;  // the checklist screen is up (see openChecklist)

// ---------- checklists: shared state ----------
// A screen with a station shows that station's checklist for the service (docs/desk.md, "Screens and stations").
// /events carries its version as "cl" ("" for none); when it differs from our copy's, the fetch task fetches
// GET /device/checklist into clJson (raw JSON in PSRAM, saved to the card as CHECKLIST_FILE). The UI parses it.
// Ticks (and the Director's checks) go into clQueue at once, show at once, and are posted by the events task,
// as swipes are; unsent ones are saved to the card (TICKS_FILE), so a restart or a lost server never drops one.
// A sent one keeps showing until a checklist fetched after it arrives.

struct ClAction {
  uint32_t seq;
  String service, task;
  char kind;      // 't' tick (done says which way), 'c' check, 'r' reopen (the Director's), 'k' a trainee's check-in,
                  // 'm' direct this service or not (done says which)
  bool done;
  long at;        // when, Unix seconds (0: clock not set)
  bool sent = false;
  uint32_t sentMs = 0;
  String station, verdict;  // a check-in: task is the trainee's person id
};
static const char *CHECKLIST_FILE = "/checklist.json", *TICKS_FILE = "/ticks.json";
// Parsed JSON that can be large goes in PSRAM: internal RAM is scarce, and TLS needs it in 16 KB pieces.
struct PsramAllocator : ArduinoJson::Allocator {
  void *allocate(size_t n) override { return heap_caps_malloc(n, MALLOC_CAP_SPIRAM); }
  void deallocate(void *p) override { heap_caps_free(p); }
  void *reallocate(void *p, size_t n) override { return heap_caps_realloc(p, n, MALLOC_CAP_SPIRAM); }
};
static PsramAllocator psram;
static const size_t CL_MAX = 128 * 1024;  // a full overview with long hints is tens of KB; PSRAM has megabytes
static char *clJson = nullptr;            // CL_MAX bytes of PSRAM once there is a copy (under `lock`)
static size_t clLen = 0;                  // 0: no checklist (under `lock`)
static String clVersion;                  // clJson's version (under `lock`)
static bool clChanged = false;            // clJson changed: the UI parses it again (under `lock`)
static volatile bool planStale = false;  // /events has another run sheet version: the fetch task fetches it
static volatile bool clWanted = false;    // /events has another version: the fetch task fetches it
static uint32_t clRetryMs = 5000;         // after a failed fetch, doubling to 5 minutes (fetch task)
static std::vector<ClAction> clQueue;     // under `lock`
static uint32_t clSeq = 0;                // under `lock`
static volatile bool clUnsent = false;    // clQueue has something to post
static void queueChecklistSave();         // call with `lock` held
static void queueTicksSave();             // call with `lock` held

// ---------- server ----------
// The server (server/ in this repo) is production.baptist.com.au, always over TLS with its certificate checked
// against ESP-IDF's built-in root store. Nobody here controls the building's DNS, so on site the screen connects to
// the node's IP (conf.server, 192.168.3.150) and names the host for TLS (SNI); anywhere else that fails and it goes
// through Cloudflare's tunnel by name. The way that last worked is tried first; while on the tunnel, the LAN is tried
// again every LAN_RETRY_MS. HTTP/1.0 with Connection: close, so there are no chunked bodies to undo; Arduino's
// HTTPClient won't connect to an IP under another name, hence the hand-written request.
//
// Each request carries this screen's token (see "enrolment"). A 401 means the server wants one it hasn't got (none
// yet, or it was revoked), and the screen enrols. Wrong print or developer codes are 403, never 401.

static const char *PUBLIC_HOST = "production.baptist.com.au";
static const uint32_t LAN_RETRY_MS = 5 * 60000UL;
static volatile bool viaTunnel = false;
static volatile uint32_t tunnelSinceMs = 0;
static String deviceToken;                  // under `lock`; empty until this screen is approved
static volatile bool enrolWanted = false;   // the server asked for a token: the fetch task enrols
static TaskHandle_t fetchTaskHandle = nullptr;
static void forgetToken();

static String currentToken() {
  xSemaphoreTake(lock, portMAX_DELAY);
  String t = deviceToken;
  xSemaphoreGive(lock);
  return t;
}

// One TLS handshake at a time: each takes ~40 KB of internal RAM at its peak, and three at once (fetch, events and
// a WiFi switch's check) ran out.
static SemaphoreHandle_t tlsGate;  // made in setup()

// mbedTLS's memory. The Arduino core builds it to allocate from internal RAM only, and each connection's record
// buffers are two 16 KB blocks. The events stream holds one connection open for hours; once internal RAM fragments
// below a 16 KB block (screens reported 31-33 KB largest, ~10 KB lowest free), every new connection fails while
// the stream carries on: "Server unreachable" until a power cycle (2026-12-13, two screens on site). So large
// blocks go to PSRAM (8 MB, mostly free); small ones stay internal. Either falls back to the other.
static void *tlsCalloc(size_t n, size_t size) {
  size_t bytes = n * size;
  if (size && bytes / size != n) return nullptr;
  bool big = bytes >= 2048;
  void *p = heap_caps_calloc(n, size, big ? MALLOC_CAP_SPIRAM : MALLOC_CAP_INTERNAL | MALLOC_CAP_8BIT);
  return p ? p : heap_caps_calloc(n, size, big ? MALLOC_CAP_INTERNAL | MALLOC_CAP_8BIT : MALLOC_CAP_SPIRAM);
}
static void tlsFree(void *p) { heap_caps_free(p); }

// The safety net: WiFi up but no new connection to the server for CONN_DROP_MS drops the events stream (freeing
// what it holds); still none at CONN_RESTART_MS restarts the screen, which comes back with its saved sheet.
static const uint32_t CONN_DROP_MS = 3 * 60000UL, CONN_RESTART_MS = 10 * 60000UL;
static volatile uint32_t connFailSinceMs = 0;  // 0: the last connection attempt worked
static volatile bool dropStream = false;       // the events task closes its stream and reconnects
static bool restartAllowed();                  // not in the developer menu or mid WiFi switch
static void connWatch();                       // the safety net, called from loop()

static bool connectServerNow(WiFiClientSecure &c);
static bool connectServer(WiFiClientSecure &c) {
  xSemaphoreTake(tlsGate, portMAX_DELAY);
  bool ok = connectServerNow(c);
  xSemaphoreGive(tlsGate);
  if (ok) connFailSinceMs = 0;
  else if (!connFailSinceMs) connFailSinceMs = millis() | 1;
  if (!ok) Serial.printf("server: no connection (heap %u, largest %u)\n", ESP.getFreeHeap(), heap_caps_get_largest_free_block(MALLOC_CAP_INTERNAL));
  return ok;
}

static bool connectServerNow(WiFiClientSecure &c) {
  c.useBuiltinCACertBundle();
  c.setHandshakeTimeout(15);  // seconds
  IPAddress ip;
  bool tryLan = ip.fromString(conf.server) && (!viaTunnel || millis() - tunnelSinceMs > LAN_RETRY_MS);
  if (tryLan) {
    c.setConnectionTimeout(3000);
    if (c.connect(ip, 443, PUBLIC_HOST, nullptr, nullptr, nullptr)) {
      if (viaTunnel) Serial.println("server: on the LAN");
      viaTunnel = false;
      return true;
    }
    c.stop();
  }
  c.setConnectionTimeout(10000);
  if (!c.connect(PUBLIC_HOST, 443)) return false;
  if (!viaTunnel) Serial.println("server: through the tunnel");
  if (!viaTunnel || tryLan) tunnelSinceMs = millis();
  viaTunnel = true;
  return true;
}

// Sends a request and leaves `c` positioned at the response body. withToken false: enrolment's own requests.
// stream: HTTP/1.1, for /events. Cloudflare holds back a streamed body from an HTTP/1.0 client (it can't be chunked),
// so the stream is asked for as 1.1 and `chunked` says whether the reader must undo chunking.
static bool serverRequest(WiFiClientSecure &c, const char *method, const char *path, const String &body, int &status,
                          bool withToken = true, bool stream = false, bool *chunked = nullptr, const String &headers = "") {
  if (chunked) *chunked = false;
  status = 0;
  uint32_t t0 = millis();
  if (!connectServer(c)) return false;
  uint32_t tConn = millis();
  c.setTimeout(10000);
  String token = withToken ? currentToken() : String();
  String req = String(method) + " " + path + (stream ? " HTTP/1.1" : " HTTP/1.0") + "\r\nHost: " + PUBLIC_HOST + "\r\nConnection: close\r\n" +
               "User-Agent: GSBC.ElvantoDisplay/" + (*FW_VERSION ? FW_VERSION : "local") + "\r\n";
  if (token.length()) req += "Authorization: Bearer " + token + "\r\n";
  req += headers;
  if (body.length()) req += "Content-Type: application/json\r\nContent-Length: " + String(body.length()) + "\r\n";
  req += "\r\n" + body;
  c.print(req);
  String line = c.readStringUntil('\n');  // "HTTP/1.1 200 OK"
  if (line.length() > 12) status = line.substring(9, 12).toInt();
  while (c.connected() || c.available()) {
    line = c.readStringUntil('\n');
    if (line.length() <= 1) break;  // blank line ends the headers
    line.toLowerCase();
    if (chunked && line.startsWith("transfer-encoding:") && line.indexOf("chunked") > 0) *chunked = true;
  }
  Serial.printf("server: %s %s %d, connect %u ms, answer %u ms\n", method, path, status, tConn - t0, millis() - tConn);
  if (status == 401 && withToken) {
    if (token.length()) forgetToken();  // revoked, or this screen was removed from the fleet
    if (!enrolWanted) Serial.printf("server: %s wants an approved screen, enrolling\n", path);
    enrolWanted = true;
    if (fetchTaskHandle) xTaskNotifyGive(fetchTaskHandle);
  }
  return status > 0;
}

// The server's /display JSON, which is also the saved copy's format.
static bool planFromJson(JsonDocument &d, Plan &p, time_t &fetched) {
  p = Plan();
  p.service = d["service"] | "";
  p.name = d["name"] | "";
  p.start = d["start"] | 0L;
  p.totalSec = d["total"] | 0;
  fetched = d["fetched"] | 0L;
  for (JsonObject o : d["items"].as<JsonArray>()) {
    Item x;
    x.id = o["id"] | "";
    x.heading = o["h"] | false;
    x.when = o["when"] | "during";
    x.title = o["title"] | "";
    x.song = o["song"] | "";
    x.desc = o["desc"] | "";
    x.durSec = o["dur"] | 0;
    x.start = o["start"] | 0L;
    p.items.push_back(x);
  }
  for (auto &x : p.items) p.sig += x.id + "|" + x.title + "|" + x.desc + "|" + x.song + "|" + x.durSec + "|" + x.when + "\n";
  p.sig += p.service + p.name + String((long)p.start);
  return !p.items.empty();
}

// Digits in the print code, from the server (0 until known: then 4-6 are accepted).
static volatile int pinLength = 0;

// A response whose body is cut short or never comes (the link dropped after the headers: EmptyInput or
// IncompleteInput) is asked for again once straight away, and shown as plain words rather than the parser's.
static bool fetchPlan(Plan &out, time_t &fetched, String &err) {
  JsonDocument d;
  int status = 0;
  DeserializationError e;
  for (int attempt = 0; attempt < 2; attempt++) {
    WiFiClientSecure c;
    if (!serverRequest(c, "GET", "/display", "", status)) { err = "Server unreachable"; return false; }
    uint32_t t0 = millis();
    e = deserializeJson(d, c);
    c.stop();
    if (status != 200 || !e) break;
    Serial.printf("fetch: body unreadable (%s after %u ms)%s\n", e.c_str(), millis() - t0, attempt ? "" : ", asking again");
  }
  if (status == 401) { err = "Waiting for approval"; return false; }
  if (status != 200) { err = String("Server: ") + (d["error"] | "error"); return false; }
  if (e) { err = "Run sheet didn't come through"; return false; }
  pinLength = d["pin_length"] | 0;
  if (!planFromJson(d, out, fetched)) { err = "Empty run sheet"; return false; }
  out.version = d["version"] | "";
  return true;
}

// ---------- saved copy ----------
// The last schedule is kept so a reboot shows it straight away, written only when it changes.
// Prefer the microSD card: it is on its own SPI bus, so writing it doesn't disturb the display.
// Without a card it goes to internal flash, whose writes stall PSRAM and need a panel resync.
//
// An interrupt during an SD transfer can make it fail: the card's status reply after a multi-block
// write comes back as garbage (0x33), and the card then answers nothing until it is initialised
// again. The panel's refill interrupt runs on core 1 and takes about half of it once a schedule is
// drawn, so there failures are frequent (about 1 in 6 writes of 32 KB); on core 0 they are rare,
// though a busy WiFi link brings them back. So after boot, all SD access runs in the storage task
// (below) on core 0, and every write is read back: one that fails re-initialises the card and is
// written again, and only a card that fails three times running is marked bad. Any card shows
// this (16 GB and 32 GB, different makes); a single failure is not a sign of a bad card.

static const char *PLAN_FILE = "/plan.json";
static fs::FS *store = nullptr;
static bool storeIsSd = false;

static void initPanel();

// Flash writes, WiFi start-up (radio calibration) and similar stalls can throw the panel stream
// out of step, and the driver doesn't always recover, leaving the image shifted sideways.
// Recreating it is a clean resync (one brief blink). Requested from any task; done in loop().
static volatile bool resyncWanted = false;

// The panel must be recreated on core 1, where its interrupt belongs (it is allocated on the core
// that creates the panel). From core 0 (the storage task), ask loop() to do it.
static void afterFlashWrite() {
  if (xPortGetCoreID() != 1) { resyncWanted = true; return; }
  initPanel();
  Serial.println("panel recreated after flash write");
}

static bool haveFlashFs = false;
// Set when the card keeps failing writes even after being re-initialised; shown in the header.
// Kept in RTC memory, which survives a restart but not a power cut, so the icon lasts until the
// screen is unplugged.
static volatile bool sdBad = false;
static RTC_NOINIT_ATTR uint32_t sdBadMark;
static const uint32_t SD_BAD_MAGIC = 0x5DBAD5DB;
static void markSdBad() { sdBad = true; sdBadMark = SD_BAD_MAGIC; }
static float sdGb = 0;  // the card's size, for the fleet page

static const uint32_t SD_HZ = 20000000;

static void initStorage() {
  SPI.begin(12, 13, 11, 10);  // TF slot: SCK, MISO, MOSI, CS
  haveFlashFs = LittleFS.begin(true);
  if (SD.begin(10, SPI, SD_HZ)) {
    store = &SD;
    storeIsSd = true;
    sdGb = SD.cardSize() / 1e9;
  } else if (haveFlashFs) {
    store = &LittleFS;
  }
  Serial.printf("storage: %s\n", storeIsSd ? "SD card" : store ? "internal flash" : "none");
  if (esp_reset_reason() == ESP_RST_POWERON) sdBadMark = 0;  // RTC memory holds junk at power-on
  sdBad = sdBadMark == SD_BAD_MAGIC;
  if (sdBad) Serial.println("storage: card failed since power-on");
}

// A card whose transfer failed answers nothing until it is initialised again.
static bool remountSd() {
  SD.end();
  bool ok = SD.begin(10, SPI, SD_HZ);
  Serial.printf("storage: card re-initialised %s\n", ok ? "ok" : "FAILED");
  return ok;
}

// Writes a whole file to the card and reads it back; on failure re-initialises the card and writes
// it again (3 tries). Marks the card bad only if every try fails.
static bool sdWriteFile(const char *path, const String &data);

// At boot, before WiFi starts: one 64 KB file, under the same rules as every other write (a long
// single pass would be failed by the odd interrupt, not by a bad card).
static bool testCard() {
  static const char *TEST_FILE = "/cardtest.bin";
  String data;
  data.reserve(65536);
  for (int i = 0; i < 65536; i++) data += (char)('A' + (i * 7 + i / 512) % 26);
  uint32_t t0 = millis();
  bool ok = sdWriteFile(TEST_FILE, data);
  SD.remove(TEST_FILE);
  Serial.printf("storage: card test %s in %lu ms\n", ok ? "passed" : "FAILED", millis() - t0);
  return ok;
}

static bool sdWriteFile(const char *path, const String &data) {
  for (int t = 0; t < 3; t++) {
    if (t && !remountSd()) continue;
    File f = SD.open(path, "w");
    bool ok = f && f.print(data) == data.length();
    if (f) f.close();
    if (ok) {
      f = SD.open(path, "r");
      ok = f && f.readString() == data;
      if (f) f.close();
    }
    if (ok) {
      if (t) Serial.printf("storage: %s written after %d %s\n", path, t, t == 1 ? "retry" : "retries");
      return true;
    }
    Serial.printf("storage: writing %s failed (try %d)\n", path, t + 1);
  }
  markSdBad();
  return false;
}

// ---------- config ----------
// Released firmware carries no credentials: they live in /config.json on the SD card and in
// internal flash (so the card is optional).
//
// The card's config always wins, then internal flash's. A local build with secrets.h only seeds a
// screen that has no config at all: it never overwrites one. Internal flash is kept as a copy of
// the config in use, so the screen still works with the card removed, and a card with no
// config.json is given one. A config.json that exists but can't be read is left alone (so a typo
// doesn't cost the file); the screen falls back to flash and says so on the serial port.
// The Elvanto key is no longer needed here (the server has it); a config that still holds one
// is rewritten without it.

static const char *CONFIG_FILE = "/config.json";

static bool readConfig(fs::FS &fs, bool &hasOldKey) {
  hasOldKey = false;
  File f = fs.open(CONFIG_FILE, "r");
  if (!f) return false;
  JsonDocument d;
  bool ok = !deserializeJson(d, f);
  f.close();
  if (!ok) return false;
  conf.ssid = d["wifi_ssid"] | "";
  conf.pass = d["wifi_pass"] | "";
  conf.server = d["server"] | DEFAULT_SERVER;
  conf.host = d["host"] | DEFAULT_HOST;
  conf.channel = d["channel"] | "stable";
  hasOldKey = d["elvanto_key"].is<const char *>();
  return conf.ssid.length() > 0;
}

static void writeConfig(fs::FS &fs, const Config &c) {
  JsonDocument d;
  d["wifi_ssid"] = c.ssid;
  d["wifi_pass"] = c.pass;
  d["server"] = c.server;
  d["host"] = c.host;
  d["channel"] = c.channel;
  String s;
  serializeJson(d, s);
  if (&fs == &SD) { sdWriteFile(CONFIG_FILE, s); return; }
  File f = fs.open(CONFIG_FILE, "w");
  if (f) { f.print(s); f.close(); }
  afterFlashWrite();
}

static bool sameConfig(const Config &a, const Config &b) {
  return a.ssid == b.ssid && a.pass == b.pass && a.server == b.server && a.host == b.host && a.channel == b.channel;
}

// At boot, before anything is drawn (so the panel's interrupt is still light): see above.
static bool loadConfig() {
  Config sdConf, flashConf;
  bool sdOld = false, flashOld = false;
  bool sdOk = storeIsSd && readConfig(SD, sdOld);
  if (sdOk) sdConf = conf;
  bool sdHasFile = storeIsSd && SD.exists(CONFIG_FILE);
  if (sdHasFile && !sdOk) Serial.println("config: config.json on SD can't be read (bad JSON or no wifi_ssid); left as is");
  bool flashOk = haveFlashFs && readConfig(LittleFS, flashOld);
  if (flashOk) flashConf = conf;

  const char *from;
  if (sdOk) { conf = sdConf; from = "SD"; }
  else if (flashOk) { conf = flashConf; from = "flash"; }
  else {
#ifdef WIFI_SSID
    conf = Config{WIFI_SSID, WIFI_PASS, DEFAULT_SERVER, DEFAULT_HOST};
    from = "secrets.h";
#else
    return false;
#endif
  }
  Serial.printf("config: using %s (wifi %s)\n", from, conf.ssid.c_str());

  // Give a card with no config.json one; strip an old Elvanto key from the card's own file.
  if (storeIsSd && (!sdHasFile || (sdOk && sdOld))) {
    writeConfig(SD, conf);
    Serial.println("config: written to SD");
  }
  // Keep internal flash a copy of the config in use (only when it differs: flash writes wear it).
  if (haveFlashFs && (!flashOk || flashOld || !sameConfig(flashConf, conf))) {
    writeConfig(LittleFS, conf);
    Serial.println("config: copied to flash");
  }
  return true;
}

static String planJson(const Plan &p, time_t fetched) {
  JsonDocument doc;
  doc["service"] = p.service;
  doc["name"] = p.name;
  doc["start"] = (long)p.start;
  doc["total"] = p.totalSec;
  doc["fetched"] = (long)fetched;
  JsonArray items = doc["items"].to<JsonArray>();
  for (auto &x : p.items) {
    JsonObject o = items.add<JsonObject>();
    o["id"] = x.id;
    o["h"] = x.heading;
    o["when"] = x.when;
    o["title"] = x.title;
    o["song"] = x.song;
    o["desc"] = x.desc;
    o["dur"] = x.durSec;
    o["start"] = (long)x.start;
  }
  String s;
  serializeJson(doc, s);
  return s;
}

static bool loadPlan(Plan &p, time_t &fetched) {
  if (!store) return false;
  File f = store->open(PLAN_FILE, "r");
  if (!f) return false;
  JsonDocument doc;
  DeserializationError e = deserializeJson(doc, f);
  f.close();
  if (e) { Serial.printf("load: %s\n", e.c_str()); return false; }
  return planFromJson(doc, p, fetched);
}

// ---------- storage task ----------
// Everything the screen writes after boot (and the card's usage for the developer menu) is handed
// to this task on core 0: see "saved copy" above for why. Requests are taken under `lock`.

static TaskHandle_t storeTaskHandle = nullptr;
static bool planSaveWanted = false, configSaveWanted = false, storageInfoWanted = false;
static Plan planToSave;
static time_t planToSaveFetched = 0;
static Config configToSave;
static String storageInfo = "Storage: ...";  // for the developer menu (under `lock`)
static bool checklistSaveWanted = false, ticksSaveWanted = false;
static String checklistToSave, ticksToSave;
static volatile bool storeBusy = false;
static volatile bool cardChecked = false;  // the boot card test has finished (or there is no card)

// Writes a whole file to the card (read back; see "saved copy") or internal flash. Storage task only.
static bool storeWrite(const char *path, const String &s) {
  if (storeIsSd) return sdWriteFile(path, s);
  File f = LittleFS.open(path, "w");
  bool ok = f && f.print(s) == s.length();
  if (f) f.close();
  afterFlashWrite();
  return ok;
}

static void storeTask(void *) {
  if (storeIsSd) {
    SD.remove("/update.bin");  // left by firmware that staged updates on the card
    testCard();  // marks the card bad itself
  }
  cardChecked = true;
  for (;;) {
    ulTaskNotifyTake(pdTRUE, portMAX_DELAY);
    for (;;) {
      xSemaphoreTake(lock, portMAX_DELAY);
      bool doPlan = planSaveWanted, doConfig = configSaveWanted, doInfo = storageInfoWanted;
      bool doChecklist = checklistSaveWanted, doTicks = ticksSaveWanted;
      String clData = doChecklist ? checklistToSave : String(), tickData = doTicks ? ticksToSave : String();
      checklistSaveWanted = ticksSaveWanted = false;
      Plan p;
      time_t fetched = planToSaveFetched;
      Config c = configToSave;
      if (doPlan) p = planToSave;
      planSaveWanted = configSaveWanted = storageInfoWanted = false;
      storeBusy = doPlan || doConfig || doInfo || doChecklist || doTicks;
      xSemaphoreGive(lock);
      if (!storeBusy) break;

      if (doPlan && store) {
        String s = planJson(p, fetched);
        bool ok = true;
        if (storeIsSd) ok = sdWriteFile(PLAN_FILE, s);
        else {
          File f = LittleFS.open(PLAN_FILE, "w");
          ok = f && f.print(s) == s.length();
          if (f) f.close();
          afterFlashWrite();
        }
        Serial.printf("save: %s\n", ok ? "ok" : "FAILED");
      }
      if (doChecklist && store) Serial.printf("save: checklist %s\n", storeWrite(CHECKLIST_FILE, clData) ? "ok" : "FAILED");
      if (doTicks && store) Serial.printf("save: ticks %s\n", storeWrite(TICKS_FILE, tickData) ? "ok" : "FAILED");
      if (doConfig) {
        if (storeIsSd) writeConfig(SD, c);
        if (haveFlashFs) writeConfig(LittleFS, c);
      }
      if (doInfo) {
        String info;
        if (storeIsSd) {
          char b[64];
          snprintf(b, sizeof b, "Storage: SD card%s, %.1f of %.1f GB used", sdBad ? " (FAILING)" : "",
                   SD.usedBytes() / 1e9, SD.totalBytes() / 1e9);
          info = b;
        } else {
          info = String("Storage: ") + (store ? "internal flash (no SD card)" : "none");
        }
        xSemaphoreTake(lock, portMAX_DELAY);
        storageInfo = info;
        xSemaphoreGive(lock);
      }
    }
  }
}

// Call with `lock` held.
static void queuePlanSave(const Plan &p, time_t fetched) {
  planToSave = p;
  planToSaveFetched = fetched;
  planSaveWanted = true;
  if (storeTaskHandle) xTaskNotifyGive(storeTaskHandle);
}

// Call with `lock` held: the checklist as it now is ("" when there is none).
static void queueChecklistSave() {
  checklistToSave = clLen ? String(clJson, clLen) : String();
  checklistSaveWanted = true;
  if (storeTaskHandle) xTaskNotifyGive(storeTaskHandle);
}

// Call with `lock` held: the ticks still to send.
static void queueTicksSave() {
  JsonDocument d;
  JsonArray a = d.to<JsonArray>();
  bool unsent = false;
  for (auto &x : clQueue) {
    if (x.sent) continue;
    unsent = true;
    JsonObject o = a.add<JsonObject>();
    o["s"] = x.service; o["t"] = x.task; o["k"] = String(x.kind); o["d"] = x.done; o["a"] = x.at;
    if (x.kind == 'k') { o["st"] = x.station; o["v"] = x.verdict; }
  }
  clUnsent = unsent;
  ticksToSave = "";
  serializeJson(d, ticksToSave);
  ticksSaveWanted = true;
  if (storeTaskHandle) xTaskNotifyGive(storeTaskHandle);
}

// The saved checklist and unsent ticks, at boot (before the storage task owns the card).
static void loadChecklistFiles() {
  if (!store) return;
  File f = store->open(CHECKLIST_FILE, "r");
  if (f) {
    size_t n = f.size();
    if (n > 0 && n <= CL_MAX && (clJson || (clJson = (char *)heap_caps_malloc(CL_MAX, MALLOC_CAP_SPIRAM)))) {
      clLen = f.read((uint8_t *)clJson, n);
      JsonDocument filter(&psram), d(&psram);
      filter["version"] = true;
      if (clLen != n || deserializeJson(d, (const char *)clJson, clLen, DeserializationOption::Filter(filter))) clLen = 0;
      else { clVersion = d["version"] | ""; clChanged = true; }
    }
    f.close();
  }
  f = store->open(TICKS_FILE, "r");
  if (f) {
    JsonDocument d;
    if (!deserializeJson(d, f))
      for (JsonObject o : d.as<JsonArray>())
        clQueue.push_back({++clSeq, o["s"] | "", o["t"] | "", (o["k"] | "t")[0], o["d"] | false, o["a"] | 0L, false, 0,
                           o["st"] | "", o["v"] | ""});
    f.close();
  }
  clUnsent = !clQueue.empty();
  Serial.printf("load: checklist %s, %d ticks to send\n", clLen ? clVersion.c_str() : "none", (int)clQueue.size());
}

// Saves the config (as changed by the developer menu) to every copy: the card and internal flash.
static void saveConfig() {
  xSemaphoreTake(lock, portMAX_DELAY);
  configToSave = conf;
  configSaveWanted = true;
  xSemaphoreGive(lock);
  if (storeTaskHandle) xTaskNotifyGive(storeTaskHandle);
}

static void saveChannel(const String &channel) {
  conf.channel = channel;
  saveConfig();
  Serial.printf("config: channel %s\n", channel.c_str());
}

static void requestStorageInfo() {
  xSemaphoreTake(lock, portMAX_DELAY);
  storageInfoWanted = true;
  xSemaphoreGive(lock);
  if (storeTaskHandle) xTaskNotifyGive(storeTaskHandle);
}

// Waits (up to ms) for queued writes to finish, before a restart.
static void flushStorage(uint32_t ms) {
  uint32_t t0 = millis();
  for (;;) {
    xSemaphoreTake(lock, portMAX_DELAY);
    bool pending = planSaveWanted || configSaveWanted || checklistSaveWanted || ticksSaveWanted || storeBusy;
    xSemaphoreGive(lock);
    if (!pending || millis() - t0 > ms) return;
    delay(20);
  }
}

// ---------- updates ----------
// Pulls the latest GitHub release and installs it if its version is newer: downloaded into PSRAM
// first, then copied to flash in one short burst; straight to flash if that fails. The new firmware
// confirms itself (cancelling rollback) only after a successful Elvanto fetch; if it never gets
// that far, the next reset boots the previous version.

extern "C" bool verifyRollbackLater() { return true; }  // we confirm the app ourselves

static volatile bool otaMessage = false;
static String otaTag;

static long versionNumber(const char *v) {
  if (*v == 'v') v++;
  int a = 0, b = 0, c = 0;
  if (sscanf(v, "%d.%d.%d", &a, &b, &c) < 1) return 0;
  return a * 1000000L + b * 1000L + c;
}

// Downloads the release's firmware.bin into PSRAM (allocated here; the caller frees it), resuming
// (HTTP Range) if the connection drops part-way. True only if the whole file arrived. Not to the SD
// card: a busy WiFi link makes card writes fail (see "saved copy").
static bool downloadUpdate(const String &url, uint8_t *&img, int &size) {
  img = nullptr;
  size = -1;
  int got = 0;
  const esp_partition_t *part = esp_ota_get_next_update_partition(nullptr);
  for (int attempt = 0; attempt < 4 && (size < 0 || got < size); attempt++) {
    WiFiClientSecure client;
    client.setInsecure();
    HTTPClient http;
    http.useHTTP10(true);
    http.setTimeout(15000);
    http.setFollowRedirects(HTTPC_FORCE_FOLLOW_REDIRECTS);  // GitHub redirects to its CDN
    if (!http.begin(client, url)) continue;
    http.addHeader("User-Agent", "GSBC.ElvantoDisplay");
    if (got) http.addHeader("Range", "bytes=" + String(got) + "-");
    int code = http.GET();
    int len = http.getSize();
    if (code != (got ? 206 : 200) || len <= 0 || (size >= 0 && got + len != size)) {
      Serial.printf("update: download HTTP %d, length %d (have %d)\n", code, len, got);
      http.end();
      vTaskDelay(pdMS_TO_TICKS(2000));
      continue;
    }
    if (size < 0) {
      if (!part || (size_t)len > part->size) { Serial.printf("update: %d bytes won't fit\n", len); http.end(); return false; }
      img = (uint8_t *)ps_malloc(len);
      if (!img) { Serial.printf("update: no PSRAM for %d bytes\n", len); http.end(); return false; }
      size = len;
    }
    WiFiClient *s = http.getStreamPtr();
    // The stream pauses for seconds at a time, and connected() can read false mid-download, so
    // only a long silence ends it.
    uint32_t lastData = millis();
    while (got < size && millis() - lastData < 20000) {
      int avail = s->available();
      if (avail <= 0) { vTaskDelay(pdMS_TO_TICKS(10)); continue; }
      int n = s->read(img + got, std::min({4096, avail, size - got}));
      if (n <= 0) { vTaskDelay(pdMS_TO_TICKS(10)); continue; }
      got += n;
      lastData = millis();
    }
    http.end();
    if (got < size) Serial.printf("update: download stopped at %d of %d bytes, resuming\n", got, size);
  }
  if (size < 0 || got != size) {
    Serial.printf("update: download failed (%d of %d bytes)\n", got, size);
    free(img);
    img = nullptr;
    return false;
  }
  Serial.printf("update: downloaded %d bytes\n", size);
  return true;
}

// Copies the downloaded image to the spare app partition and makes it the boot partition.
// esp_ota_end() checks the image (including its SHA-256), so a bad file is never booted.
static bool installUpdate(const uint8_t *img, int size) {
  const esp_partition_t *part = esp_ota_get_next_update_partition(nullptr);
  esp_ota_handle_t h = 0;
  uint32_t t0 = millis();
  // Given the size, esp_ota_begin erases the whole range up front, in large blocks (fastest).
  esp_err_t err = part ? esp_ota_begin(part, size, &h) : ESP_ERR_NOT_FOUND;
  if (err == ESP_OK) {
    static uint8_t buf[4096];  // internal RAM: flash writes can't read PSRAM directly
    for (int done = 0; err == ESP_OK && done < size;) {
      int n = std::min(size - done, (int)sizeof buf);
      memcpy(buf, img + done, n);
      err = esp_ota_write(h, buf, n);
      done += n;
    }
    if (err == ESP_OK) err = esp_ota_end(h);
    else esp_ota_abort(h);
  }
  if (err == ESP_OK) err = esp_ota_set_boot_partition(part);
  Serial.printf("update: install %s in %lu ms\n", esp_err_to_name(err), millis() - t0);
  return err == ESP_OK;
}

// Set by the developer menu, or the fleet page's "update now", to check now rather than wait for the next scheduled
// check, even during a service. updateSoon: the server's events say there is a version for this screen (not forced).
static volatile bool updateNow = false, updateSoon = false;
// The fleet page's "update now" waiting for its outcome: acknowledged once the check has decided (see commands).
static void ackUpdate(bool ok, const String &result);
static String updateMsg;  // the last check's outcome, for the developer menu (under `lock`)

static void setUpdateMsg(const String &m) {
  xSemaphoreTake(lock, portMAX_DELAY);
  updateMsg = m;
  xSemaphoreGive(lock);
}

// The server's image (GET /firmware/<sha256>.bin) into PSRAM, resuming with a Range request if the connection drops.
static bool downloadFromServer(const String &path, int size, uint8_t *&img) {
  img = (uint8_t *)ps_malloc(size);
  if (!img) { Serial.printf("update: no PSRAM for %d bytes\n", size); return false; }
  int got = 0;
  for (int attempt = 0; attempt < 4 && got < size; attempt++) {
    WiFiClientSecure c;
    int code = 0;
    String range = got ? "Range: bytes=" + String(got) + "-\r\n" : String();
    if (!serverRequest(c, "GET", path.c_str(), "", code, true, false, nullptr, range) || code != (got ? 206 : 200)) {
      c.stop();
      Serial.printf("update: download HTTP %d (have %d)\n", code, got);
      vTaskDelay(pdMS_TO_TICKS(2000));
      continue;
    }
    uint32_t lastData = millis();
    while (got < size && millis() - lastData < 20000) {
      int avail = c.available();
      if (avail <= 0) { vTaskDelay(pdMS_TO_TICKS(10)); continue; }
      int n = c.read(img + got, std::min({4096, avail, size - got}));
      if (n > 0) { got += n; lastData = millis(); }
    }
    c.stop();
    if (got < size) Serial.printf("update: download stopped at %d of %d bytes, resuming\n", got, size);
  }
  if (got == size) return true;
  free(img);
  img = nullptr;
  return false;
}

// What the server offers (GET /device/update): downloaded, checked against its SHA-256, installed, restarted. Returns
// false if anything failed; true if it was up to date (or held back), with the reason in the developer menu.
static bool updateFromServer(JsonDocument &offer) {
  if (offer["version"].isNull()) {
    String reason = offer["reason"] | "Up to date";
    setUpdateMsg(reason);
    Serial.printf("update: server says %s\n", reason.c_str());
    return true;
  }
  String version = offer["version"] | "", sha = offer["sha256"] | "", path = offer["url"] | "";
  int size = offer["size"] | 0;
  const esp_partition_t *part = esp_ota_get_next_update_partition(nullptr);
  if (size <= 0 || !part || (size_t)size > part->size || !path.startsWith("/")) { setUpdateMsg("The server's offer makes no sense"); return false; }
  setUpdateMsg("Downloading " + version + "...");
  Serial.printf("update: downloading %s from the server (%d bytes)\n", version.c_str(), size);
  uint8_t *img;
  if (!downloadFromServer(path, size, img)) { setUpdateMsg("Download of " + version + " failed"); return false; }
  uint8_t digest[32];
  mbedtls_sha256(img, size, digest, 0);
  char hex[65];
  for (int i = 0; i < 32; i++) sprintf(hex + 2 * i, "%02x", digest[i]);
  if (sha != hex) {
    free(img);
    Serial.printf("update: %s's SHA-256 is %s, not %s\n", version.c_str(), hex, sha.c_str());
    setUpdateMsg(version + " arrived damaged (SHA-256), not installed");
    return false;
  }
  ackUpdate(true, "Installing " + version);  // now: a successful install restarts without coming back
  Serial.printf("update: installing %s\n", version.c_str());
  otaTag = "v" + version;
  otaMessage = true;
  vTaskDelay(pdMS_TO_TICKS(500));  // let loop() show the message first
  digitalWrite(2, LOW);            // backlight off for the flash writes
  bool ok = installUpdate(img, size);
  free(img);
  if (ok) {
    flushStorage(3000);
    esp_restart();
  }
  digitalWrite(2, HIGH);
  resyncWanted = true;
  setUpdateMsg("Installing " + version + " failed");
  return false;
}

// The server decides what an approved screen runs (its channel on the fleet page, a hold, no updates during a
// service unless asked). GitHub directly, as before, only for a screen without a token, a server too old to say
// (404), or a check asked for in the developer menu while the server is out of reach. `asked`: someone asked (the
// developer menu, or the fleet page's "update now").
static bool checkForUpdate(bool asked) {
  if (currentToken().length()) {
    WiFiClientSecure c;
    int st = 0;
    JsonDocument offer;
    bool ok = serverRequest(c, "GET", asked ? "/device/update?force=true" : "/device/update", "", st) && st == 200 &&
              !deserializeJson(offer, c);
    c.stop();
    if (ok) return updateFromServer(offer);
    if (st == 401) return false;  // enrolment takes over
    if (st != 404 && !asked) {
      setUpdateMsg("Check failed (server " + String(st) + ")");
      return false;
    }
  }
  String channel = conf.channel;
  if (channel == "off") { setUpdateMsg("Updates are off"); Serial.println("update: channel off"); return true; }
  bool beta = channel == "beta";
  WiFiClientSecure client;
  client.setInsecure();
  HTTPClient http;
  http.useHTTP10(true);
  http.setTimeout(15000);
  // Stable: the latest release (GitHub's "latest" skips pre-releases). Beta: the newest release of
  // any kind (the list is newest first).
  String api = String("https://api.github.com/repos/") + OTA_REPO + (beta ? "/releases?per_page=5" : "/releases/latest");
  if (!http.begin(client, api)) return false;
  http.addHeader("User-Agent", "GSBC.ElvantoDisplay");
  http.addHeader("Accept", "application/vnd.github+json");
  int code = http.GET();
  if (code != 200) { setUpdateMsg("Check failed (HTTP " + String(code) + ")"); Serial.printf("update: check HTTP %d\n", code); http.end(); return false; }
  JsonDocument one;
  one["tag_name"] = true;
  one["draft"] = true;
  one["assets"][0]["name"] = true;
  one["assets"][0]["browser_download_url"] = true;
  JsonDocument filter;
  if (beta) filter[0] = one;
  else filter = one;
  JsonDocument d;
  DeserializationError e = deserializeJson(d, http.getStream(), DeserializationOption::Filter(filter));
  http.end();
  if (e) { setUpdateMsg(String("Check failed (") + e.c_str() + ")"); Serial.printf("update: %s\n", e.c_str()); return false; }

  JsonObject rel;
  if (beta) {
    for (JsonObject r : d.as<JsonArray>()) if (!(r["draft"] | false)) { rel = r; break; }
  } else rel = d.as<JsonObject>();
  const char *tag = rel["tag_name"] | "";
  const char *v = *tag == 'v' ? tag + 1 : tag;
  // Beta installs whatever is newest, even an older version number (a stable release after the
  // pre-releases it came from). Stable installs a higher version, and replaces a pre-release (to
  // leave beta) or a local build. A local build flashed as 999.0.0 is never replaced on stable.
  bool runningBeta = strchr(FW_VERSION, '-') != nullptr;
  bool want = *tag && (beta ? strcmp(v, FW_VERSION) != 0
                            : versionNumber(tag) > versionNumber(FW_VERSION) || runningBeta);
  if (!want) {
    setUpdateMsg(String("Up to date (latest ") + (*tag ? tag : "none") + ")");
    Serial.printf("update: up to date on %s (%s, latest %s)\n", channel.c_str(), *FW_VERSION ? FW_VERSION : "local build", tag);
    return true;
  }
  String url;
  for (JsonObject a : rel["assets"].as<JsonArray>())
    if (strcmp(a["name"] | "", "firmware.bin") == 0) url = a["browser_download_url"] | "";
  if (!url.length()) { setUpdateMsg(String(tag) + " has no firmware"); Serial.printf("update: %s has no firmware.bin\n", tag); return false; }
  setUpdateMsg(String("Downloading ") + tag + "...");
  ackUpdate(true, String("Installing ") + tag);  // said now: a successful install restarts without coming back here

  // Download into PSRAM in the background (the display is undisturbed), then copy to flash in one
  // short burst (~5 s) with the backlight off, so the glitching isn't seen. If that fails, fall
  // through to the direct update below.
  uint8_t *img;
  int size;
  if (downloadUpdate(url, img, size)) {
    Serial.printf("update: installing %s\n", tag);
    otaTag = tag;
    otaMessage = true;
    vTaskDelay(pdMS_TO_TICKS(500));  // let loop() show the message first
    digitalWrite(2, LOW);            // backlight off for the flash writes
    bool ok = installUpdate(img, size);
    free(img);
    if (ok) {
      flushStorage(3000);
      esp_restart();
    }
    digitalWrite(2, HIGH);
    resyncWanted = true;
    Serial.println("update: install from PSRAM failed, updating directly");
  }

  Serial.printf("update: installing %s\n", tag);
  otaTag = tag;
  otaMessage = true;
  vTaskDelay(pdMS_TO_TICKS(300));  // let loop() show the message first

  WiFiClientSecure dl;
  dl.setInsecure();
  httpUpdate.setFollowRedirects(HTTPC_FORCE_FOLLOW_REDIRECTS);  // GitHub redirects to its CDN
  httpUpdate.rebootOnUpdate(true);
  t_httpUpdate_return r = httpUpdate.update(dl, url);
  // Only reached on failure (success reboots).
  Serial.printf("update: failed (%d) %s\n", r, httpUpdate.getLastErrorString().c_str());
  setUpdateMsg("Installing " + String(tag) + " failed");
  resyncWanted = true;  // the flash writes will have upset the panel
  return false;
}

// ---------- enrolment ----------
// A screen the server doesn't know (no token, or a revoked one) enrols: it asks for a code (POST /device/code),
// shows it with a QR code of the approve link, and asks for its token (POST /device/token) every few seconds until
// someone with the fleet permission approves it on their phone. RFC 8628's device flow. The fetch task runs it.
//
// The token is kept in internal flash (/devtoken), written once per approval, and read once at boot: not on the SD
// card (which can be taken out and read elsewhere) and not in config.json (which is copied to and from the card).
// A flash write stalls the panel, so afterFlashWrite() resyncs it.

static const char *TOKEN_FILE = "/devtoken";

struct Enrol {
  bool active = false;
  String code, url, note;
  uint8_t noteColor = 0;
};
static Enrol enrolState;               // under `lock`; drawn by loop()
static volatile bool enrolChanged = false;
static String screenName;              // as approved, for the developer menu (under `lock`)

static void loadToken() {
  if (!haveFlashFs) return;
  File f = LittleFS.open(TOKEN_FILE, "r");
  if (!f) return;
  String t = f.readString();
  f.close();
  t.trim();
  deviceToken = t;
  Serial.printf("enrol: token %s\n", t.length() ? "found" : "file empty");
}

static void saveToken(const String &t) {
  xSemaphoreTake(lock, portMAX_DELAY);
  deviceToken = t;
  xSemaphoreGive(lock);
  if (!haveFlashFs) return;
  File f = LittleFS.open(TOKEN_FILE, "w");
  if (f) { f.print(t); f.close(); }
  afterFlashWrite();
}

static void forgetToken() {
  xSemaphoreTake(lock, portMAX_DELAY);
  bool had = deviceToken.length() > 0;
  deviceToken = "";
  xSemaphoreGive(lock);
  if (!had) return;
  Serial.println("enrol: token refused by the server, forgotten");
  if (haveFlashFs && LittleFS.exists(TOKEN_FILE)) {
    LittleFS.remove(TOKEN_FILE);
    afterFlashWrite();
  }
}

static void showEnrol(bool active, const String &code, const String &url, const String &note, uint8_t color) {
  xSemaphoreTake(lock, portMAX_DELAY);
  enrolState.active = active;
  enrolState.code = code;
  enrolState.url = url;
  enrolState.note = note;
  enrolState.noteColor = color;
  enrolChanged = true;
  xSemaphoreGive(lock);
}

static bool postDevice(const char *path, const String &body, JsonDocument &res, int &status) {
  WiFiClientSecure c;
  bool ok = serverRequest(c, "POST", path, body, status, false) && !deserializeJson(res, c);
  c.stop();
  return ok;
}

static TaskHandle_t eventsTaskHandle = nullptr;

// One code, from asking for it until it is approved, turned away or expires. Returns with enrolWanted still set
// unless the screen was approved; the fetch task then calls it again for a new code.
static void enrol() {
  xSemaphoreTake(lock, portMAX_DELAY);
  status = "Waiting for approval";
  xSemaphoreGive(lock);
  JsonDocument req;
  req["mac"] = WiFi.macAddress();
  req["firmware"] = *FW_VERSION ? FW_VERSION : "local build";
  String body;
  serializeJson(req, body);
  JsonDocument res;
  int code = 0;
  if (!postDevice("/device/code", body, res, code) || code != 200) {
    Serial.printf("enrol: asking for a code failed (%d)\n", code);
    showEnrol(true, "", "", "Can't reach the server for a code. Trying again...", C_ERR);
    ulTaskNotifyTake(pdTRUE, pdMS_TO_TICKS(15000));
    return;
  }
  String deviceCode = res["device_code"] | "", userCode = res["user_code"] | "", url = res["verification_uri_complete"] | "";
  uint32_t interval = (res["interval"] | 5) * 1000UL, expires = millis() + (res["expires_in"] | 900) * 1000UL;
  Serial.printf("enrol: showing code %s\n", userCode.c_str());
  showEnrol(true, userCode, url, "Waiting for approval", C_DIM);

  JsonDocument poll;
  poll["device_code"] = deviceCode;
  String pollBody;
  serializeJson(poll, pollBody);
  bool unreachable = false;
  while ((int32_t)(millis() - expires) < 0) {
    vTaskDelay(pdMS_TO_TICKS(interval));
    if (WiFi.status() != WL_CONNECTED) continue;
    JsonDocument r;
    int st = 0;
    if (!postDevice("/device/token", pollBody, r, st)) {
      if (!unreachable) showEnrol(true, userCode, url, "Server unreachable, still trying", C_ERR);
      unreachable = true;
      continue;
    }
    if (unreachable) showEnrol(true, userCode, url, "Waiting for approval", C_DIM);
    unreachable = false;
    String err = r["error"] | "";
    if (st == 200 && r["access_token"].is<const char *>()) {
      saveToken(r["access_token"].as<String>());
      String name = r["name"] | "", station = r["station"] | "";
      xSemaphoreTake(lock, portMAX_DELAY);
      screenName = station.length() ? name + " (" + station + ")" : name;
      status = "";
      xSemaphoreGive(lock);
      Serial.printf("enrol: approved as %s\n", name.c_str());
      enrolWanted = false;
      showEnrol(false, "", "", "", C_DIM);
      if (eventsTaskHandle) xTaskNotifyGive(eventsTaskHandle);
      return;
    }
    if (err == "authorization_pending") continue;
    if (err == "slow_down") { interval += 5000; continue; }
    if (err == "access_denied") {
      Serial.println("enrol: turned away");
      showEnrol(true, "", "", "Turned away. A new code in a minute.", C_ERR);
      vTaskDelay(pdMS_TO_TICKS(60000));
      return;
    }
    Serial.printf("enrol: code ended (%s)\n", err.c_str());
    return;  // expired_token, invalid_grant: a new code
  }
}

// The print and developer codes, as the server's salted hashes (GET /device/codes), so a typed code is checked here
// at once instead of costing a ~2 s TLS handshake. Fetched with the roster (every 10 minutes); held in memory only.
// Only an approved screen gets them; one without falls back to asking the server each time.
struct Codes { String salt, print, dev; bool known = false; };
static Codes codes;  // under `lock`
static uint32_t codesAtMs = 0;

static String saltedHash(const String &salt, const String &code) {
  String in = salt + ":" + code;
  uint8_t out[32];
  mbedtls_sha256((const unsigned char *)in.c_str(), in.length(), out, 0);
  char hex[65];
  for (int i = 0; i < 32; i++) sprintf(hex + 2 * i, "%02x", out[i]);
  return String(hex);
}

static Codes currentCodes() {
  xSemaphoreTake(lock, portMAX_DELAY);
  Codes c = codes;
  xSemaphoreGive(lock);
  return c;
}

static void refreshCodes() {
  if (!currentToken().length() || (codes.known && millis() - codesAtMs < 10 * 60000UL)) return;
  WiFiClientSecure c;
  int st = 0;
  JsonDocument d;
  bool ok = serverRequest(c, "GET", "/device/codes", "", st) && st == 200 && !deserializeJson(d, c);
  c.stop();
  if (!ok) { Serial.printf("codes: fetch failed (%d)\n", st); return; }
  xSemaphoreTake(lock, portMAX_DELAY);
  codes.salt = d["salt"] | "";
  codes.print = d["print"] | "";
  codes.dev = d["dev"] | "";
  codes.known = codes.salt.length() > 0;
  codesAtMs = millis();
  xSemaphoreGive(lock);
}

// At boot, with a token: who the server says this screen is. A refused token is forgotten (serverRequest), so the
// next screen request enrols.
static void checkToken() {
  // No token: enrol now, though on site the server still answers without one (REQUIRE_DEVICE_AUTH off), so every
  // screen is approved before tokens are required.
  if (!currentToken().length()) { enrolWanted = true; return; }
  WiFiClientSecure c;
  int st = 0;
  JsonDocument d;
  bool ok = serverRequest(c, "GET", "/device/me", "", st) && st == 200 && !deserializeJson(d, c);
  c.stop();
  if (!ok) { Serial.printf("enrol: token check %d\n", st); return; }
  String name = d["name"] | "", station = d["station"] | "";
  xSemaphoreTake(lock, portMAX_DELAY);
  screenName = station.length() ? name + " (" + station + ")" : name;
  xSemaphoreGive(lock);
  Serial.printf("enrol: this is %s\n", name.c_str());
}

// The run sheet is fetched when the events stream says the server has a different version (it wakes
// this task), and otherwise every PLAN_POLL_MS as a fallback: often while the stream is down, rarely
// while it is up.
static const uint32_t PLAN_POLL_MS = 60000, PLAN_POLL_LINKED_MS = 15 * 60000UL;
static String sheetLoaded;  // the version of the last plan fetched (under `lock`)
enum Link : uint8_t { LINK_DOWN, LINK_TRYING, LINK_UP };
static volatile Link linkState = LINK_DOWN;  // the events stream, for the header's link icon
// Set while the developer menu scans for networks or tries a new one: the fetch task then leaves
// WiFi alone rather than reconnecting (which would cut the scan or the attempt short).
static volatile bool wifiHold = false;

static void refreshRoster();

// ---------- checklists: server ----------

// Fetches this screen's checklist (fetch task). 204: none. Sent ticks it already reflects stop being shown over it.
static void fetchChecklist() {
  clWanted = false;
  uint32_t t0 = millis();
  WiFiClientSecure c;
  int status;
  if (!serverRequest(c, "GET", "/device/checklist", "", status) || (status != 200 && status != 204)) {
    c.stop();
    if (status != 401) clWanted = true;  // tried again shortly
    clRetryMs = std::min<uint32_t>(clRetryMs * 2, 5 * 60000UL);
    Serial.printf("checklist: fetch failed (%d)\n", status);
    return;
  }
  char *buf = status == 200 ? (char *)heap_caps_malloc(CL_MAX, MALLOC_CAP_SPIRAM) : nullptr;
  size_t n = 0;
  while (buf && (c.connected() || c.available()) && n < CL_MAX && millis() - t0 < 15000) {
    int a = c.available();
    if (a > 0) n += c.read((uint8_t *)buf + n, std::min((size_t)a, CL_MAX - n));
    else vTaskDelay(pdMS_TO_TICKS(5));
  }
  if (n >= CL_MAX && c.available()) Serial.printf("checklist: bigger than %u KB, keeping the copy we have\n", CL_MAX / 1024);
  c.stop();
  JsonDocument filter(&psram), d(&psram);
  filter["version"] = true;
  if (status == 200 && (!buf || deserializeJson(d, (const char *)buf, n, DeserializationOption::Filter(filter)))) {
    free(buf);
    clWanted = true;
    clRetryMs = std::min<uint32_t>(clRetryMs * 2, 5 * 60000UL);
    Serial.printf("checklist: unreadable, trying again in %u s\n", clRetryMs / 1000);
    return;
  }
  xSemaphoreTake(lock, portMAX_DELAY);
  if (status == 200 && !clJson) clJson = (char *)heap_caps_malloc(CL_MAX, MALLOC_CAP_SPIRAM);
  if (status == 200 && clJson) { memcpy(clJson, buf, n); clLen = n; clVersion = d["version"] | ""; }
  else { clLen = 0; clVersion = ""; }
  for (size_t i = 0; i < clQueue.size();)
    if (clQueue[i].sent && (int32_t)(t0 - clQueue[i].sentMs) >= 0) clQueue.erase(clQueue.begin() + i);
    else i++;
  clChanged = true;
  queueChecklistSave();
  String v = clVersion;
  xSemaphoreGive(lock);
  free(buf);
  clRetryMs = 5000;
  Serial.printf("checklist: %s\n", v.length() ? v.c_str() : "none");
}

// Posts queued ticks and checks, oldest first (events task). False if one couldn't be sent (it stays queued). One the
// server refuses (gone from the checklist, another station's) is dropped.
static bool postActions() {
  // A sent one shows until a checklist fetched after it arrives; without one (the stream is down), for ten minutes.
  xSemaphoreTake(lock, portMAX_DELAY);
  for (size_t i = 0; i < clQueue.size();)
    if (clQueue[i].sent && millis() - clQueue[i].sentMs > 10 * 60000UL) clQueue.erase(clQueue.begin() + i);
    else i++;
  xSemaphoreGive(lock);
  for (int n = 0; n < 4 && clUnsent; n++) {
    xSemaphoreTake(lock, portMAX_DELAY);
    ClAction a;
    bool any = false;
    for (auto &x : clQueue) if (!x.sent) { a = x; any = true; break; }
    if (!any) clUnsent = false;
    xSemaphoreGive(lock);
    if (!any) return true;
    JsonDocument r;
    r["service"] = a.service;
    if (a.kind == 'k') { r["person"] = a.task; r["station"] = a.station; r["verdict"] = a.verdict; r["at"] = a.at; }
    else if (a.kind == 'm') r["on"] = a.done;
    else r["task"] = a.task;
    if (a.kind == 't') { r["done"] = a.done; r["at"] = a.at; }
    else if (a.kind != 'k' && a.kind != 'm') r["reopen"] = a.kind == 'r';
    String body;
    serializeJson(r, body);
    WiFiClientSecure c;
    int code;
    bool reached = serverRequest(c, "POST", a.kind == 't' ? "/device/tick" : a.kind == 'k' ? "/device/checkin" : a.kind == 'm' ? "/device/director" : "/device/check", body, code);
    c.stop();
    bool ok = reached && code >= 200 && code < 300;
    bool refused = reached && code >= 400 && code < 500 && code != 401 && code != 408 && code != 429;
    Serial.printf("checklist: %c %s %s (%d)\n", a.kind, a.task.c_str(), ok ? "sent" : refused ? "refused" : "FAIL", code);
    xSemaphoreTake(lock, portMAX_DELAY);
    for (size_t i = 0; i < clQueue.size(); i++)
      if (clQueue[i].seq == a.seq) {
        if (ok) { clQueue[i].sent = true; clQueue[i].sentMs = millis(); }
        else if (refused) clQueue.erase(clQueue.begin() + i);
        break;
      }
    if (ok || refused) queueTicksSave();
    xSemaphoreGive(lock);
    if (!ok && !refused) return false;
  }
  return true;
}

static void fetchTask(void *) {
  uint32_t lastUpdateCheck = 0;
  bool updateChecked = false, tokenChecked = false;
  for (;;) {
    if (WiFi.status() != WL_CONNECTED) {
      if (wifiHold) { vTaskDelay(pdMS_TO_TICKS(500)); continue; }
      xSemaphoreTake(lock, portMAX_DELAY);
      status = "WiFi reconnecting...";
      xSemaphoreGive(lock);
      WiFi.setAutoReconnect(true);  // a WiFi scan may have turned it off
      WiFi.reconnect();
      vTaskDelay(pdMS_TO_TICKS(5000));
      continue;
    }
    // On every boot (so a reboot updates) and every OTA_CHECK_MS after. A local (USB) build has no
    // version, so any release replaces it. To test a local build without that, flash it with a high
    // version: FW_VERSION=999.0.0 pio run -t upload
    if (!updateChecked || updateNow || updateSoon || millis() - lastUpdateCheck > OTA_CHECK_MS) {
      bool asked = updateNow;
      updateChecked = true;
      updateNow = updateSoon = false;
      lastUpdateCheck = millis();
      bool ok = checkForUpdate(asked);
      xSemaphoreTake(lock, portMAX_DELAY);
      String outcome = updateMsg;
      xSemaphoreGive(lock);
      ackUpdate(ok, outcome);  // only if the fleet page asked
    }
    if (!tokenChecked) { tokenChecked = true; checkToken(); }
    if (enrolWanted) { enrol(); continue; }
    // The checklist when /events says it changed; the run sheet when it did, or every poll interval.
    static uint32_t planAtMs = 0, planWaitMs = 0, clTriedMs = 0;
    if (clWanted && (!clTriedMs || millis() - clTriedMs > clRetryMs)) { clTriedMs = millis() | 1; fetchChecklist(); }
    if (!planStale && planAtMs && millis() - planAtMs < planWaitMs) {
      uint32_t wait = planWaitMs - (millis() - planAtMs);
      ulTaskNotifyTake(pdTRUE, pdMS_TO_TICKS(clWanted ? std::min<uint32_t>(wait, 5000) : wait));
      continue;
    }
    planStale = false;
    Plan p;
    time_t fetched = 0;
    String err;
    bool ok = fetchPlan(p, fetched, err);
    xSemaphoreTake(lock, portMAX_DELAY);
    if (ok) {
      static bool first = true;
      if (first) {
        first = false;
        resyncWanted = true;                       // boot activity has settled
        esp_ota_mark_app_valid_cancel_rollback();  // this firmware works; keep it
      }
      sheetLoaded = p.version;
      incoming = p;
      hasIncoming = true;
      lastOk = fetched ? fetched : time(nullptr);
      status = "";
    } else {
      status = err;
      fetchFails++;
      lastFetchErr = err;
    }
    xSemaphoreGive(lock);
    Serial.printf("fetch: %s %s\n", ok ? "ok" : "FAIL", err.c_str());
    if (ok) { refreshRoster(); refreshCodes(); }
    // Failures (often a truncated response) retry soon; a version change from the stream wakes it early.
    planAtMs = millis() | 1;
    planWaitMs = !ok ? 5000 : linkState == LINK_UP ? PLAN_POLL_LINKED_MS : PLAN_POLL_MS;
  }
}

// ---------- events ----------
// The server pushes over server-sent events (GET /events): a `data:` line of {"service", "done",
// "sheet", "fetched"} on connecting and whenever any of it changes, and a ping comment every 15 s.
// `done` is how far through the service we are, shared by every display: the last item swiped done
// (everything above it counts as done; the next item is the current one). `sheet` is the run sheet's
// version: when it differs from ours, the fetch task is woken to fetch it.
//
// A swipe shows at once and is posted (POST /progress, on its own connection) straight away by this
// same task; the server then pushes it to every display. Nothing heard for STALE_MS means the
// connection has quietly died: reconnect.

static const uint32_t STALE_MS = 40000, RETRY_MAX_MS = 30000;
// Shared with the events task (under `lock`).
static String postService, postDone;  // a local swipe still to send
static bool postPending = false;
static String serverService, serverDone;
static bool hasServerProgress = false;

static void applyProgress(JsonDocument &d) {
  if (postPending) return;  // a newer local swipe is still to go; the server will echo it back
  serverService = d["service"] | "";
  serverDone = d["done"] | "";
  hasServerProgress = true;
}

// Posts a pending swipe, if any. Returns false if it failed (it stays pending).
static bool postSwipe() {
  xSemaphoreTake(lock, portMAX_DELAY);
  bool post = postPending;
  String body;
  if (post) {
    JsonDocument r;
    r["service"] = postService;
    r["done"] = postDone;
    serializeJson(r, body);
    postPending = false;
  }
  xSemaphoreGive(lock);
  if (!post) return true;

  WiFiClientSecure c;
  int code;
  JsonDocument d;
  // 409: the server's service has moved on; its reply is still the current state.
  bool ok = serverRequest(c, "POST", "/progress", body, code) && (code == 200 || code == 409) && !deserializeJson(d, c);
  c.stop();
  xSemaphoreTake(lock, portMAX_DELAY);
  if (ok) applyProgress(d);
  else if (!postPending) postPending = true;  // try again (unless a newer swipe replaced it)
  xSemaphoreGive(lock);
  Serial.printf("progress: post %s (%d)\n", ok ? "ok" : "FAIL", code);
  return ok;
}

// This screen's state, for the server's fleet page (POST /device/state): sent STATE_FIRST_MS after the events stream
// connects and every STATE_MS after. Not at once: at boot the fetch task's requests follow the stream's, and a third
// TLS connection beside two open ones runs out of memory. A report that couldn't connect, or met a server error, is
// tried again in STATE_RETRY_MS; any other answer (a server too old to take reports: 404) waits STATE_MS. Only an
// approved screen's report is kept, so one without a token sends nothing (a 401 would start an enrolment of its own).
// The server works out LAN or tunnel itself.
static const uint32_t STATE_FIRST_MS = 15000, STATE_RETRY_MS = 30000, STATE_MS = 5 * 60000UL;

static const char *resetCode() {
  switch (esp_reset_reason()) {
    case ESP_RST_POWERON: return "power-on";
    case ESP_RST_SW: return "software";
    case ESP_RST_PANIC: return "panic";
    case ESP_RST_INT_WDT: case ESP_RST_TASK_WDT: case ESP_RST_WDT: return "watchdog";
    case ESP_RST_BROWNOUT: return "brownout";
    case ESP_RST_EXT: return "external";
    default: return "other";
  }
}

// Returns false if it is worth trying again soon.
static bool postState() {
  if (!currentToken().length()) return true;
  JsonDocument r;
  r["firmware"] = *FW_VERSION ? FW_VERSION : "local build";
  r["channel"] = conf.channel;
  r["rssi"] = WiFi.RSSI();
  r["ssid"] = WiFi.SSID();
  r["bssid"] = WiFi.BSSIDstr();  // which access point: a network can have several
  r["wifi_ch"] = WiFi.channel();
  xSemaphoreTake(lock, portMAX_DELAY);
  r["fetch_fails"] = fetchFails;
  if (lastFetchErr.length()) r["fetch_err"] = lastFetchErr;
  xSemaphoreGive(lock);
  r["uptime"] = (uint32_t)(esp_timer_get_time() / 1000000);
  r["reset"] = resetCode();
  r["sd"] = storeIsSd ? (sdBad ? "failing" : "ok") : "none";
  if (storeIsSd) r["sd_gb"] = sdGb;
  // Measured before this request's own handshake, so it shows what the screen runs with.
  r["heap"] = ESP.getFreeHeap();
  r["heap_lowest"] = ESP.getMinFreeHeap();
  r["heap_largest"] = heap_caps_get_largest_free_block(MALLOC_CAP_INTERNAL);
  r["psram"] = ESP.getFreePsram();
  String body;
  serializeJson(r, body);
  WiFiClientSecure c;
  int code = 0;
  serverRequest(c, "POST", "/device/state", body, code);
  c.stop();
  if (code != 204) Serial.printf("state: report failed (%d)\n", code);
  return code > 0 && code < 500;
}

// ---------- commands ----------
// The fleet page asks things of a screen (identify, restart, set its update channel, update now); they arrive in the
// events stream's state line as "cmds": [{"cmd", "id", "arg"}] and each is acknowledged (POST /device/ack) with what
// came of it. The server sends an unacknowledged command again a minute later and on every reconnect, so one already
// handled is only acknowledged again. A restart is acknowledged first and happens only if that got through: otherwise
// the resend would restart it twice.

struct Command { String kind, id, arg; };
static std::vector<Command> commandsDue;  // from handleEvent; both run on the events task
struct Handled { String id, result; bool ok = false; };
static Handled handled[4];
static int handledNext = 0;
static String updateCommandId;  // under `lock`: an "update now" whose outcome is still to be acknowledged
static volatile uint32_t identifyUntil = 0;
static volatile bool identifyWanted = false;

// True once the server has it (or no longer wants it: 404, the command expired).
static bool postAck(const String &id, bool ok, const String &result) {
  JsonDocument r;
  r["id"] = id;
  r["ok"] = ok;
  r["result"] = result;
  String body;
  serializeJson(r, body);
  // A command often arrives as the stream connects, while the fetch task holds another connection: the handshake
  // then runs out of internal RAM (code 0). Try again shortly rather than wait a minute for the server's resend.
  int code = 0;
  for (int attempt = 0; attempt < 3 && code == 0; attempt++) {
    if (attempt) vTaskDelay(pdMS_TO_TICKS(2000));
    WiFiClientSecure c;
    serverRequest(c, "POST", "/device/ack", body, code);
    c.stop();
  }
  Serial.printf("command: %s acknowledged (%d): %s\n", id.c_str(), code, result.c_str());
  return code == 204 || code == 404;
}

static void remember(const String &id, bool ok, const String &result) {
  handled[handledNext] = {id, result, ok};
  handledNext = (handledNext + 1) % 4;
}

static void ackUpdate(bool ok, const String &result) {
  xSemaphoreTake(lock, portMAX_DELAY);
  String id = updateCommandId;
  updateCommandId = "";
  xSemaphoreGive(lock);
  if (!id.length()) return;
  remember(id, ok, result);
  postAck(id, ok, result);
}

static bool serverAnswers();

// The fleet page's "move to another WiFi network", the developer menu's safe switch without the menu: the new network
// is saved only once joined and the server answers through it; otherwise back to the old one. The events stream drops
// meanwhile, and the outcome is acknowledged over whichever network the screen ends up on.
static String moveWifi(const String &ssid, const String &pass, bool &ok) {
  ok = false;
  if (wifiHold) return "The developer menu is using the WiFi; try again when it's closed";
  if (ssid == conf.ssid && pass == conf.pass && WiFi.status() == WL_CONNECTED) { ok = true; return "Already on " + ssid; }
  String prevSsid = conf.ssid, prevPass = conf.pass;
  wifiHold = true;  // the fetch task leaves WiFi alone
  Serial.printf("wifi: trying %s (from the fleet page)\n", ssid.c_str());
  WiFi.disconnect();
  vTaskDelay(pdMS_TO_TICKS(100));
  WiFi.begin(ssid.c_str(), pass.c_str());
  bool sawDown = false, joined = false;
  uint32_t t0 = millis();
  while (millis() - t0 < 30000 && !joined) {
    vTaskDelay(pdMS_TO_TICKS(250));
    bool up = WiFi.status() == WL_CONNECTED;
    if (!up) sawDown = true;
    joined = up && sawDown && (WiFi.SSID() == ssid || !WiFi.SSID().length());
  }
  bool reached = false;
  for (int i = 0; joined && !reached && i < 4; i++) {
    reached = serverAnswers();
    if (!reached) vTaskDelay(pdMS_TO_TICKS(3000));
  }
  if (reached) {
    conf.ssid = ssid;
    conf.pass = pass;
    saveConfig();
    wifiHold = false;
    ok = true;
    Serial.printf("wifi: switched to %s, server reachable, saved\n", ssid.c_str());
    return "Joined " + ssid + ", the server answers through it, saved";
  }
  Serial.printf("wifi: %s %s, back to %s\n", ssid.c_str(), joined ? "has no route to the server" : "failed", prevSsid.c_str());
  WiFi.disconnect();
  vTaskDelay(pdMS_TO_TICKS(100));
  WiFi.begin(prevSsid.c_str(), prevPass.c_str());
  for (uint32_t t1 = millis(); millis() - t1 < 30000 && WiFi.status() != WL_CONNECTED;) vTaskDelay(pdMS_TO_TICKS(250));
  wifiHold = false;
  return joined ? "Joined " + ssid + " but the server didn't answer through it. Not saved, back on " + prevSsid
                : "Couldn't join " + ssid + " (wrong password, or out of range). Not saved, back on " + prevSsid;
}

static void runCommand(const Command &cmd) {
  for (auto &h : handled)
    if (h.id == cmd.id) { postAck(h.id, h.ok, h.result); return; }
  Serial.printf("command: %s %s\n", cmd.kind.c_str(), cmd.kind == "wifi" ? "(network)" : cmd.arg.c_str());
  if (cmd.kind == "identify") {
    identifyUntil = millis() + 30000;
    identifyWanted = true;
    remember(cmd.id, true, "Shown for 30 s");
    postAck(cmd.id, true, "Shown for 30 s");
  } else if (cmd.kind == "restart") {
    if (!postAck(cmd.id, true, "Restarting")) return;
    flushStorage(3000);
    esp_restart();
  } else if (cmd.kind == "channel") {
    bool ok = cmd.arg == "stable" || cmd.arg == "beta" || cmd.arg == "off";
    if (ok) saveChannel(cmd.arg);
    String result = ok ? "Updates: " + cmd.arg : "Unknown channel " + cmd.arg;
    remember(cmd.id, ok, result);
    postAck(cmd.id, ok, result);
  } else if (cmd.kind == "update") {
    // The fetch task checks, and acknowledges with the outcome (ackUpdate).
    xSemaphoreTake(lock, portMAX_DELAY);
    updateCommandId = cmd.id;
    xSemaphoreGive(lock);
    updateNow = true;
    if (fetchTaskHandle) xTaskNotifyGive(fetchTaskHandle);
  } else if (cmd.kind == "wifi") {
    JsonDocument a;
    bool ok = false;
    String result = deserializeJson(a, cmd.arg) ? String("The network didn't come through") : moveWifi(a["ssid"] | "", a["pass"] | "", ok);
    remember(cmd.id, ok, result);
    postAck(cmd.id, ok, result);
  } else {
    remember(cmd.id, false, "This firmware doesn't know " + cmd.kind);
    postAck(cmd.id, false, "This firmware doesn't know " + cmd.kind);
  }
}

static void runCommands() {
  while (!commandsDue.empty()) {
    Command cmd = commandsDue.front();
    commandsDue.erase(commandsDue.begin());
    runCommand(cmd);
  }
}

static void handleEvent(const String &line) {
  if (!line.startsWith("data:")) return;  // pings (": ping") and anything else
  JsonDocument d;
  if (deserializeJson(d, line.c_str() + 5)) return;
  for (JsonObject c : d["cmds"].as<JsonArray>())
    commandsDue.push_back({c["cmd"] | "", c["id"] | "", c["arg"] | ""});
  // The version the server wants this screen on, now (it leaves it blank during a service): a different one starts a
  // check, at most every 10 minutes for the same version, so a failing download doesn't loop.
  String fw = d["fw"] | "";
  static String nudged;
  static uint32_t nudgedMs = 0;
  if (fw.length() && fw != FW_VERSION && (fw != nudged || millis() - nudgedMs > 10 * 60000UL)) {
    nudged = fw;
    nudgedMs = millis();
    Serial.printf("update: the server has %s for this screen\n", fw.c_str());
    updateSoon = true;
    if (fetchTaskHandle) xTaskNotifyGive(fetchTaskHandle);
  }
  // Who this screen is, as the fleet page names it: a rename or a new station shows at once, not at the next restart.
  if (d["me"].is<const char *>()) {
    String me = d["me"].as<const char *>();
    xSemaphoreTake(lock, portMAX_DELAY);
    bool renamed = me.length() && me != screenName;
    if (renamed) screenName = me;
    xSemaphoreGive(lock);
    if (renamed) Serial.printf("enrol: this is now %s\n", me.c_str());
  }
  String sheet = d["sheet"] | "";
  time_t fetched = d["fetched"] | 0L;
  xSemaphoreTake(lock, portMAX_DELAY);
  applyProgress(d);
  bool stale = sheet.length() && sheet != sheetLoaded;
  if (!stale && fetched) lastOk = fetched;  // our copy is what the server last had from Elvanto
  // The checklist's version (only an approved screen hears it): another fetches it; "" means there is none now.
  bool clStale = false;
  if (d["cl"].is<const char *>()) {
    String cl = d["cl"].as<const char *>();
    if (cl != clVersion && !cl.length()) { clLen = 0; clVersion = ""; clChanged = true; queueChecklistSave(); }
    clStale = cl != clVersion && cl.length();
  }
  xSemaphoreGive(lock);
  if (stale) planStale = true;
  if (clStale) clWanted = true;
  if ((stale || clStale) && fetchTaskHandle) xTaskNotifyGive(fetchTaskHandle);
}

static void eventsTask(void *) {
  uint32_t retryMs = 1000;
  for (;;) {
    if (WiFi.status() != WL_CONNECTED) {
      linkState = LINK_DOWN;
      ulTaskNotifyTake(pdTRUE, pdMS_TO_TICKS(1000));
      continue;
    }
    postSwipe();
    postActions();
    linkState = LINK_TRYING;
    WiFiClientSecure c;
    int code;
    bool chunked = false;
    if (!serverRequest(c, "GET", "/events", "", code, true, true, &chunked) || code != 200) {
      c.stop();
      linkState = LINK_DOWN;
      Serial.printf("events: connect failed (%d), retry in %u s\n", code, retryMs / 1000);
      uint32_t t0 = millis();
      // A swipe or an approval (enrol) wakes it early; otherwise back off.
      while (millis() - t0 < retryMs && !postPending && !clUnsent)
        if (ulTaskNotifyTake(pdTRUE, pdMS_TO_TICKS(retryMs))) { retryMs = 500; break; }
      retryMs = min(retryMs * 2, RETRY_MAX_MS);
      continue;
    }
    linkState = LINK_UP;
    retryMs = 1000;
    Serial.printf("events: connected%s (heap %u, largest %u)\n", chunked ? ", chunked" : "", ESP.getFreeHeap(),
                  heap_caps_get_largest_free_block(MALLOC_CAP_INTERNAL));
    uint32_t heard = millis(), postFailedMs = 0, actFailedMs = 0, stateAt = millis(), stateWait = STATE_FIRST_MS;
    String line, size;
    long chunkLeft = chunked ? -1 : LONG_MAX;  // -1: reading a chunk's size line; -2: the CRLF after a chunk
    while (c.connected() || c.available()) {
      if (postPending && (!postFailedMs || millis() - postFailedMs > 1000))
        postFailedMs = postSwipe() ? 0 : (millis() | 1);
      if (clUnsent && (!actFailedMs || millis() - actFailedMs > 5000))
        actFailedMs = postActions() ? 0 : (millis() | 1);
      while (c.available()) {
        int ch = c.read();
        if (ch < 0) break;
        heard = millis();
        if (chunkLeft == -1 || chunkLeft == -2) {  // chunk framing, not the stream's own bytes
          if (ch != '\n') { if (chunkLeft == -1 && ch != '\r') size += (char)ch; continue; }
          if (chunkLeft == -2) { chunkLeft = -1; continue; }
          chunkLeft = strtol(size.c_str(), nullptr, 16);
          size = "";
          if (chunkLeft == 0) { c.stop(); break; }  // the server ended the stream
          continue;
        }
        if (chunked && --chunkLeft == 0) chunkLeft = -2;
        if (ch == '\n') { handleEvent(line); line = ""; }
        else if (ch != '\r' && line.length() < 2048) line += (char)ch;
      }
      runCommands();
      if (millis() - stateAt > stateWait) {
        stateWait = postState() ? STATE_MS : STATE_RETRY_MS;
        stateAt = millis();
      }
      if (millis() - heard > STALE_MS) { Serial.println("events: nothing heard, reconnecting"); break; }
      if (dropStream) { dropStream = false; Serial.println("events: closing the stream to free memory for new connections"); break; }
      ulTaskNotifyTake(pdTRUE, pdMS_TO_TICKS(50));  // a swipe wakes it at once
    }
    c.stop();
    linkState = LINK_TRYING;
    Serial.println("events: disconnected");
  }
}

// ---------- layout ----------

static std::vector<String> wrap(const String &text, const lgfx::IFont *font, int maxW) {
  std::vector<String> lines;
  meas.setFont(font);
  int pos = 0;
  while (pos <= (int)text.length()) {
    int nl = text.indexOf('\n', pos);
    String para = text.substring(pos, nl < 0 ? text.length() : nl);
    pos = (nl < 0) ? text.length() + 1 : nl + 1;
    String line;
    int i = 0;
    while (i < (int)para.length()) {
      int sp = para.indexOf(' ', i);
      String word = para.substring(i, sp < 0 ? para.length() : sp);
      i = (sp < 0) ? para.length() : sp + 1;
      String trial = line.length() ? line + " " + word : word;
      if (meas.textWidth(trial) <= maxW || !line.length()) line = trial;
      else { lines.push_back(line); line = word; }
    }
    lines.push_back(line);
  }
  return lines;
}

static String fmtTime(time_t t, bool ampm = false) {
  struct tm l;
  localtime_r(&t, &l);
  char b[16];
  int h = l.tm_hour % 12; if (!h) h = 12;
  if (ampm) snprintf(b, sizeof b, "%d:%02d%s", h, l.tm_min, l.tm_hour < 12 ? "am" : "pm");
  else snprintf(b, sizeof b, "%d:%02d", h, l.tm_min);
  return b;
}

static std::vector<int> itemY;   // top of each item in content
static int contentH = 0;
static int itemsEnd = 0;         // bottom of the last item in content
// Progress as this display shows it (UI loop only). It only counts for the service it belongs to.
static String doneService, doneId;
static int doneIdx = -1, liveIdx = -1;

static int doneIndex() {
  if (!doneId.length() || doneService != plan.service) return -1;
  for (size_t i = 0; i < plan.items.size(); i++)
    if (!plan.items[i].heading && plan.items[i].id == doneId) return i;
  return -1;
}

// The item after the last done one is current; with nothing done, nothing is.
static int liveIndex(int done) {
  if (done < 0) return -1;
  for (size_t i = done + 1; i < plan.items.size(); i++)
    if (!plan.items[i].heading) return i;
  return -1;
}

// One pass to measure (s == nullptr), another to draw.
static int layout(LGFX_Sprite *s, time_t now) {
  const auto *fTitle = &fonts::FreeSansBold12pt7b;
  const auto *fSmall = &fonts::FreeSans9pt7b;
  const int textW = W - TEXT_X - 16;
  int y = 0;
  if (!s) itemY.clear();
  for (size_t i = 0; i < plan.items.size(); i++) {
    const Item &x = plan.items[i];
    if (!s) itemY.push_back(y);
    if (x.heading) {
      int h = 46;
      if (s) {
        s->fillRect(0, y, W, h, C_HEADING);
        s->setFont(fSmall);
        s->setTextColor(C_ACCENT);
        String t = x.title; t.toUpperCase();
        s->drawString(t, 16, y + 15);
      }
      y += h;
      continue;
    }
    auto titleLines = wrap(x.title, fTitle, textW);
    auto descLines = x.desc.length() ? wrap(x.desc, fSmall, textW) : std::vector<String>();
    auto songLines = x.song.length() ? wrap(x.song, fSmall, textW) : std::vector<String>();
    int h = 14 + titleLines.size() * 30 + songLines.size() * 22 + descLines.size() * 22 + 14;
    if (s) {
      bool live = (int)i == liveIdx;
      bool done = (int)i <= doneIdx;
      if (live) {
        s->fillRect(0, y, W, h, C_LIVE);
        s->fillRect(0, y, 7, h, C_ACCENT);
      }
      int ty = y + 14;
      s->setFont(fTitle);
      s->setTextColor(done ? C_FAINT : (live ? C_ACCENT : C_TEXT));
      for (auto &l : titleLines) { s->drawString(l, TEXT_X, ty); ty += 30; }
      s->setFont(fSmall);
      s->setTextColor(done ? C_FAINT : C_SONG);
      for (auto &l : songLines) { s->drawString(l, TEXT_X, ty); ty += 22; }
      s->setTextColor(done ? C_FAINT : C_DIM);
      for (auto &l : descLines) { s->drawString(l, TEXT_X, ty); ty += 22; }
      s->drawFastHLine(16, y + h - 1, W - 32, C_RULE);
    }
    y += h;
  }
  itemsEnd = y;
  // Running firmware version, centred under the last item.
  if (s) {
    s->setFont(&fonts::FreeSans9pt7b);
    s->setTextColor(C_FAINT);
    s->setTextDatum(textdatum_t::top_center);
    String fw = *FW_VERSION ? String("Firmware v") + FW_VERSION : String("Firmware: local build");
    if (conf.channel != "stable") fw += "  (updates: " + conf.channel + ")";
    s->drawString(fw, W / 2, y + 16);
    s->setTextDatum(textdatum_t::top_left);
  }
  return y + 52;
}

static void publishContent(int next, int h);

// Allocate the off-screen content sprite (native layout, drawn in portrait).
static LGFX_Sprite &newContent(int h) {
  h = (h + 1) & ~1;  // even, so scroll offsets stay byte-aligned in the 4-bit rows
  int next = contentCur ^ 1;
  LGFX_Sprite &s = contentSpr[next];
  s.deleteSprite();
  s.setPsram(true);
  s.setColorDepth(lgfx::palette_4bit);
  if (!s.createSprite(h, W)) {
    Serial.printf("sprite alloc failed (%d px)\n", h);
    s.createSprite(VIEW_H, W);
  }
  s.setRotation(1);
  s.setTextDatum(textdatum_t::top_left);  // sprites are reused; message() leaves it centred
  // Clear in strips with a pause between: one ~0.5 MB fill hogs PSRAM long enough for the
  // display refill to miss its deadline, which shows as a glitch whenever the list is redrawn.
  for (int y = 0; y < s.height(); y += 64) {
    s.fillRect(0, y, W, 64, C_BG);
    delay(1);
  }
  return s;
}

static bool followWanted = false;  // the current item changed: bring it into view when idle

static void rebuildContent(time_t now) {
  doneIdx = doneIndex();
  int was = liveIdx;
  liveIdx = liveIndex(doneIdx);
  if (liveIdx != was && liveIdx >= 0) followWanted = true;
  int h = max(layout(nullptr, now), VIEW_H);
  LGFX_Sprite &s = newContent(h);
  layout(&s, now);
  publishContent(contentCur ^ 1, s.height());
}

static void publishHeader(int next);
struct Checklist;
static String clHeaderTitle(), clHeaderWhen(), clHeaderWho();
static String fitHead(const String &s, const lgfx::IFont *font, int maxW);
static String clStatusLine(time_t now, uint8_t &color);

static void drawHeader(time_t now, const String &st) {
  int next = headerCur ^ 1;
  LGFX_Sprite &header = headerSpr[next];
  header.fillScreen(C_HEADER);
  header.setTextDatum(textdatum_t::top_left);
  if (checklistMode) {
    // The checklist tab's header: the station, then the service.
    header.setFont(&fonts::FreeSansBold18pt7b);
    header.setTextColor(C_TEXT);
    String title = clHeaderTitle();
    header.drawString(title, 16, 18);
    int wx = 16 + header.textWidth(title) + 14;
    header.setFont(&fonts::FreeSans12pt7b);
    if (clHeaderWho().length() && W - 130 - wx > 60) {  // who's rostered on this station
      header.setTextColor(C_DIM);
      header.drawString(fitHead(clHeaderWho(), &fonts::FreeSans12pt7b, W - 130 - wx), wx, 26);
    }
    header.setTextColor(C_ACCENT);
    header.drawString(clHeaderWhen(), 16, 62);
  } else if (plan.items.empty()) {
    header.setFont(&fonts::FreeSansBold18pt7b);
    header.setTextColor(C_TEXT);
    header.drawString("Run Sheet", 16, 18);
  } else {
    // The service's name, beside the clock: large if it fits, else smaller ("Wednesday Night Service" doesn't fit at
    // 18 pt), and only then cut short, with "...".
    header.setTextColor(C_TEXT);
    const int room = W - 130;
    String name = plan.name;
    meas.setFont(&fonts::FreeSansBold18pt7b);
    if (meas.textWidth(name) <= room) {
      header.setFont(&fonts::FreeSansBold18pt7b);
      header.drawString(name, 16, 18);
    } else {
      meas.setFont(&fonts::FreeSansBold12pt7b);
      if (meas.textWidth(name) > room) {
        while (name.length() > 3 && meas.textWidth(name + "...") > room) name = name.substring(0, name.length() - 1);
        name.trim();
        name += "...";
      }
      header.setFont(&fonts::FreeSansBold12pt7b);
      header.drawString(name, 16, 24);
    }

    struct tm l;
    localtime_r(&plan.start, &l);
    char b[40];
    strftime(b, sizeof b, "%a %e %b", &l);
    String when = String(b) + "   " + fmtTime(plan.start, true);
    header.setFont(&fonts::FreeSans12pt7b);
    header.setTextColor(C_ACCENT);
    header.drawString(when, 16, 62);
  }

  // clock
  header.setFont(&fonts::FreeSansBold12pt7b);
  header.setTextColor(C_TEXT);
  header.setTextDatum(textdatum_t::top_right);
  header.drawString(fmtTime(now, true), W - 16, 22);
  header.setTextDatum(textdatum_t::top_left);

  header.setFont(&fonts::FreeSans9pt7b);
  String line;
  if (st.length()) { header.setTextColor(C_ERR); line = st; }
  else if (checklistMode) {
    uint8_t color;
    line = clStatusLine(now, color);
    header.setTextColor(color);
  } else {
    header.setTextColor(C_DIM);
    long left = plan.start && now > 1700000000 ? (long)(plan.start - now) : -1;
    if (left > 0 && left <= 3 * 3600) {
      // Counting down to the start, for walk-in music and the stream: in the accent colour, instead of the count.
      long m = (left + 59) / 60;
      header.setTextColor(C_ACCENT);
      line = "Starts in " + (m >= 60 ? String(m / 60) + " h " + (m % 60 ? String(m % 60) + " min" : String()) : String(m) + " min");
      line.trim();  // the link icon shows whether it's current; "updated" won't fit beside this
    } else {
      int n = 0; for (auto &x : plan.items) if (!x.heading) n++;
      line = String(n) + " items";
      if (lastOk) line += "  -  updated " + fmtTime(lastOk, true);
    }
  }
  header.drawString(line, 16, 100);

  // WiFi strength: a dot and three arcs, lit by RSSI (all dim when disconnected).
  meas.setFont(&fonts::FreeSans9pt7b);
  int wx = 16 + meas.textWidth(line) + 20, wy = 115;
  int rssi = WiFi.status() == WL_CONNECTED ? WiFi.RSSI() : -127;
  int bars = rssi >= -60 ? 3 : rssi >= -70 ? 2 : rssi >= -80 ? 1 : 0;
  header.fillCircle(wx, wy, 2, bars ? C_TEXT : C_FAINT);
  for (int i = 1; i <= 3; i++)
    header.fillArc(wx, wy, 4 * i + 2, 4 * i, 225, 315, i <= bars ? C_TEXT : C_FAINT);
  // Link to the server (the events stream): two chain links, green when connected, yellow while
  // connecting, red when not.
  Link lk = linkState;
  uint8_t lc = lk == LINK_UP ? C_OK : lk == LINK_TRYING ? C_WARN : C_ERR;
  int lx = wx + 20, ly = wy - 9;
  for (int k = 0; k < 2; k++) {
    header.drawRoundRect(lx + k, ly + k, 14 - 2 * k, 9 - 2 * k, 4 - k, lc);
    header.drawRoundRect(lx + 9 + k, ly + k, 14 - 2 * k, 9 - 2 * k, 4 - k, lc);
  }
  // A red SD card after the link, only once the card has failed a write or read.
  if (sdBad) {
    int sx = lx + 32, sy = wy - 13;
    header.fillRoundRect(sx, sy, 12, 15, 2, C_ERR);
    header.fillTriangle(sx, sy, sx + 4, sy, sx, sy + 4, C_HEADER);  // clipped corner
    for (int i = 0; i < 3; i++) header.drawFastVLine(sx + 5 + 2 * i, sy + 1, 4, C_HEADER);  // contacts
  }
  // People icon (tap for the roster), left of the printer; lit while the roster is up. The schedule's only.
  if (checklistMode) { header.drawFastHLine(0, HEADER_H - 1, W, C_RULE); publishHeader(next); return; }
  int ix = W - 112;
  uint8_t back = rosterMode ? C_ACCENT : C_DIM, front = rosterMode ? C_ACCENT : C_TEXT;
  header.fillCircle(ix + 24, 69, 6, back);
  header.fillRoundRect(ix + 14, 78, 20, 16, 7, back);
  header.fillCircle(ix + 12, 73, 9, C_HEADER);  // gap around the one in front
  header.fillRoundRect(ix - 1, 81, 26, 20, 9, C_HEADER);
  header.fillCircle(ix + 12, 73, 7, front);
  header.fillRoundRect(ix + 1, 83, 22, 16, 7, front);
  // Printer icon (tap for the print screen), under the clock.
  int pxl = W - 54, pyt = 62;
  header.drawRect(pxl + 8, pyt, 22, 10, C_DIM);            // paper in
  header.fillRoundRect(pxl, pyt + 10, 38, 18, 4, C_DIM);   // body
  header.fillRect(pxl + 8, pyt + 22, 22, 14, C_TEXT);      // paper out
  header.drawFastHLine(0, HEADER_H - 1, W, C_RULE);
  publishHeader(next);
}

static void message(const String &a, const String &b = "") {
  LGFX_Sprite &s = newContent(VIEW_H);
  s.setTextDatum(textdatum_t::middle_center);
  s.setFont(&fonts::FreeSansBold12pt7b);
  s.setTextColor(C_TEXT);
  s.drawString(a, W / 2, VIEW_H / 2 - 16);
  s.setFont(&fonts::FreeSans9pt7b);
  s.setTextColor(C_DIM);
  s.drawString(b, W / 2, VIEW_H / 2 + 18);
  publishContent(contentCur ^ 1, VIEW_H);
}

// The fleet page's "identify": this screen's name, as big as it goes, so it can be found at the desk. A tap or 30 s
// puts the run sheet back.
static void drawIdentify() {
  xSemaphoreTake(lock, portMAX_DELAY);
  String name = screenName.length() ? screenName : String("This screen");
  xSemaphoreGive(lock);
  String station;
  int open = name.lastIndexOf(" (");
  if (open > 0 && name.endsWith(")")) { station = name.substring(open + 2, name.length() - 1); name = name.substring(0, open); }
  LGFX_Sprite &s = newContent(VIEW_H);
  s.fillRect(0, 0, W, VIEW_H, C_ACCENT);
  s.setTextDatum(textdatum_t::middle_center);
  s.setTextColor(C_BG);
  s.setFont(&fonts::FreeSansBold24pt7b);
  s.setTextSize(name.length() <= 10 ? 1.5f : 1.0f);
  s.drawString(name, W / 2, VIEW_H / 2 - 30);
  s.setTextSize(1);
  s.setFont(&fonts::FreeSans18pt7b);
  if (station.length()) s.drawString(station, W / 2, VIEW_H / 2 + 40);
  s.setFont(&fonts::FreeSans12pt7b);
  s.drawString("Found from the fleet page. Tap to close.", W / 2, VIEW_H - 40);
  publishContent(contentCur ^ 1, VIEW_H);
}

// The enrolment page: a QR code of the approve link (dark modules on a light square, as phone cameras expect), the
// address to type instead, the code itself, and how it's going.
static void drawEnrol(const Enrol &e) {
  LGFX_Sprite &s = newContent(VIEW_H);
  s.setTextDatum(textdatum_t::top_center);
  s.setFont(&fonts::FreeSansBold18pt7b);
  s.setTextColor(C_TEXT);
  s.drawString("Approve this screen", W / 2, 28);
  int y = 86;
  if (e.url.length()) {
    static uint8_t modules[512];
    QRCode qr;
    bool made = false;
    for (uint8_t v = 5; v <= 8 && !made; v++)
      made = lgfx_qrcode_getBufferSize(v) <= sizeof modules && lgfx_qrcode_initText(&qr, modules, v, ECC_MEDIUM, e.url.c_str()) == 0;
    if (made) {
      const int quiet = 4, side = 360;
      int scale = side / (qr.size + 2 * quiet), px = scale * (qr.size + 2 * quiet), x0 = (W - px) / 2;
      s.fillRect(x0, y, px, px, C_TEXT);
      for (int my = 0; my < qr.size; my++)
        for (int mx = 0; mx < qr.size; mx++)
          if (lgfx_qrcode_getModule(&qr, mx, my)) s.fillRect(x0 + (quiet + mx) * scale, y + (quiet + my) * scale, scale, scale, C_BG);
      y += px + 22;
    }
    s.setFont(&fonts::FreeSans12pt7b);
    s.setTextColor(C_DIM);
    s.drawString("Scan it with your phone, or open", W / 2, y);
    s.setTextColor(C_TEXT);
    s.drawString(String(PUBLIC_HOST) + "/approve", W / 2, y + 30);
    s.setFont(&fonts::FreeSansBold24pt7b);
    s.setTextColor(C_ACCENT);
    s.drawString(e.code, W / 2, y + 72);
    y += 140;
  }
  s.setFont(&fonts::FreeSans12pt7b);
  s.setTextColor(e.noteColor);
  s.drawString(e.note, W / 2, y);
  publishContent(contentCur ^ 1, VIEW_H);
}

// ---------- panel ----------

// What the bounce callback shows. The loop writes `pending`; the ISR copies it to `active`
// at the start of each frame, so a frame never mixes two scroll positions.
struct Frame {
  const uint8_t *content = nullptr;  // 4-bit native rows, `stride` bytes each
  int stride = 0;
  int srcX = 0;                      // native column (pixel) shown at the top of the view
  const uint8_t *header = nullptr;   // 4-bit native rows, `hstride` bytes each
  int hstride = 0;
  int viewH = H - HEADER_H;          // the content's height; the tabs fill what the header leaves
  const uint8_t *tabs = nullptr;     // 4-bit native rows, `tstride` bytes each
  int tstride = 0;
  int bar0 = -1, bar1 = -1;          // scrollbar span, native columns
  // An item being swiped: view columns sh0..sh1 (even) come from `shift` rows over, so it moves
  // sideways; what it uncovers is filled with palette colour `fill`.
  int sh0 = 0, sh1 = 0, shift = 0;
  uint8_t fill = 0;
};
static Frame pending, active;
static portMUX_TYPE frameMux = portMUX_INITIALIZER_UNLOCKED;
static volatile uint32_t frameCount = 0;
static uint16_t barColor;
static uint16_t DRAM_ATTR pal565[16];  // byte-swapped RGB565 (the data pins are byte-swapped)
static uint32_t DRAM_ATTR lut2[256];   // one 4-bit byte -> two pixels, first pixel in the high nibble

static void buildLut() {
  for (int i = 0; i < 16; i++) {
    uint16_t c = i < (int)(sizeof PALETTE / 3) ? lgfx::color565(PALETTE[i][0], PALETTE[i][1], PALETTE[i][2]) : 0;
    pal565[i] = (c >> 8) | (c << 8);
  }
  for (int b = 0; b < 256; b++) lut2[b] = pal565[b >> 4] | (uint32_t)pal565[b & 15] << 16;
  barColor = pal565[C_FAINT];
}

// Expand n (even) 4-bit pixels starting at pixel x0 of `row` into dst (4-byte aligned).
static inline void IRAM_ATTR expand4(uint16_t *dst, const uint8_t *row, int x0, int n) {
  uint32_t *d = (uint32_t *)dst;
  const uint8_t *p = row + (x0 >> 1);
  n >>= 1;
  if (!(x0 & 1)) {
    // Byte loads to reach 4-byte alignment, then whole words (4 bytes = 8 pixels) at a time.
    while (n && ((uintptr_t)p & 3)) { *d++ = lut2[*p++]; n--; }
    const uint32_t *w = (const uint32_t *)p;
    for (; n >= 4; n -= 4, d += 4) {
      uint32_t v = *w++;
      d[0] = lut2[v & 0xFF];
      d[1] = lut2[(v >> 8) & 0xFF];
      d[2] = lut2[(v >> 16) & 0xFF];
      d[3] = lut2[v >> 24];
    }
    p = (const uint8_t *)w;
    while (n--) *d++ = lut2[*p++];
  } else {  // not reached while scroll offsets stay even
    for (int i = 0; i < n; i++) d[i] = lut2[(uint8_t)(p[i] << 4 | p[i + 1] >> 4)];
  }
}
static esp_lcd_panel_handle_t panel = nullptr;
// 480 / 24 = 20 chunks. Each refill (~400 us) must beat 24 lines of scan-out (~760 us), and at
// every frame start the driver fills two of them inside the vertical blanking (see porches).
static const int BOUNCE_ROWS = 24;

// Refill timing, reported with the frame rate (each refill must beat BOUNCE_ROWS lines of scan-out).
static volatile uint32_t dbgMaxCycles = 0, dbgSumCycles = 0, dbgCalls = 0;

static bool IRAM_ATTR onBounceImpl(void *buf, int pos_px, int len_bytes);
static bool IRAM_ATTR onBounce(esp_lcd_panel_handle_t, void *buf, int pos_px, int len_bytes, void *) {
  uint32_t c0 = esp_cpu_get_cycle_count();
  bool r = onBounceImpl(buf, pos_px, len_bytes);
  uint32_t c = esp_cpu_get_cycle_count() - c0;
  if (c > dbgMaxCycles) dbgMaxCycles = c;
  dbgSumCycles += c;
  dbgCalls++;
  return r;
}

// Set by the "pattern" test command over USB serial: the whole panel white, for a camera to find its corners.
static volatile bool testWhite = false;

static bool IRAM_ATTR onBounceImpl(void *buf, int pos_px, int len_bytes) {
  if (pos_px == 0) {
    portENTER_CRITICAL_ISR(&frameMux);
    active = pending;
    portEXIT_CRITICAL_ISR(&frameMux);
    frameCount++;
  }
  if (testWhite) {
    // White, with a black square in the portrait top-left corner so the camera can tell which way up the screen is.
    // Native row r, pixel i is portrait (r, H-1-i): that corner is the first rows' last pixels.
    memset(buf, 0xff, len_bytes);
    uint16_t *d = (uint16_t *)buf;
    for (int r = pos_px / H, n = 0; n < len_bytes / (H * 2); r++, n++)
      if (r < 80) memset(d + n * H + H - 80, 0, 80 * 2);
    return false;
  }
  uint16_t *dst = (uint16_t *)buf;
  int row = pos_px / H, rows = len_bytes / (H * 2);
  for (int r = 0; r < rows; r++, row++, dst += H) {
    const int vh = active.viewH;
    if (!active.content) memset(dst, 0, vh * 2);
    else if (!active.shift) expand4(dst, active.content + row * active.stride, active.srcX, vh);
    else {
      // Same number of pixels as the plain case, just three runs, so it costs the same.
      const uint8_t *src = active.content + row * active.stride;
      int a = active.sh0, b = active.sh1, sr = row - active.shift;
      expand4(dst, src, active.srcX, a);
      if (sr >= 0 && sr < W) expand4(dst + a, active.content + sr * active.stride, active.srcX + a, b - a);
      else {
        uint32_t f = lut2[active.fill * 17], *d = (uint32_t *)(dst + a);
        for (int i = 0; i < (b - a) / 2; i++) d[i] = f;
      }
      expand4(dst + b, src, active.srcX + b, vh - b);
    }
    if (row >= W - 5 && row < W - 2)
      for (int x = active.bar0; x >= 0 && x < active.bar1; x++) dst[x] = barColor;
    if (active.header) expand4(dst + vh, active.header + row * active.hstride, 0, HEADER_H);
    else memset(dst + vh, 0, HEADER_H * 2);
    if (vh + HEADER_H < H) {
      if (active.tabs) expand4(dst + vh + HEADER_H, active.tabs + row * active.tstride, 0, H - vh - HEADER_H);
      else memset(dst + vh + HEADER_H, 0, (H - vh - HEADER_H) * 2);
    }
  }
  return false;
}

static void waitFrame() {
  uint32_t f = frameCount, t0 = millis();
  while (frameCount - f < 2 && millis() - t0 < 200) delay(1);
}

static void initPanel() {
  // Data pins B0..B4, G0..G5, R0..R4. LovyanGFX sprites store RGB565 byte-swapped, so the two
  // bytes' pins are swapped here (i ^ 8) instead of swapping every pixel.
  static const int pins[16] = {15, 7, 6, 5, 4, 9, 46, 3, 8, 16, 1, 14, 21, 47, 48, 45};
  esp_lcd_rgb_panel_config_t cfg = {};
  cfg.clk_src = LCD_CLK_SRC_DEFAULT;
  cfg.timings.pclk_hz = 27000000;  // ~59 Hz refresh; below ~55 Hz the panel visibly flickers
  cfg.timings.h_res = H;
  cfg.timings.v_res = W;
  cfg.timings.hsync_front_porch = 8;
  cfg.timings.hsync_pulse_width = 2;
  cfg.timings.hsync_back_porch = 43;
  // At each frame start the driver prefills two bounce buffers (~0.8 ms, slower while booting)
  // after the vsync pulse, so the back porch must outlast that (45 lines = ~1.4 ms); too short and
  // the frame starts a chunk late (image shifted and wrapped).
  cfg.timings.vsync_front_porch = 8;
  cfg.timings.vsync_pulse_width = 2;
  cfg.timings.vsync_back_porch = 45;
  cfg.timings.flags.hsync_idle_low = 1;
  cfg.timings.flags.vsync_idle_low = 1;
  cfg.timings.flags.pclk_active_neg = 1;
  cfg.data_width = 16;
  cfg.bits_per_pixel = 16;
  cfg.bounce_buffer_size_px = H * BOUNCE_ROWS;
  cfg.hsync_gpio_num = 39;
  cfg.vsync_gpio_num = 40;
  cfg.de_gpio_num = 41;
  cfg.pclk_gpio_num = 42;
  cfg.disp_gpio_num = -1;
  for (int i = 0; i < 16; i++) cfg.data_gpio_nums[i] = pins[i ^ 8];
  cfg.flags.no_fb = 1;

  if (panel) esp_lcd_panel_del(panel);
  ESP_ERROR_CHECK(esp_lcd_new_rgb_panel(&cfg, &panel));
  esp_lcd_rgb_panel_event_callbacks_t cbs = {};
  cbs.on_bounce_empty = onBounce;
  ESP_ERROR_CHECK(esp_lcd_rgb_panel_register_event_callbacks(panel, &cbs, nullptr));
  ESP_ERROR_CHECK(esp_lcd_panel_reset(panel));
  ESP_ERROR_CHECK(esp_lcd_panel_init(panel));

  pinMode(2, OUTPUT);
  digitalWrite(2, HIGH);  // backlight fully on: no PWM, no flicker
}

// ---------- touch (GT911) ----------

static uint8_t gtAddr = 0;

static bool gtWrite(uint16_t reg, uint8_t v) {
  Wire.beginTransmission(gtAddr);
  Wire.write(reg >> 8); Wire.write(reg & 0xFF); Wire.write(v);
  return Wire.endTransmission() == 0;
}

static bool gtRead(uint16_t reg, uint8_t *buf, int n) {
  Wire.beginTransmission(gtAddr);
  Wire.write(reg >> 8); Wire.write(reg & 0xFF);
  if (Wire.endTransmission(false) != 0) return false;
  if (Wire.requestFrom((int)gtAddr, n) != n) return false;
  for (int i = 0; i < n; i++) buf[i] = Wire.read();
  return true;
}

static void initTouch() {
  pinMode(38, OUTPUT);
  digitalWrite(38, LOW); delay(10);
  digitalWrite(38, HIGH); delay(60);
  Wire.begin(19, 20, 400000);
  for (uint8_t a : {0x5D, 0x14}) {
    Wire.beginTransmission(a);
    if (Wire.endTransmission() == 0) { gtAddr = a; break; }
  }
  Serial.printf("GT911 %s 0x%02X\n", gtAddr ? "found at" : "not found", gtAddr);
}

// Returns true while touched; *x/*y in native panel coordinates.
static bool readTouch(int *x, int *y) {
  static bool down = false;
  static int lx, ly;
  if (!gtAddr) return false;
  uint8_t st;
  if (!gtRead(0x814E, &st, 1)) return down;
  if (st & 0x80) {  // new report ready
    int n = st & 0x0F;
    if (n) {
      uint8_t p[4];
      if (gtRead(0x8150, p, 4)) { lx = p[0] | p[1] << 8; ly = p[2] | p[3] << 8; }
    }
    down = n > 0;
    gtWrite(0x814E, 0);
  }
  *x = lx; *y = ly;
  return down;
}

// Touch is polled on core 0 so its I2C interrupts never delay the display refill on core 1.
static volatile bool touchDown = false;
static volatile int touchX = 0, touchY = 0;

// A gesture typed over USB serial, for testing from a computer with a camera on the panel (see pollSerial):
// pressed for injMs while moving from (injX1, injY1) to (injX2, injY2), portrait pixels, then let go.
static volatile uint32_t injStart = 0, injMs = 0;
static volatile int injX1, injY1, injX2, injY2;

// A tap, caught here every 5 ms rather than by the UI loop, which can be busy drawing for longer than a quick tap
// lasts: pressed and let go within 800 ms, never more than 24 px from where it went down. pollTap() takes it.
static volatile bool tapReady = false;
static volatile int tapX = 0, tapY = 0;  // portrait

static inline int touchPortraitX(int y);
static void watchTap(bool down, int x, int y) {
  static bool was = false, moved = false;
  static int sx, sy;
  static uint32_t t0;
  if (down && !was) { sx = x; sy = y; t0 = millis(); moved = false; }
  if (down && (abs(x - sx) >= 24 || abs(y - sy) >= 24)) moved = true;
  if (!down && was && !moved && millis() - t0 < 800) { tapX = sx; tapY = sy; tapReady = true; }
  was = down;
}

static void touchTask(void *) {
  initTouch();  // installs the I2C driver (and its interrupt) on this core
  for (;;) {
    if (injMs) {
      uint32_t t = millis() - injStart, ms = injMs;
      float f = t >= ms ? 1.0f : (float)t / ms;
      int px = injX1 + (int)((injX2 - injX1) * f), py = injY1 + (int)((injY2 - injY1) * f);
      touchX = H - 1 - py;  // the inverse of the portrait mapping (touchPortraitX, H - 1 - touchX)
      touchY = px;
      touchDown = t < ms;
      watchTap(t < ms, px, py);
      if (t >= ms + 100) injMs = 0;  // let go for a moment before the panel's own touches count again
      vTaskDelay(pdMS_TO_TICKS(5));
      continue;
    }
    int x, y;
    bool d = readTouch(&x, &y);
    touchX = x;
    touchY = y;
    touchDown = d;
    watchTap(d, touchPortraitX(y), H - 1 - x);
    vTaskDelay(pdMS_TO_TICKS(5));
  }
}

// ---------- scrolling ----------

static float scrollY = 0, velocity = 0;
static int dragLastY = 0;

// Portrait x from the touch panel's native y. If taps land mirrored left-to-right, use (W - 1 - y).
// (A swipe works in either direction, so it doesn't depend on this.)
static inline int touchPortraitX(int y) { return y; }

static int maxScroll() { return max(0, contentH - VIEW_H); }

// The item following a swipe (-1: none) and how far it has moved (portrait px, + is right).
static int dragItem = -1;
static float dragOffset = 0;
static uint8_t dragFill = C_BG;

// Sets the frame's swipe fields for the current content, scroll offset `s` (even) and drag.
// Called with frameMux held.
static void setShift(Frame &f, int s) {
  f.shift = 0;
  int off = (int)dragOffset;
  if (dragItem < 0 || dragItem >= (int)itemY.size() || !off) return;
  int top = itemY[dragItem];
  int bot = dragItem + 1 < (int)itemY.size() ? itemY[dragItem + 1] : itemsEnd;
  // Content y is view column VIEW_H + s - 1 - y (see publishScroll), so the item's rows [top, bot)
  // are view columns [VIEW_H + s - bot, VIEW_H + s - top), clipped to the view.
  int a = constrain(VIEW_H + s - bot, 0, VIEW_H) & ~1;
  int b = constrain(VIEW_H + s - top, 0, VIEW_H) & ~1;
  if (b <= a) return;
  f.sh0 = a;
  f.sh1 = b;
  f.shift = constrain(off, -W, W);
  f.fill = dragFill;
}

static void publishContent(int next, int h) {
  contentCur = next;
  contentH = h;
  scrollY = constrain(scrollY, 0.0f, (float)maxScroll());
  portENTER_CRITICAL(&frameMux);
  pending.content = (const uint8_t *)contentSpr[next].getBuffer();
  pending.stride = contentSpr[next].bufferLength() / W;
  pending.srcX = contentH - VIEW_H - ((int)scrollY & ~1);  // must match the new stride in the same frame
  pending.viewH = VIEW_H;  // as do the view's height (setTabs) and the content drawn for it
  pending.bar0 = pending.bar1 = -1;
  setShift(pending, (int)scrollY & ~1);
  portEXIT_CRITICAL(&frameMux);
  waitFrame();  // the old sprite may be reused after this
}

static void publishTabs(int next) {
  portENTER_CRITICAL(&frameMux);
  pending.tabs = (const uint8_t *)tabsSpr[next].getBuffer();
  pending.tstride = tabsSpr[next].bufferLength() / W;
  portEXIT_CRITICAL(&frameMux);
  tabsCur = next;
}

static void publishHeader(int next) {
  portENTER_CRITICAL(&frameMux);
  pending.header = (const uint8_t *)headerSpr[next].getBuffer();
  pending.hstride = headerSpr[next].bufferLength() / W;
  portEXIT_CRITICAL(&frameMux);
  headerCur = next;
}

static void publishScroll() {
  // Portrait row topH() + v shows content row scrollY + v, which is native column
  // (contentH - 1 - scrollY - v); the view's native columns run 0..VIEW_H-1 bottom-up.
  int s = (int)scrollY & ~1;  // even: whole bytes of the 4-bit rows (fast path in expand4)
  int bar0 = -1, bar1 = -1;
  if (maxScroll() > 0) {
    int barH = max(40, VIEW_H * VIEW_H / contentH);
    int barY = (int)((VIEW_H - barH) * (scrollY / maxScroll()));
    bar0 = VIEW_H - barY - barH;
    bar1 = VIEW_H - barY;
  }
  portENTER_CRITICAL(&frameMux);
  pending.srcX = contentH - VIEW_H - s;
  pending.bar0 = bar0;
  pending.bar1 = bar1;
  setShift(pending, s);
  portEXIT_CRITICAL(&frameMux);
}

// The (index of the) item at content y, or -1 below the last one.
static int itemAt(int cy) {
  if (cy < 0 || cy >= itemsEnd) return -1;
  int i = (int)itemY.size() - 1;
  while (i > 0 && itemY[i] > cy) i--;
  return i;
}

// A touch becomes a scroll (mostly vertical) or a swipe (mostly sideways) once it has moved a
// little. A swipe of SWIPE_PX or more, let go, is reported as the content y it started at.
static const int SWIPE_PX = 80;
static int swipeDx = 0;  // the last swipe's sideways travel (+ is right)

static int updateScroll(float dt) {
  enum Gesture { NONE, UNDECIDED, SCROLL, SWIPE };
  static Gesture g = NONE;
  static int sx, sy, lastX;
  bool touched = touchDown;
  int px = touchPortraitX(touchY), py = H - 1 - touchX;  // portrait
  int swipe = -1;
  if (touched) {
    if (g == NONE) { g = UNDECIDED; sx = lastX = px; sy = dragLastY = py; velocity = 0; }
    if (g == UNDECIDED) {
      int dx = abs(px - sx), dy = abs(py - sy);
      if (dy > 12 && dy >= dx) g = SCROLL;              // picks up the movement so far
      else if (dx > 20 && dx > 2 * dy) {
        g = SWIPE;
        int i = itemAt((int)scrollY + sy - topH());
        dragItem = !rosterMode && !checklistMode && sy >= topH() && i >= 0 && !plan.items[i].heading ? i : -1;
      }
    }
    if (g == SCROLL) {
      int dy = py - dragLastY;
      scrollY -= dy;
      if (dt > 0) velocity = 0.5f * velocity + 0.5f * (-dy / dt);  // smoothed for flings
      dragLastY = py;
    }
    lastX = px;
    if (g == SWIPE && dragItem >= 0) {
      dragOffset = lastX - sx;
      dragFill = abs(lastX - sx) >= SWIPE_PX ? C_LIVE : C_BG;  // tinted: letting go will act
    }
  } else if (g != NONE) {
    if (g == SWIPE && abs(lastX - sx) >= SWIPE_PX && sy >= topH()) { swipe = (int)scrollY + sy - topH(); swipeDx = lastX - sx; }
    g = NONE;
  } else if (fabsf(velocity) > 5) {
    scrollY += velocity * dt;
    velocity *= powf(0.05f, dt);  // fling decay
  } else {
    velocity = 0;
  }
  // Let go: the item slides back into place (after any redraw, so it returns in its new colours).
  if (g == NONE && dragItem >= 0) {
    dragOffset *= powf(0.0001f, dt);  // ~0.4 s
    if (fabsf(dragOffset) < 2) { dragOffset = 0; dragItem = -1; }
  }
  scrollY = constrain(scrollY, 0.0f, (float)maxScroll());
  return swipe;
}

// ---------- following the current item ----------
// When the current item changes, every display scrolls to it, with up to two done items above it
// for context, unless someone has touched that display in the last FOLLOW_IDLE_MS (it waits for
// them). A display left alone for RETURN_IDLE_MS goes back to the current item as well.

static const uint32_t FOLLOW_IDLE_MS = 8000, RETURN_IDLE_MS = 30000;
static uint32_t lastTouchMs = 0;
static bool following = false;  // easing towards the current item

// Where the view should start for the current item, or -1 with nothing current.
static int followTarget() {
  if (liveIdx < 0 || liveIdx >= (int)itemY.size()) return -1;
  int top = liveIdx, above = 0;
  for (int i = liveIdx - 1; i >= 0 && above < 2; i--)
    if (!plan.items[i].heading) { top = i; above++; }
  return constrain(itemY[top], 0, maxScroll());
}

static void updateFollow(uint32_t ms, float dt) {
  if (touchDown || velocity != 0) { lastTouchMs = ms; following = false; return; }
  int target = followTarget();
  if (target < 0) { following = false; return; }
  uint32_t idle = ms - lastTouchMs;
  if (!following && ((followWanted && idle >= FOLLOW_IDLE_MS) || (idle >= RETURN_IDLE_MS && fabsf(scrollY - target) >= 2))) {
    following = true;
    followWanted = false;
  }
  if (!following) return;
  float d = target - scrollY;
  if (fabsf(d) < 2) { scrollY = target; following = false; return; }
  float step = d * (1 - powf(0.002f, dt));  // eases in over about half a second
  if (fabsf(step) < 1) step = d > 0 ? 1 : -1;
  scrollY += step;
}

// A swipe on an item that isn't done marks it (and everything above) done; on a done item it brings
// that item (and everything below) back.
static void swipeItem(int cy, time_t now) {
  int i = itemAt(cy);
  if (i < 0 || plan.items[i].heading || !plan.service.length()) return;
  int nd = i;
  if (i <= doneIdx) {
    nd = -1;
    for (int j = i - 1; j >= 0; j--)
      if (!plan.items[j].heading) { nd = j; break; }
  }
  doneService = plan.service;
  doneId = nd >= 0 ? plan.items[nd].id : String();
  xSemaphoreTake(lock, portMAX_DELAY);
  postService = doneService;
  postDone = doneId;
  postPending = true;
  xSemaphoreGive(lock);
  if (eventsTaskHandle) xTaskNotifyGive(eventsTaskHandle);
  Serial.printf("swipe: %s item %d\n", nd == i ? "done" : "undone", i);
  rebuildContent(now);
}

// ---------- print ----------
// Tap the printer icon in the header for the print screen: copies, a 4-6 digit code on a keypad,
// then Print. The server checks the code (with a lockout) and sends the PDF to the printer.

// A tap: short press that barely moved. Reports where it started, in portrait screen coordinates.
static bool pollTap(int &tx, int &ty) {
  if (!tapReady) return false;
  tx = tapX; ty = tapY;
  tapReady = false;
  return true;
}

struct Btn {
  int x, y, w, h;
  bool hit(int px, int py) const { return px >= x && px < x + w && py >= y && py < y + h; }
};
// In content coordinates (portrait, 0 = top of the area below the header).
static const Btn B_MINUS{170, 92, 64, 56}, B_PLUS{346, 92, 64, 56};
static const Btn B_CANCEL{20, 590, 210, 62}, B_PRINT{250, 590, 210, 62};
static const char *KEYS = "123456789C0<";  // C = clear, < = delete
static Btn keyBtn(int i) { return {60 + (i % 3) * 124, 262 + (i / 3) * 80, 112, 70}; }

static bool printMode = false;
static int printFails = 0;
static uint32_t printLockedUntil = 0;
static volatile bool printBusy = false, printDone = false;
static String printJob, printResult;  // the request body; the outcome (under `lock`)
static bool printResultOk = false;
static String pinEntry, printMsg;
static uint8_t printMsgColor = C_DIM;
static int printCopies = 1;
static uint32_t printIdleMs = 0, printCloseAt = 0;
static float savedScroll = 0;

static int pinDigits() { return pinLength >= 4 && pinLength <= 6 ? pinLength : 6; }
static bool pinReady() { return pinLength >= 4 && pinLength <= 6 ? (int)pinEntry.length() == pinLength : pinEntry.length() >= 4; }

static void button(LGFX_Sprite &s, const Btn &b, const char *label, uint8_t bg, uint8_t fg, const lgfx::IFont *font) {
  s.fillRoundRect(b.x, b.y, b.w, b.h, 10, bg);
  s.setFont(font);
  s.setTextColor(fg);
  s.setTextDatum(textdatum_t::middle_center);
  s.drawString(label, b.x + b.w / 2, b.y + b.h / 2);
}

static void drawPrintScreen() {
  LGFX_Sprite &s = newContent(VIEW_H);
  s.setTextDatum(textdatum_t::top_left);
  s.setFont(&fonts::FreeSansBold12pt7b);
  s.setTextColor(C_TEXT);
  s.drawString("Print run sheet", 20, 22);
  s.setFont(&fonts::FreeSans9pt7b);
  s.setTextColor(C_DIM);
  s.drawString(plan.name + ", 3 to a page", 20, 56);

  s.setFont(&fonts::FreeSansBold12pt7b);
  s.setTextColor(C_TEXT);
  s.setTextDatum(textdatum_t::middle_left);
  s.drawString("Pages", 20, B_MINUS.y + B_MINUS.h / 2);
  button(s, B_MINUS, "-", C_HEADING, printCopies > 1 ? C_TEXT : C_FAINT, &fonts::FreeSansBold18pt7b);
  button(s, B_PLUS, "+", C_HEADING, printCopies < 20 ? C_TEXT : C_FAINT, &fonts::FreeSansBold18pt7b);
  s.setFont(&fonts::FreeSansBold18pt7b);
  s.setTextDatum(textdatum_t::middle_center);
  s.drawString(String(printCopies), (B_MINUS.x + B_MINUS.w + B_PLUS.x) / 2, B_MINUS.y + B_MINUS.h / 2);

  // Code: a box per digit (as many as the server's code has), a dot per digit entered.
  int boxes = pinDigits(), x0 = (W - (boxes * 54 - 10)) / 2;
  for (int i = 0; i < boxes; i++) {
    int x = x0 + i * 54, y = 170;
    s.drawRoundRect(x, y, 44, 44, 8, i < (int)pinEntry.length() ? C_ACCENT : C_RULE);
    if (i < (int)pinEntry.length()) s.fillCircle(x + 22, y + 22, 7, C_TEXT);
  }
  s.setFont(&fonts::FreeSans9pt7b);
  s.setTextColor(printMsgColor);
  s.drawString(printMsg.length() ? printMsg : String("Enter the print code"), W / 2, 236);

  for (int i = 0; i < 12; i++) {
    char k = KEYS[i];
    const char *label = k == 'C' ? "Clear" : k == '<' ? "Del" : nullptr;
    char d[2] = {k, 0};
    button(s, keyBtn(i), label ? label : d, C_HEADING, C_TEXT, label ? &fonts::FreeSans12pt7b : &fonts::FreeSansBold18pt7b);
  }
  button(s, B_CANCEL, "Cancel", C_HEADING, C_TEXT, &fonts::FreeSansBold12pt7b);
  bool ready = pinReady();
  button(s, B_PRINT, "Print", ready ? C_ACCENT : C_HEADING, ready ? C_BG : C_FAINT, &fonts::FreeSansBold12pt7b);
  s.setTextDatum(textdatum_t::top_left);
  publishContent(contentCur ^ 1, VIEW_H);
}

static void openPrint() {
  printMode = true;
  printDone = false;  // an outcome from before it was last closed
  pinEntry = "";
  printMsg = "";
  printMsgColor = C_DIM;
  printCopies = 1;
  printCloseAt = 0;
  printIdleMs = millis();
  savedScroll = scrollY;
  scrollY = 0;
  velocity = 0;
  drawPrintScreen();
}

static void closePrint(time_t now) {
  printMode = false;
  pinEntry = "";  // don't keep the code around
  scrollY = savedScroll;
  rebuildContent(now);
}

// A print whose code was checked here goes to the server from a task of its own, so the screen stays usable
// meanwhile; loop() shows the result when it comes (printDone).

static void printTask(void *) {
  WiFiClientSecure c;
  int status = 0;
  JsonDocument res;
  bool sent = serverRequest(c, "POST", "/print", printJob, status);
  if (sent) deserializeJson(res, c);
  c.stop();
  bool ok = sent && status == 200 && (res["ok"] | false);
  xSemaphoreTake(lock, portMAX_DELAY);
  printResult = sent ? String(res["message"] | (ok ? "Printing" : "Print failed")) : String("Server unreachable");
  printResultOk = ok;
  printJob = "";
  xSemaphoreGive(lock);
  Serial.printf("print: %s\n", printResult.c_str());
  printDone = true;
  printBusy = false;
  vTaskDelete(nullptr);
}

// Checks the code against the server's hash, then sends the job in the background. False: no hashes, so ask the
// server the old way.
static bool printLocally() {
  Codes k = currentCodes();
  if (!k.known) return false;
  if (!k.print.length()) printMsg = "Printing is not set up";
  else if (millis() < printLockedUntil) printMsg = "Too many wrong codes, try again later";
  else if (saltedHash(k.salt, pinEntry) != k.print) {
    printMsg = "Wrong code";
    if (++printFails >= 5) { printLockedUntil = millis() + 10 * 60 * 1000; printFails = 0; }
  } else {
    printFails = 0;
    JsonDocument req;
    req["pin"] = pinEntry;
    req["copies"] = printCopies;
    String body;
    serializeJson(req, body);
    xSemaphoreTake(lock, portMAX_DELAY);
    printJob = body;
    xSemaphoreGive(lock);
    printBusy = true;
    printDone = false;
    xTaskCreatePinnedToCore(printTask, "print", 8192, nullptr, 1, nullptr, 0);
    printMsg = "Sending to the printer...";
    printMsgColor = C_DIM;
    pinEntry = "";
    drawPrintScreen();
    return true;
  }
  printMsgColor = C_ERR;
  pinEntry = "";
  Serial.printf("print: %s\n", printMsg.c_str());
  drawPrintScreen();
  return true;
}

static void sendPrint() {
  if (printLocally()) return;
  printMsg = "Sending...";
  printMsgColor = C_DIM;
  drawPrintScreen();
  JsonDocument req;
  req["pin"] = pinEntry;
  req["copies"] = printCopies;
  String body;
  serializeJson(req, body);
  WiFiClientSecure c;
  int status;
  JsonDocument res;
  bool sent = serverRequest(c, "POST", "/print", body, status);
  if (sent) deserializeJson(res, c);
  c.stop();
  bool ok = sent && status == 200 && (res["ok"] | false);
  printMsg = sent ? String(res["message"] | (ok ? "Printing" : "Print failed")) : String("Server unreachable");
  printMsgColor = ok ? C_ACCENT : C_ERR;
  pinEntry = "";
  if (ok) printCloseAt = millis() + 3000;
  Serial.printf("print: %s\n", printMsg.c_str());
  drawPrintScreen();
}

// Handles a tap on the print screen (content coordinates). Returns true if it should close.
static bool printTap(int px, int py) {
  printIdleMs = millis();
  if (printCloseAt || printBusy) return false;
  if (B_CANCEL.hit(px, py)) return true;
  if (B_MINUS.hit(px, py) && printCopies > 1) printCopies--;
  else if (B_PLUS.hit(px, py) && printCopies < 20) printCopies++;
  else if (B_PRINT.hit(px, py)) {
    if (pinReady()) { sendPrint(); return false; }
  } else {
    for (int i = 0; i < 12; i++) {
      if (!keyBtn(i).hit(px, py)) continue;
      char k = KEYS[i];
      if (k == 'C') pinEntry = "";
      else if (k == '<') { if (pinEntry.length()) pinEntry.remove(pinEntry.length() - 1); }
      else if ((int)pinEntry.length() < pinDigits()) pinEntry += k;
      printMsg = "";
      printMsgColor = C_DIM;
    }
  }
  drawPrintScreen();
  return false;
}

// ---------- roster ----------
// Tap the people icon in the header for who is rostered: the service on show first, then those of
// the next three weeks, paged with the arrows or a sideways swipe. Fetched from the server on opening.

struct RosterPos { String group, pos, names, glass; };  // glass: its station's colour, "#rrggbb", or ""
struct RosterSvc { String name; time_t start = 0; std::vector<RosterPos> pos; };
static std::vector<RosterSvc> roster;
static int rosterIdx = 0;
static String rosterErr;
static uint32_t rosterIdleMs = 0;
static const uint32_t ROSTER_IDLE_MS = 120000;
static const Btn B_PREV{12, 16, 64, 56}, B_NEXT{W - 76, 16, 64, 56};
static Btn rosterClose{20, 0, W - 40, 62};  // placed under the list

// The roster as the server last sent it: raw JSON in PSRAM (under `lock`), refreshed by the fetch task every
// ROSTER_REFRESH_MS so the people icon opens it at once. A request through the tunnel spends ~2 s on the TLS
// handshake alone, and the screen can't be touched meanwhile.
static const uint32_t ROSTER_REFRESH_MS = 10 * 60000UL, ROSTER_STALE_MS = 60 * 60000UL;
static const size_t ROSTER_MAX = 32 * 1024;
static char *rosterJson = nullptr;  // ROSTER_MAX bytes of PSRAM, once there is a copy
static size_t rosterLen = 0;
static uint32_t rosterAtMs = 0;

// Fetches the roster into rosterJson. From the fetch task, and from openRoster when there's no recent copy.
static bool downloadRoster(String &err) {
  WiFiClientSecure c;
  int status;
  if (!serverRequest(c, "GET", "/roster", "", status)) { err = "Server unreachable"; return false; }
  char *buf = (char *)heap_caps_malloc(ROSTER_MAX, MALLOC_CAP_SPIRAM);
  if (!buf) { c.stop(); err = "Out of memory"; return false; }
  size_t n = 0;
  uint32_t t0 = millis();
  while ((c.connected() || c.available()) && n < ROSTER_MAX && millis() - t0 < 10000) {
    int a = c.available(), r = a > 0 ? c.read((uint8_t *)buf + n, std::min((size_t)a, ROSTER_MAX - n)) : 0;
    if (r > 0) n += r;
    else vTaskDelay(pdMS_TO_TICKS(5));
  }
  c.stop();
  if (status != 200) {
    JsonDocument d;
    deserializeJson(d, (const char *)buf, n);
    err = String("Server: ") + (d["error"] | "error");
    free(buf);
    return false;
  }
  // Only a roster that reads replaces the copy: one cut short (the link dropped mid-answer) would otherwise
  // wipe a good copy, and the roster tab would show the parser's error until the next refresh.
  {
    JsonDocument filter(&psram), d(&psram);
    filter["services"] = true;
    DeserializationError e = deserializeJson(d, (const char *)buf, n, DeserializationOption::Filter(filter));
    if (e) {
      Serial.printf("roster: answer unreadable (%s, %u bytes)\n", e.c_str(), (unsigned)n);
      free(buf);
      err = "Roster didn't come through";
      return false;
    }
  }
  xSemaphoreTake(lock, portMAX_DELAY);
  if (!rosterJson) rosterJson = (char *)heap_caps_malloc(ROSTER_MAX, MALLOC_CAP_SPIRAM);
  if (rosterJson) { memcpy(rosterJson, buf, n); rosterLen = n; rosterAtMs = millis(); }
  xSemaphoreGive(lock);
  free(buf);
  return true;
}

// Fills `roster` from the saved copy.
static bool parseRoster(String &err) {
  roster.clear();
  JsonDocument d;
  xSemaphoreTake(lock, portMAX_DELAY);
  DeserializationError e = rosterLen ? deserializeJson(d, (const char *)rosterJson, rosterLen) : DeserializationError::EmptyInput;
  xSemaphoreGive(lock);
  if (e) { err = "Roster couldn't be read"; return false; }
  for (JsonObject o : d["services"].as<JsonArray>()) {
    RosterSvc svc;
    svc.name = o["name"] | "";
    svc.start = o["start"] | 0L;
    for (JsonObject p : o["positions"].as<JsonArray>())
      svc.pos.push_back({p["g"] | "", p["p"] | "", p["n"] | "", p["c"] | ""});
    roster.push_back(svc);
  }
  if (roster.empty()) { err = "No services in the next three weeks"; return false; }
  return true;
}

// The fetch task's half: keeps the saved copy fresh.
static void refreshRoster() {
  if (rosterLen && millis() - rosterAtMs < ROSTER_REFRESH_MS) return;
  String err;
  if (!downloadRoster(err)) Serial.printf("roster: refresh failed: %s\n", err.c_str());
}

static void arrow(LGFX_Sprite &s, const Btn &b, bool left, bool on) {
  s.fillRoundRect(b.x, b.y, b.w, b.h, 10, C_HEADING);
  int cx = b.x + b.w / 2, cy = b.y + b.h / 2, d = left ? -1 : 1;
  s.fillTriangle(cx + 9 * d, cy, cx - 7 * d, cy - 14, cx - 7 * d, cy + 14, on ? C_TEXT : C_FAINT);
}

// A roster position's station glass as a palette entry: the slot already holding it (the checklist's), else a free
// one; C_TEXT for clear glass (grey: the Director's) or when none is free; -1 for a position with no station.
static int rosterSlot = 0;  // the next free slot, from clSlots, for this draw
static int rosterGlass(const String &hex) {
  if (hex.length() != 7 || hex[0] != '#') return -1;
  long v = strtol(hex.c_str() + 1, nullptr, 16);
  int r = (v >> 16) & 255, g = (v >> 8) & 255, b = v & 255;
  if (max(r, max(g, b)) - min(r, min(g, b)) < 48) return C_TEXT;
  for (int i = 0; i < 3; i++)
    if (slotHex[i].equalsIgnoreCase(hex) && (i < clSlots || i < rosterSlot)) return C_ST0 + i;
  if (rosterSlot < 3) return stationColour(rosterSlot++, hex);
  return C_TEXT;
}

// One pass to measure (s == nullptr), another to draw.
static int rosterLayout(LGFX_Sprite *s) {
  rosterSlot = haveChecklist ? clSlots : 0;
  const auto *fName = &fonts::FreeSans12pt7b;
  const auto *fSmall = &fonts::FreeSans9pt7b;
  const int posX = TEXT_X, posW = 150, nameX = posX + posW + 14, nameW = W - nameX - 16;
  int y = 0;
  if (rosterErr.length()) {
    if (s) {
      s->setFont(&fonts::FreeSansBold12pt7b);
      s->setTextColor(C_TEXT);
      s->drawString("Roster", 20, 22);
      s->setFont(fSmall);
      s->setTextColor(C_ERR);
      s->drawString(rosterErr, 20, 56);
    }
    y = 100;
  } else {
    const RosterSvc &svc = roster[rosterIdx];
    if (s) {
      arrow(*s, B_PREV, true, rosterIdx > 0);
      arrow(*s, B_NEXT, false, rosterIdx + 1 < (int)roster.size());
      int mid = W / 2, maxW = B_NEXT.x - (B_PREV.x + B_PREV.w) - 20;
      String name = svc.name;
      meas.setFont(&fonts::FreeSansBold12pt7b);
      while (name.length() > 3 && meas.textWidth(name) > maxW) name = name.substring(0, name.length() - 1);
      if (name != svc.name) name += ".";
      s->setTextDatum(textdatum_t::top_center);
      s->setFont(&fonts::FreeSansBold12pt7b);
      s->setTextColor(C_TEXT);
      s->drawString(name, mid, 18);
      struct tm l;
      localtime_r(&svc.start, &l);
      char b[40];
      strftime(b, sizeof b, "%a %e %b", &l);
      s->setFont(fSmall);
      s->setTextColor(C_ACCENT);
      s->drawString(String(b) + "   " + fmtTime(svc.start, true), mid, 50);
      s->setTextDatum(textdatum_t::top_left);
    }
    y = 88;
    if (svc.pos.empty()) {
      if (s) {
        s->setFont(fSmall);
        s->setTextColor(C_DIM);
        s->drawString("Nobody rostered", TEXT_X, y + 20);
      }
      y += 60;
    }
    String group = "\x01";  // not a real group, so the first position starts one
    for (auto &p : svc.pos) {
      if (p.group != group) {
        group = p.group;
        if (group.length()) {
          if (s) {
            s->fillRect(0, y, W, 46, C_HEADING);
            s->setFont(fSmall);
            s->setTextColor(C_ACCENT);
            String t = group; t.toUpperCase();
            s->drawString(t, 16, y + 15);
          }
          y += 46;
        }
      }
      auto posLines = wrap(p.pos, fSmall, posW);
      auto nameLines = wrap(p.names, fName, nameW);
      int h = 12 + max((int)posLines.size() * 22 + 4, (int)nameLines.size() * 30) + 10;
      if (s) {
        int ty = y + 16;
        s->setFont(fSmall);
        s->setTextColor(C_DIM);
        for (auto &l : posLines) { s->drawString(l, posX, ty); ty += 22; }
        ty = y + 12;
        s->setFont(fName);
        s->setTextColor(C_TEXT);
        for (auto &l : nameLines) { s->drawString(l, nameX, ty); ty += 30; }
        s->drawFastHLine(16, y + h - 1, W - 32, C_RULE);
        // The station's glass, as on its own screen and the web UI: a bar down the row's left edge.
        int glass = rosterGlass(p.glass);
        if (glass >= 0) s->fillRect(4, y + 8, 8, h - 16, glass);
      }
      y += h;
    }
  }
  rosterClose.y = y + 24;
  if (s) button(*s, rosterClose, "Close", C_HEADING, C_TEXT, &fonts::FreeSansBold12pt7b);
  return rosterClose.y + rosterClose.h + 24;
}

static void drawRoster() {
  int h = max(rosterLayout(nullptr), VIEW_H);
  LGFX_Sprite &s = newContent(h);
  rosterLayout(&s);
  s.setTextDatum(textdatum_t::top_left);
  publishContent(contentCur ^ 1, s.height());
}

static void openRoster() {
  rosterMode = true;
  rosterIdleMs = millis();
  savedScroll = scrollY;
  scrollY = 0;
  velocity = 0;
  rosterIdx = 0;
  rosterErr = "";
  // The saved copy if there is a recent one (the fetch task keeps it fresh); else fetch it now. A failed fetch
  // still shows an older copy.
  xSemaphoreTake(lock, portMAX_DELAY);
  bool fresh = rosterLen && millis() - rosterAtMs < ROSTER_STALE_MS;
  xSemaphoreGive(lock);
  String err;
  if (!fresh) {
    message("Loading roster", "");
    if (!downloadRoster(err) && !rosterLen) rosterErr = err;
  }
  if (!rosterErr.length()) parseRoster(rosterErr);
  if (rosterErr.length()) Serial.printf("roster: %s\n", rosterErr.c_str());
  else Serial.printf("roster: %d services%s\n", (int)roster.size(), fresh ? " (saved copy)" : "");
  drawRoster();
}

static void closeRoster(time_t now) {
  rosterMode = false;
  roster.clear();
  scrollY = savedScroll;
  rebuildContent(now);
}

static void pageRoster(int d) {
  int to = constrain(rosterIdx + d, 0, (int)roster.size() - 1);
  if (rosterErr.length() || to == rosterIdx) return;
  rosterIdx = to;
  scrollY = 0;
  velocity = 0;
  drawRoster();
}

// ---------- checklists: screen ----------
// A station's screen has two tabs above the header: Schedule (the run sheet with its roster and printing, as every
// screen has) and Checklist, or Overview on the Director's. The checklist tab has its own header (the station, the
// service, what's left) and cards: on a station's screen one for before the service and one for after; on the
// Director's, the tasks to check, a card per station (its outstanding tasks; tap its name for all of them) and its
// own tasks. Tap a box to tick (again to undo); tap a task for its detail sheet (an arrow: it has a hint or guide).
//
// A screen stays on whichever tab it's on, Schedule or Checklist, until someone taps the other (decided 2026-12-09:
// switching by itself while someone was setting up got in the way).

// The checklist's text stays in its parsed JSON, in PSRAM (clDoc), and tasks point into it: copied into Strings, a
// full checklist's titles, hints and guides would take tens of KB of internal RAM, which TLS needs in 16 KB pieces.
static JsonDocument clDoc(&psram);  // UI loop only; the text below lives until the next parseChecklist

// Text in clDoc, used where a String would be.
struct PStr {
  const char *p = "";
  PStr() {}
  explicit PStr(const char *s) : p(s ? s : "") {}
  size_t length() const { return strlen(p); }
  const char *c_str() const { return p; }
  operator String() const { return String(p); }
  bool operator==(const String &o) const { return o == p; }
  bool operator!=(const String &o) const { return !(o == p); }
};

struct ClTask { PStr id, title, hint, guide, by, reopened; bool before = true, needsCheck = false; time_t due = 0, at = 0; char st = 'o';
                std::vector<ClTask> subs; };  // subs: its sub-tasks, tasks of their own (one level)
struct ClStation { PStr name, who; uint8_t colour = C_ACCENT; std::vector<ClTask> tasks; };
struct ClCheck { PStr id, title, station, by; };
// "train N" on USB serial: N pretend trainees, asked about at once, whose answers stay on the screen (test-* ids).
static int testTrainees = 0;
// "task 1" on USB serial: a pretend task with sub-tasks, first on the checklist, ticked on the screen only (test-* ids).
static bool testTask = false;

// A trainee on the service, for "How did they go?": their person id, name, station, stage, and this screen's check-in.
struct ClTrainee { PStr person, name, station, stage, verdict; };
struct Checklist {
  String service, name, station, who;  // who: rostered on this station in Elvanto ("" if nobody, or an older server)
  // A station's screen that can direct: its own station, and "auto" (directing: its person is on Director too), "on"
  // (directing: chosen here), "off" (chose not to) or "no". Both "" when it can't, or the server is older.
  String home, dir;
  bool overview = false;
  time_t start = 0;
  uint8_t colour = C_ACCENT;
  std::vector<ClTask> tasks;
  std::vector<ClStation> stations;
  std::vector<ClCheck> check;
  std::vector<ClTrainee> train;
};
static Checklist cl;               // UI loop only
static std::vector<ClAction> clShown;  // clQueue as of the last draw: what this screen has ticked but the server not yet shown
static std::vector<String> clExpanded;  // station cards showing all their tasks
static const long CL_SOON_S = 10 * 60;

// Stations' colours (from the web UI) go in the palette's last three entries.
static uint8_t stationColour(int slot, const String &hex) {
  if (slot > 2 || hex.length() != 7 || hex[0] != '#') return C_ACCENT;
  slotHex[slot] = hex;
  long v = strtol(hex.c_str() + 1, nullptr, 16);
  uint16_t c = lgfx::color565((v >> 16) & 255, (v >> 8) & 255, v & 255);
  pal565[C_ST0 + slot] = (c >> 8) | (c << 8);
  for (int b = 0; b < 256; b++) lut2[b] = pal565[b >> 4] | (uint32_t)pal565[b & 15] << 16;
  return C_ST0 + slot;
}

static ClTask taskFromJson(JsonObject o) {
  ClTask t;
  auto text = [&](const char *k) { return PStr(o[k].as<const char *>()); };
  t.id = text("id"); t.title = text("t"); t.hint = text("h"); t.guide = text("g"); t.by = text("by"); t.reopened = text("re");
  t.before = strcmp(o["ph"] | "b", "b") == 0;
  t.needsCheck = o["chk"] | false;
  t.due = o["due"] | 0L;
  t.at = o["at"] | 0L;  // when it was done (servers before 2026-12-09 don't send it)
  t.st = (o["st"] | "o")[0];
  for (JsonObject x : o["sub"].as<JsonArray>()) t.subs.push_back(taskFromJson(x));  // servers before 2026-12-09 send none
  return t;
}

static void parseChecklist() {
  cl = Checklist();  // before clDoc changes under its text
  JsonDocument &d = clDoc;
  xSemaphoreTake(lock, portMAX_DELAY);
  DeserializationError e = clLen ? deserializeJson(d, (const char *)clJson, clLen) : DeserializationError::EmptyInput;
  xSemaphoreGive(lock);
  haveChecklist = !e;
  if (e) return;
  cl.service = d["service"] | "";
  cl.name = d["name"] | "";
  cl.station = d["station"] | "";
  cl.who = d["who"] | "";
  cl.home = d["home"] | "";
  cl.dir = d["dir"] | "";
  cl.overview = String(d["kind"] | "") == "overview";
  cl.start = d["start"] | 0L;
  int slot = 0;
  cl.colour = cl.overview ? C_DIM : stationColour(slot++, d["colour"] | "");
  for (JsonObject o : d["tasks"].as<JsonArray>()) cl.tasks.push_back(taskFromJson(o));
  if (testTask) {
    static const char *const titles[5] = {"Check the sermon graphic", "Check email for sermon notes, print them",
                                          "Check for a notes background", "Enter the sermon notes", "Enter the scripture verses"};
    static const char *const ids[5] = {"test-s0", "test-s1", "test-s2", "test-s3", "test-s4"};
    ClTask t;
    t.id = PStr("test-task");
    t.title = PStr("Set up sermon slides");
    for (int i = 0; i < 5; i++) {
      ClTask sub;
      sub.id = PStr(ids[i]);
      sub.title = PStr(titles[i]);
      if (i == 1) sub.hint = PStr("Outlook: from Pastor Hernan or Pastor Phil, if they're preaching. Print the PDF.");
      t.subs.push_back(sub);
    }
    cl.tasks.insert(cl.tasks.begin(), t);
  }
  for (JsonObject o : d["stations"].as<JsonArray>()) {
    ClStation st;
    st.name = PStr(o["name"].as<const char *>());
    st.who = PStr(o["who"].as<const char *>());
    st.colour = stationColour(slot++, o["colour"] | "");
    for (JsonObject x : o["tasks"].as<JsonArray>()) st.tasks.push_back(taskFromJson(x));
    cl.stations.push_back(st);
  }
  clSlots = slot;
  for (JsonObject o : d["check"].as<JsonArray>())
    cl.check.push_back({PStr(o["id"].as<const char *>()), PStr(o["t"].as<const char *>()), PStr(o["station"].as<const char *>()),
                        PStr(o["by"].as<const char *>())});
  for (JsonObject o : d["train"].as<JsonArray>())  // servers before 2026-12-09 don't send it
    cl.train.push_back({PStr(o["p"].as<const char *>()), PStr(o["n"].as<const char *>()), PStr(o["s"].as<const char *>()),
                        PStr(o["st"].as<const char *>()), PStr(o["v"].as<const char *>())});
  static const char *const stages[3] = {"watching", "running", "solo"};
  static const char *const names[3] = {"Test Trainee", "Second Trainee", "Third Trainee"};
  static const char *const ids[6] = {"test-0", "test-1", "test-2", "test-3", "test-4", "test-5"};
  for (int i = 0; i < testTrainees; i++)  // "train N" on USB serial: pretend ones, for the camera jig
    cl.train.push_back({PStr(ids[i]), PStr(names[i % 3]), PStr("Mixer"), PStr(stages[i % 3]), PStr("")});
}

// A trainee's check-in as this screen shows it: the last one given here, else the server's ("" for none).
static String clVerdict(const ClTrainee &t) {
  String v = t.verdict;
  for (auto &a : clShown)
    if (a.kind == 'k' && a.service == cl.service && a.task == t.person && a.station == t.station) v = a.verdict;
  return v;
}

// From the start of the service: "How did they go?" is for after a trainee's turn, or during it.
static bool clAsksTrainees(time_t now) { return !cl.train.empty() && ((cl.start && now >= cl.start) || testTrainees); }

static void snapshotQueue() {
  xSemaphoreTake(lock, portMAX_DELAY);
  clShown = clQueue;
  xSemaphoreGive(lock);
}

// A task as this screen shows it: the server's state, unless it has been ticked or reopened here since.
static bool clDone(const ClTask &t) {
  bool done = t.st != 'o';
  for (auto &a : clShown) {
    if (a.service != cl.service) continue;
    if (a.task == t.id) {
      if (a.kind == 't') done = a.done;
      else if (a.kind == 'r') done = false;
      continue;
    }
    // A sub-task ticked here: the task is done once they all are (as the server will make it); unticked, it's open.
    for (auto &sub : t.subs)
      if (a.task == sub.id && (a.kind == 't' || a.kind == 'r')) {
        if (a.kind == 't' && a.done) {
          bool all = true;
          for (auto &x : t.subs) all = all && clDone(x);
          if (all) done = true;
        } else done = false;
      }
  }
  return done;
}

static int clSubsDone(const ClTask &t) {
  int n = 0;
  for (auto &x : t.subs) n += clDone(x);
  return n;
}

// Whether a task to check has been checked or reopened here already.
static bool clHandled(const String &id) {
  for (auto &a : clShown)
    if (a.task == id && a.service == cl.service && (a.kind == 'c' || a.kind == 'r')) return true;
  return false;
}

static int clTotal() {
  int n = cl.tasks.size();
  for (auto &st : cl.stations) n += st.tasks.size();
  return n;
}

// What's left: this screen's open tasks, and on the Director's, the tasks to check. Late: one of them (or, on the
// Director's, any station's) is overdue; soon: one is due within CL_SOON_S.
// When a task is due: its own time, else a before-the-service task by the start (so one left open turns amber ten
// minutes out and red once the service starts), else never (0).
static time_t dueBy(const ClTask &t) { return t.due ? t.due : t.before ? cl.start : 0; }

static int clLeft(time_t now, bool &late, bool &soon) {
  late = soon = false;
  int left = 0;
  auto due = [&](time_t t) { if (!t) return; if (now > t) late = true; else if (t - now < CL_SOON_S) soon = true; };
  for (auto &t : cl.tasks)
    if (!clDone(t)) { left++; due(dueBy(t)); }
  if (clAsksTrainees(now))
    for (auto &t : cl.train) if (!clVerdict(t).length()) left++;
  if (cl.overview) {
    for (auto &c : cl.check) if (!clHandled(c.id)) left++;
    for (auto &st : cl.stations)
      for (auto &t : st.tasks) if (!clDone(t)) due(dueBy(t));
  }
  return left;
}

// The checklist header's status line and its colour (drawHeader).
static String clStatusLine(time_t now, uint8_t &color) {
  snapshotQueue();
  bool late, soon;
  int left = clLeft(now, late, soon);
  if (!cl.service.length()) { color = C_DIM; return "No service on show"; }
  if (!clTotal() && !clAsksTrainees(now)) { color = C_DIM; return "Nothing to do for this service"; }
  color = left ? (late ? C_ERR : soon ? C_WARN : C_TEXT) : C_OK;
  return left ? String(left) + (cl.overview && !cl.tasks.empty() ? " left for you" : " left") : String("All done");
}

static String clHeaderTitle() { return cl.station; }
static String clHeaderWho() { return cl.who; }
static String clHeaderWhen() {
  if (!cl.service.length()) return "No service on show";
  struct tm l;
  localtime_r(&cl.start, &l);
  char b[40];
  strftime(b, sizeof b, "%a %e %b", &l);
  return String(b) + "   " + fmtTime(cl.start, true);
}

// The last item of the run sheet is swiped done (for this checklist's service).
static bool serviceOver() {
  return cl.service.length() && cl.service == plan.service && doneIdx >= 0 && liveIndex(doneIdx) < 0;
}

static void clQueueAction(char kind, const String &task, bool done) {
  time_t now = time(nullptr);
  xSemaphoreTake(lock, portMAX_DELAY);
  // Ticked and unticked again before either was sent: neither need go.
  bool cancelled = false;
  if (kind == 'm')
    for (size_t i = 0; i < clQueue.size(); i++)
      if (!clQueue[i].sent && clQueue[i].kind == 'm') { clQueue.erase(clQueue.begin() + i); break; }
  if (kind == 't')
    for (size_t i = 0; i < clQueue.size(); i++)
      if (!clQueue[i].sent && clQueue[i].kind == 't' && clQueue[i].task == task && clQueue[i].service == cl.service) {
        cancelled = clQueue[i].done != done;
        clQueue.erase(clQueue.begin() + i);
        break;
      }
  if (!cancelled) clQueue.push_back({++clSeq, cl.service, task, kind, done, now > 1700000000 ? (long)now : 0L});
  queueTicksSave();
  xSemaphoreGive(lock);
  if (eventsTaskHandle) xTaskNotifyGive(eventsTaskHandle);
  Serial.printf("checklist: %c %s%s\n", kind, task.c_str(), kind == 't' ? (done ? " done" : " open") : "");
}

// How a trainee went, from this screen: queued, shown at once, sent by the events task as ticks are. A second one
// before the first is sent replaces it.
static void clQueueCheckIn(const String &person, const String &station, const String &verdict) {
  time_t now = time(nullptr);
  xSemaphoreTake(lock, portMAX_DELAY);
  for (size_t i = 0; i < clQueue.size(); i++)
    if (!clQueue[i].sent && clQueue[i].kind == 'k' && clQueue[i].task == person && clQueue[i].station == station && clQueue[i].service == cl.service) {
      clQueue.erase(clQueue.begin() + i);
      break;
    }
  ClAction a{++clSeq, cl.service, person, 'k', true, now > 1700000000 ? (long)now : 0L};
  a.station = station;
  a.verdict = verdict;
  clQueue.push_back(a);
  queueTicksSave();
  xSemaphoreGive(lock);
  if (eventsTaskHandle) xTaskNotifyGive(eventsTaskHandle);
  Serial.printf("checklist: check-in %s on %s: %s\n", person.c_str(), station.c_str(), verdict.c_str());
}

enum ClHitKind : uint8_t { CH_TICK, CH_DETAIL, CH_CHECK, CH_REOPEN, CH_BACK, CH_EXPAND, CH_VERDICT, CH_DIRECT };
struct ClHit { int x0, y0, x1, y1; ClHitKind kind; String task; bool done; String station = String(), verdict = String(); };
static std::vector<ClHit> clHits;
static String clDetail;  // the task whose detail sheet is up ("" for the cards)
static float savedClScroll = 0;  // the cards' scroll while a detail sheet is up

// Cards: inset from the edges, a strip of the station's colour down the left, a header with the name, a count and
// a progress bar.
static const int CX = 12, CW = W - 24, CR = 14, CARD_GAP = 14;

// waits: a task whose sub-tasks aren't all done, which they tick: a faint box with a dot, not one to tap.
static void tickBox(LGFX_Sprite &s, int x, int y, bool done, bool waits = false) {
  if (waits && !done) {
    s.fillRoundRect(x, y, 40, 40, 8, C_FAINT);
    s.fillRoundRect(x + 3, y + 3, 34, 34, 6, C_BG);
    s.fillCircle(x + 20, y + 20, 4, C_FAINT);
  } else if (done) {
    s.fillRoundRect(x, y, 40, 40, 8, C_OK);
    for (int k = -2; k <= 2; k++) {
      s.drawLine(x + 9, y + 21 + k, x + 17, y + 29 + k, C_BG);
      s.drawLine(x + 17, y + 29 + k, x + 31, y + 12 + k, C_BG);
    }
  } else {
    s.fillRoundRect(x, y, 40, 40, 8, C_DIM);
    s.fillRoundRect(x + 3, y + 3, 34, 34, 6, C_BG);
  }
}

static String dueText(time_t due) { return due ? "by " + fmtTime(due, true) : String(); }
static uint8_t dueColour(time_t due, bool done, time_t now) {
  return done ? C_FAINT : now > due ? C_ERR : due - now < CL_SOON_S ? C_WARN : C_DIM;
}

// One task in a card: its box, title and a line of notes. Returns the row's height.
static int clRow(LGFX_Sprite *s, int y, const ClTask &t, const String &note, uint8_t noteColor, bool rule, time_t now) {
  const auto *fTitle = &fonts::FreeSans12pt7b, *fSmall = &fonts::FreeSans9pt7b;
  bool done = clDone(t), more = t.hint.length() || t.guide.length() || !t.subs.empty();
  bool waits = !done && clSubsDone(t) < (int)t.subs.size();  // ticked by its sub-tasks: tapping the box opens them
  const int bx = CX + 16, tx = CX + 72, right = CX + CW - (more ? 44 : 16);
  auto lines = wrap(t.title, fTitle, right - tx);
  // A task without its own time shows the start once it's close (or past) and it isn't done.
  time_t due = dueBy(t);
  String when = t.due || (due && !done && now > due - CL_SOON_S) ? dueText(due) : String();
  // Sub-tasks: how many are done, before any other note.
  String noteText = note;
  if (!t.subs.empty() && !done) {
    String subs = String(clSubsDone(t)) + " of " + String((int)t.subs.size()) + " sub-tasks";
    noteText = noteText.length() ? subs + "  " + noteText : subs;
  }
  bool notes = when.length() || noteText.length();
  int h = max(66, 14 + (int)lines.size() * 30 + (notes ? 24 : 0) + 10);
  if (s) {
    tickBox(*s, bx, y + (h - 40) / 2, done, waits);
    int ty = y + 15;
    s->setFont(fTitle);
    s->setTextColor(done ? C_FAINT : C_TEXT);
    for (auto &l : lines) { s->drawString(l, tx, ty); ty += 30; }
    s->setFont(fSmall);
    int nx = tx;
    if (when.length()) {
      s->setTextColor(dueColour(due, done, now));
      s->drawString(when, nx, ty + 2);
      meas.setFont(fSmall);
      nx += meas.textWidth(when) + 14;
    }
    if (noteText.length()) { s->setTextColor(noteText == note ? noteColor : C_DIM); s->drawString(noteText, nx, ty + 2); }
    if (more) s->fillTriangle(CX + CW - 30, y + h / 2 - 9, CX + CW - 30, y + h / 2 + 9, CX + CW - 20, y + h / 2, C_DIM);
    if (rule) s->drawFastHLine(tx, y + h - 1, CX + CW - 16 - tx, C_RULE);
    clHits.push_back({0, y, tx - 4, y + h, waits ? CH_DETAIL : CH_TICK, t.id, done});
    clHits.push_back({tx - 4, y, W, y + h, CH_DETAIL, t.id, done});  // every task has a sheet; the arrow means more to read
  }
  return h;
}

static String taskNote(const ClTask &t, bool done, uint8_t &color) {
  color = C_DIM;
  if (!done && t.reopened.length()) { color = C_WARN; return "Reopened by " + String(t.reopened); }
  if (done && t.by.length()) return String(t.st == 'c' ? "Checked, done by " : "Done by ") + t.by.p;
  if (t.needsCheck && !done) return cl.overview ? "Needs your check" : "Director checks";
  return "";
}

// A card: measured with body(nullptr, y), then drawn behind body(s, y). Returns where the next card goes. The title
// has who's on it beside it, dimmer, when there's room.
template <typename Body>
static int card(LGFX_Sprite *s, int y, uint8_t colour, const String &title, const String &count, int done, int total,
                int expand, Body body, const String &who = String()) {
  const int headH = total ? 60 : 52;
  int end = body(nullptr, y + headH) + 8;
  if (s) {
    s->fillRoundRect(CX, y, CW, end - y, CR, C_HEADER);
    s->fillRect(CX, y + CR, 6, end - y - 2 * CR, colour);
    s->setFont(&fonts::FreeSansBold12pt7b);
    s->setTextColor(C_TEXT);
    s->drawString(title, CX + 22, y + 14);
    int rx = CX + CW - 16;
    if (expand >= 0) {  // a chevron: down when showing everything
      int cx = rx - 8, cy = y + 24;
      if (expand) s->fillTriangle(cx - 8, cy - 4, cx + 8, cy - 4, cx, cy + 5, C_DIM);
      else s->fillTriangle(cx - 4, cy - 8, cx - 4, cy + 8, cx + 5, cy, C_DIM);
      rx -= 28;
    }
    s->setFont(&fonts::FreeSans9pt7b);
    s->setTextColor(C_DIM);
    s->setTextDatum(textdatum_t::top_right);
    s->drawString(count, rx, y + 18);
    s->setTextDatum(textdatum_t::top_left);
    if (who.length()) {
      s->setFont(&fonts::FreeSansBold12pt7b);
      int wx = CX + 22 + s->textWidth(title) + 10, room = rx - s->textWidth(count) - 12 - wx;
      s->setFont(&fonts::FreeSans9pt7b);
      if (room > 40) s->drawString(fitHead(who, &fonts::FreeSans9pt7b, room), wx, y + 18);
    }
    if (total) {
      int bx = CX + 22, bw = CW - 38;
      s->fillRoundRect(bx, y + 46, bw, 6, 3, C_RULE);
      if (done) s->fillRoundRect(bx, y + 46, max(6, bw * done / total), 6, 3, done == total ? C_OK : colour);
    }
    if (expand >= 0) clHits.push_back({CX, y, CX + CW, y + headH, CH_EXPAND, title, false});
    body(s, y + headH);
  }
  return end + CARD_GAP;
}

static bool expanded(const String &name) {
  for (auto &n : clExpanded) if (n == name) return true;
  return false;
}

// A station's (or this screen's) tasks of one phase, or both (phase 0: before, 1: after, 2: both, labelled).
static int taskRows(LGFX_Sprite *s, int y, const std::vector<ClTask> &tasks, int phase, bool openOnly, time_t now) {
  bool both = phase == 2;
  for (int ph = 0; ph < 2; ph++) {
    if (!both && ph != phase) continue;
    std::vector<const ClTask *> rows;
    for (auto &t : tasks)
      if (t.before == (ph == 0) && (!openOnly || t.st == 'o')) rows.push_back(&t);
    if (rows.empty()) continue;
    bool label = both;
    if (both) {
      bool other = false;
      for (auto &t : tasks) if (t.before != (ph == 0) && (!openOnly || t.st == 'o')) other = true;
      label = other;
    }
    if (label) {
      if (s) {
        s->setFont(&fonts::FreeSans9pt7b);
        s->setTextColor(C_ACCENT);
        s->drawString(ph == 0 ? "BEFORE" : "AFTER", CX + 22, y + 6);
      }
      y += 28;
    }
    for (size_t i = 0; i < rows.size(); i++) {
      uint8_t color;
      String note = taskNote(*rows[i], clDone(*rows[i]), color);
      y += clRow(s, y, *rows[i], note, color, i + 1 < rows.size(), now);
    }
  }
  return y;
}

static int countDone(const std::vector<ClTask> &tasks, int phase) {
  int n = 0;
  for (auto &t : tasks) if ((phase == 2 || t.before == (phase == 0)) && clDone(t)) n++;
  return n;
}
static int countAll(const std::vector<ClTask> &tasks, int phase) {
  int n = 0;
  for (auto &t : tasks) if (phase == 2 || t.before == (phase == 0)) n++;
  return n;
}

static void centred(LGFX_Sprite *s, int y, const String &a, const String &b) {
  if (!s) return;
  s->setTextDatum(textdatum_t::top_center);
  s->setFont(&fonts::FreeSansBold12pt7b);
  s->setTextColor(C_TEXT);
  s->drawString(a, W / 2, y);
  s->setFont(&fonts::FreeSans9pt7b);
  s->setTextColor(C_DIM);
  s->drawString(b, W / 2, y + 36);
  s->setTextDatum(textdatum_t::top_left);
}

// "How did they go?": each trainee on the service (on the Director's, every one; on a station's, its own), with
// three buttons. The one given here is lit; another tap changes it. Goes first: it's what the screen came back for.
static const char *const VERDICTS[3] = {"more-time", "getting-there", "ready"};
static const char *const VERDICT_LABELS[3] = {"More time", "Getting there", "Ready"};

static String stageText(const PStr &stage) {
  if (!strcmp(stage.p, "running")) return "running it";
  if (!strcmp(stage.p, "solo")) return "on their own";
  return "watching";
}

static int traineeCard(LGFX_Sprite *s, int y) {
  int open = 0;
  for (auto &t : cl.train) if (!clVerdict(t).length()) open++;
  return card(s, y, C_WARN, "How did they go?", open ? String(open) + " to answer" : String("Thanks"), 0, 0, -1, [&](LGFX_Sprite *c, int ry) {
    for (size_t i = 0; i < cl.train.size(); i++) {
      const ClTrainee &t = cl.train[i];
      String given = clVerdict(t);
      const int tx = CX + 22, bw = (CW - 38 - 16) / 3, h = 132;
      if (c) {
        c->setFont(&fonts::FreeSansBold12pt7b);
        c->setTextColor(C_TEXT);
        c->drawString(t.name, tx, ry + 12);
        c->setFont(&fonts::FreeSans9pt7b);
        c->setTextColor(C_DIM);
        c->drawString(String(t.station) + ", " + stageText(t.stage), tx, ry + 42);
        for (int k = 0; k < 3; k++) {
          Btn b{tx + k * (bw + 8), ry + 70, bw, 50};
          bool lit = given == VERDICTS[k];
          uint8_t bg = lit ? (k == 2 ? C_OK : k == 0 ? C_WARN : C_TEXT) : C_RULE;
          button(*c, b, VERDICT_LABELS[k], bg, lit ? C_BG : C_TEXT, &fonts::FreeSansBold9pt7b);
          c->setTextDatum(textdatum_t::top_left);
          ClHit hit{b.x, b.y, b.x + b.w, b.y + b.h, CH_VERDICT, String(t.person), false};
          hit.station = t.station;
          hit.verdict = VERDICTS[k];
          clHits.push_back(hit);
        }
        if (i + 1 < cl.train.size()) c->drawFastHLine(tx, ry + h - 1, CX + CW - 16 - tx, C_RULE);
      }
      ry += h;
    }
    return ry;
  });
}

// The switch on a station's screen for someone who mixes and directs, say: directing, the Director's overview (its own
// station's tasks are a card in it) and "Back to Mixer"; else "Direct this service". The server decides, from the roster
// or this choice, and the checklist that comes back shows it. Until then the button says so.
static String clSwitching;  // the dir we asked for ("on"/"off"), till a checklist shows it ("" for none)
static uint32_t clSwitchMs = 0;

static int directorBar(LGFX_Sprite *s, int y) {
  bool directing = cl.dir == "auto" || cl.dir == "on";
  String label = clSwitching.length() ? String("Switching...") : directing ? "Back to " + cl.home : String("Direct this service");
  const char *title = directing ? "Directing" : nullptr;
  String sub = cl.dir == "auto" ? "You're on " + cl.home + " and Director" : cl.dir == "on" ? String("Chosen on this screen")
             : cl.dir == "off" ? String("You're on Director too") : "Mixing and directing? Direct from here";
  const int h = 70;
  if (s) {
    s->fillRoundRect(CX, y, CW, h, CR, C_HEADER);
    if (directing) s->fillRect(CX, y + CR, 6, h - 2 * CR, C_DIM);
    meas.setFont(&fonts::FreeSansBold9pt7b);
    int bw = min(220, (int)meas.textWidth(label) + 32);
    Btn b{CX + CW - 12 - bw, y + 12, bw, h - 24};
    int tx = CX + 22, room = b.x - 12 - tx;
    s->setTextDatum(textdatum_t::top_left);
    if (title) {
      s->setFont(&fonts::FreeSansBold12pt7b);
      s->setTextColor(C_TEXT);
      s->drawString(title, tx, y + 10);
    }
    s->setFont(&fonts::FreeSans9pt7b);
    s->setTextColor(C_DIM);
    s->drawString(fitHead(sub, &fonts::FreeSans9pt7b, room), tx, title ? y + 40 : y + 26);
    button(*s, b, label.c_str(), directing ? C_RULE : C_ACCENT, directing ? C_TEXT : C_BG, &fonts::FreeSansBold9pt7b);
    s->setTextDatum(textdatum_t::top_left);
    clHits.push_back({b.x, y, CX + CW, y + h, CH_DIRECT, String(), !directing});
  }
  return y + h + CARD_GAP;
}

// One pass to measure (s == nullptr), another to draw.
static int checklistLayout(LGFX_Sprite *s, time_t now) {
  clHits.clear();
  int y = 14;
  if (!cl.service.length()) { centred(s, 120, "No service on show", "The checklist comes with the next service."); return 260; }
  if (cl.dir.length()) y = directorBar(s, y);
  bool asks = clAsksTrainees(now);
  if (!clTotal() && !asks) { centred(s, 120, "Nothing to do for this service", "Tasks are set on the Checklists page."); return 260; }
  if (asks) y = traineeCard(s, y);
  if (cl.overview) {
    int pending = 0;
    for (auto &c : cl.check) if (!clHandled(c.id)) pending++;
    if (pending)
      y = card(s, y, C_WARN, "To check", String(pending), 0, 0, -1, [&](LGFX_Sprite *c, int ry) {
        int i = 0;
        for (auto &k : cl.check) {
          if (clHandled(k.id)) continue;
          const int bw = 92, bx2 = CX + CW - 16 - bw, bx1 = bx2 - 8 - bw, tx = CX + 22;
          auto lines = wrap(k.title, &fonts::FreeSans12pt7b, bx1 - 10 - tx);
          int h = max(74, 14 + (int)lines.size() * 30 + 24 + 10);
          if (c) {
            int ty = ry + 14;
            c->setFont(&fonts::FreeSans12pt7b);
            c->setTextColor(C_TEXT);
            for (auto &l : lines) { c->drawString(l, tx, ty); ty += 30; }
            c->setFont(&fonts::FreeSans9pt7b);
            c->setTextColor(C_DIM);
            c->drawString(String(k.station) + (k.by.length() && strcmp(k.by.p, k.station.p) ? " - by " + String(k.by) : String()), tx, ty + 2);
            Btn ok{bx1, ry + (h - 46) / 2, bw, 46}, re{bx2, ry + (h - 46) / 2, bw, 46};
            button(*c, ok, "Check", C_OK, C_BG, &fonts::FreeSansBold9pt7b);
            button(*c, re, "Reopen", C_RULE, C_TEXT, &fonts::FreeSansBold9pt7b);
            c->setTextDatum(textdatum_t::top_left);
            if (++i < pending) c->drawFastHLine(tx, ry + h - 1, CX + CW - 16 - tx, C_RULE);
            clHits.push_back({ok.x, ry, ok.x + ok.w, ry + h, CH_CHECK, k.id, true});
            clHits.push_back({re.x, ry, W, ry + h, CH_REOPEN, k.id, true});
          }
          ry += h;
        }
        return ry;
      });
    // A station's card counts, and collapsed shows what's left of, the part of the service it's in: before it until
    // the last item is swiped done, then after it. So the Director doesn't scroll past pack-down before the service.
    // Its name shows everything.
    int phase = serviceOver() ? 1 : 0;
    for (auto &st : cl.stations) {
      bool all = expanded(st.name);
      int ph = countAll(st.tasks, phase) ? phase : 2;  // nothing in this part: count the lot
      bool both = countAll(st.tasks, 0) && countAll(st.tasks, 1);
      int done = countDone(st.tasks, ph), total = countAll(st.tasks, ph);
      String count = String(done) + " of " + total + (both && ph != 2 ? (ph ? " after" : " before") : "");
      y = card(s, y, st.colour, st.name, count, done, total, all, [&](LGFX_Sprite *c, int ry) {
        if (all) return taskRows(c, ry, st.tasks, 2, false, now);
        bool open = false, later = false;
        for (auto &t : st.tasks)
          if (t.st == 'o') (ph == 2 || t.before == (ph == 0) ? open : later) = true;
        if (!open) {
          if (c) {
            c->setFont(&fonts::FreeSans9pt7b);
            c->setTextColor(C_OK);
            c->drawString(later ? "All done before the service" : "All done", CX + 22, ry + 8);
          }
          return ry + 34;
        }
        return taskRows(c, ry, st.tasks, ph, true, now);
      }, String(st.who));
    }
    if (!cl.tasks.empty()) {
      int done = countDone(cl.tasks, 2), total = cl.tasks.size();
      y = card(s, y, C_DIM, "Your tasks", String(done) + " of " + total, done, total, -1,
               [&](LGFX_Sprite *c, int ry) { return taskRows(c, ry, cl.tasks, 2, false, now); });
    }
  } else {
    for (int ph = 0; ph < 2; ph++) {
      int total = countAll(cl.tasks, ph);
      if (!total) continue;
      int done = countDone(cl.tasks, ph);
      y = card(s, y, cl.colour, ph == 0 ? "Before the service" : "After the service", String(done) + " of " + total, done, total, -1,
               [&](LGFX_Sprite *c, int ry) { return taskRows(c, ry, cl.tasks, ph, false, now); });
    }
  }
  return y + 10;
}

// A task by id, and the station it's from on the Director's screen (null: this screen's own).
// A sub-task is found too; parent says whose it is (null: a task).
static const ClTask *findTask(const String &id, const ClStation **from = nullptr, const ClTask **parent = nullptr) {
  if (from) *from = nullptr;
  if (parent) *parent = nullptr;
  auto in = [&](const std::vector<ClTask> &tasks) -> const ClTask * {
    for (auto &t : tasks) {
      if (t.id == id) return &t;
      for (auto &x : t.subs)
        if (x.id == id) { if (parent) *parent = &t; return &x; }
    }
    return nullptr;
  };
  if (const ClTask *t = in(cl.tasks)) return t;
  for (auto &st : cl.stations)
    if (const ClTask *t = in(st.tasks)) { if (from) *from = &st; return t; }
  return nullptr;
}

// A task's detail sheet: its title, hint, and a QR code of its guide.
static int detailLayout(LGFX_Sprite *s, time_t now) {
  clHits.clear();
  const ClStation *from;
  const ClTask *parentTask;
  const ClTask *t = findTask(clDetail, &from, &parentTask);
  if (!t) return 0;
  bool done = clDone(*t);
  int y = 20;
  if (from) {  // on the Director's screen, whose it is
    if (s) {
      s->fillRoundRect(20, y + 2, 6, 18, 3, from->colour);
      s->setFont(&fonts::FreeSansBold9pt7b);
      s->setTextColor(C_DIM);
      s->drawString(from->name, 36, y + 2);
    }
    y += 32;
  }
  if (parentTask) {  // a sub-task: whose
    for (auto &l : wrap("Part of: " + String(parentTask->title), &fonts::FreeSans9pt7b, W - 40)) {
      if (s) { s->setFont(&fonts::FreeSans9pt7b); s->setTextColor(C_DIM); s->drawString(l, 20, y); }
      y += 24;
    }
    y += 6;
  }
  for (auto &l : wrap(t->title, &fonts::FreeSansBold18pt7b, W - 40)) {
    if (s) { s->setFont(&fonts::FreeSansBold18pt7b); s->setTextColor(C_TEXT); s->drawString(l, 20, y); }
    y += 42;
  }
  if (t->due && s) {
    s->setFont(&fonts::FreeSans12pt7b);
    s->setTextColor(done ? C_DIM : now > t->due ? C_ERR : t->due - now < CL_SOON_S ? C_WARN : C_ACCENT);
    s->drawString("By " + fmtTime(t->due, true) + (t->before ? ", before the service" : ""), 20, y);
  }
  if (t->due) y += 40;
  // Who did it, or what's waiting on it.
  String state;
  uint8_t stateColor = C_DIM;
  bool shown = false;  // ticked or reopened here, not yet back from the server
  for (auto &a : clShown) if (a.task == t->id && a.service == cl.service) shown = true;
  if (done && shown) { state = "Done"; stateColor = C_OK; }
  else if (done) {
    state = (t->st == 'c' ? "Checked, done by " : "Done by ") + (t->by.length() ? t->by : String("someone"));
    if (t->at > 1700000000) state += " at " + fmtTime(t->at, true);
    stateColor = C_OK;
  } else if (t->reopened.length()) { state = "Reopened by " + String(t->reopened); stateColor = C_WARN; }
  else if (t->needsCheck) state = cl.overview ? "Needs your check once it's done" : "The Director checks this one";
  if (state.length()) {
    for (auto &l : wrap(state, &fonts::FreeSans12pt7b, W - 40)) {
      if (s) { s->setFont(&fonts::FreeSans12pt7b); s->setTextColor(stateColor); s->drawString(l, 20, y); }
      y += 30;
    }
    y += 10;
  }
  y += 10;
  // Its sub-tasks, as on the list: a box to tick each, and its own sheet.
  for (size_t i = 0; i < t->subs.size(); i++) {
    uint8_t c;
    String note = taskNote(t->subs[i], clDone(t->subs[i]), c);
    y += clRow(s, y, t->subs[i], note, c, i + 1 < t->subs.size(), now);
  }
  if (!t->subs.empty()) y += 20;
  if (t->hint.length())
    for (auto &l : wrap(t->hint, &fonts::FreeSans12pt7b, W - 40)) {
      if (s) { s->setFont(&fonts::FreeSans12pt7b); s->setTextColor(C_TEXT); s->drawString(l, 20, y); }
      y += 30;
    }
  if (t->guide.length()) {
    static uint8_t modules[512];
    QRCode qr;
    bool made = false;
    for (uint8_t v = 3; v <= 10 && !made; v++)
      made = lgfx_qrcode_getBufferSize(v) <= sizeof modules && lgfx_qrcode_initText(&qr, modules, v, ECC_MEDIUM, t->guide.c_str()) == 0;
    if (made) {
      y += 20;
      const int quiet = 4, side = 240;
      int scale = side / (qr.size + 2 * quiet), px = scale * (qr.size + 2 * quiet), x0 = (W - px) / 2;
      if (s) {
        s->fillRect(x0, y, px, px, C_TEXT);
        for (int my = 0; my < qr.size; my++)
          for (int mx = 0; mx < qr.size; mx++)
            if (lgfx_qrcode_getModule(&qr, mx, my)) s->fillRect(x0 + (quiet + mx) * scale, y + (quiet + my) * scale, scale, scale, C_BG);
        s->setFont(&fonts::FreeSans9pt7b);
        s->setTextColor(C_DIM);
        s->setTextDatum(textdatum_t::top_center);
        s->drawString("Scan for the guide", W / 2, y + px + 10);
        s->setTextDatum(textdatum_t::top_left);
      }
      y += px + 40;
    }
  }
  Btn back{20, y + 24, 210, 62}, tick{250, y + 24, 210, 62};
  bool waits = !done && clSubsDone(*t) < (int)t->subs.size();  // done by ticking its sub-tasks, above
  if (s) {
    button(*s, back, "Back", C_HEADING, C_TEXT, &fonts::FreeSansBold12pt7b);
    if (waits) button(*s, tick, "Tick sub-tasks", C_RULE, C_DIM, &fonts::FreeSansBold9pt7b);
    else button(*s, tick, done ? "Not done" : "Done", done ? C_HEADING : C_OK, done ? C_TEXT : C_BG, &fonts::FreeSansBold12pt7b);
    s->setTextDatum(textdatum_t::top_left);
    clHits.push_back({back.x, back.y, back.x + back.w, back.y + back.h, CH_BACK, "", false});
    if (!waits) clHits.push_back({tick.x, tick.y, tick.x + tick.w, tick.y + tick.h, CH_TICK, t->id, done});
  }
  return back.y + back.h + 24;
}

static uint32_t clDrawnMs = 0;
static void drawChecklist() {
  time_t now = time(nullptr);
  clDrawnMs = millis();
  snapshotQueue();
  if (clDetail.length() && !detailLayout(nullptr, now)) clDetail = "";  // gone from the checklist
  int h = max(clDetail.length() ? detailLayout(nullptr, now) : checklistLayout(nullptr, now), VIEW_H);
  LGFX_Sprite &s = newContent(h);
  if (clDetail.length()) detailLayout(&s, now);
  else checklistLayout(&s, now);
  s.setTextDatum(textdatum_t::top_left);
  publishContent(contentCur ^ 1, s.height());
}

static void openChecklist() {
  checklistMode = true;
  clDetail = "";
  savedScroll = scrollY;
  scrollY = 0;
  velocity = 0;
  drawChecklist();
}

static void closeChecklist(time_t now) {
  checklistMode = false;
  clDetail = "";
  scrollY = savedScroll;
  rebuildContent(now);
}

// The tabs: Schedule, and Checklist (Overview on the Director's) with what's left: red when a task is overdue, amber
// when one is due soon, a tick when all is done. The one showing is lit.
static void drawTabs(time_t now) {
  int next = tabsCur ^ 1;
  LGFX_Sprite &t = tabsSpr[next];
  t.fillScreen(C_BG);
  const int half = W / 2;
  bool right = checklistMode;
  t.fillRect(right ? half : 0, 0, half, TABS_H, C_HEADER);
  t.fillRect(right ? half : 0, TABS_H - 4, half, 4, C_ACCENT);
  t.drawFastVLine(half, 10, TABS_H - 20, C_RULE);
  t.setFont(&fonts::FreeSansBold12pt7b);
  t.setTextDatum(textdatum_t::middle_center);
  t.setTextColor(right ? C_DIM : C_TEXT);
  t.drawString("Schedule", half / 2, TABS_H / 2 - 2);
  String label = cl.overview ? "Overview" : "Checklist";
  snapshotQueue();
  bool late, soon;
  int left = clLeft(now, late, soon);
  bool any = cl.service.length() && clTotal();
  meas.setFont(&fonts::FreeSansBold12pt7b);
  int lw = meas.textWidth(label), pw = any ? 40 : 0, x0 = half + (half - lw - (pw ? pw + 10 : 0)) / 2;
  t.setTextDatum(textdatum_t::middle_left);
  t.setTextColor(right ? C_TEXT : C_DIM);
  t.drawString(label, x0, TABS_H / 2 - 2);
  if (any) {
    int px = x0 + lw + 10, py = TABS_H / 2 - 14;
    uint8_t bg = !left ? C_OK : late ? C_ERR : soon ? C_WARN : C_RULE, fg = left && !late && !soon ? C_TEXT : C_BG;
    t.fillRoundRect(px, py, pw, 26, 13, bg);
    if (left) {
      t.setFont(&fonts::FreeSansBold9pt7b);
      t.setTextColor(fg);
      t.setTextDatum(textdatum_t::middle_center);
      t.drawString(String(left), px + pw / 2, py + 13);
    } else {
      for (int k = 0; k < 2; k++) {
        t.drawLine(px + 12, py + 13 + k, px + 18, py + 19 + k, C_BG);
        t.drawLine(px + 18, py + 19 + k, px + 29, py + 7 + k, C_BG);
      }
    }
  }
  t.setTextDatum(textdatum_t::top_left);
  publishTabs(next);
}

// Shows or hides the tabs: the content gets shorter or taller, so whatever is up is drawn again for it.
static void setTabs(bool on) {
  tabsH = on ? TABS_H : 0;
  VIEW_H = H - HEADER_H - tabsH;
  if (on) drawTabs(time(nullptr));
  Serial.printf("tabs: %s\n", on ? "shown" : "hidden");
}

// A tap at content y.
static void checklistTap(int x, int cy) {
  for (auto &hit : clHits) {
    if (x < hit.x0 || x >= hit.x1 || cy < hit.y0 || cy >= hit.y1) continue;
    switch (hit.kind) {
      case CH_BACK: {
        const ClTask *parent = nullptr;
        findTask(clDetail, nullptr, &parent);
        if (parent) { clDetail = parent->id; scrollY = 0; }  // a sub-task's sheet: back to its task's
        else { clDetail = ""; scrollY = savedClScroll; }
        break;
      }
      case CH_DETAIL:
        if (!clDetail.length()) savedClScroll = scrollY;  // from the list, not from a task's sheet to a sub-task's
        clDetail = hit.task;
        scrollY = 0;
        break;
      case CH_TICK:
        if (hit.task.startsWith("test-")) {  // "task 1": pretend, ticked here only (the task with its last sub-task)
          for (auto &t : cl.tasks) {
            if (hit.task == t.id.p) t.st = hit.done ? 'o' : 'd';
            bool mine = false, all = !t.subs.empty();
            for (auto &x : t.subs) {
              if (hit.task == x.id.p) { x.st = hit.done ? 'o' : 'd'; mine = true; }
              all = all && x.st != 'o';
            }
            if (mine) t.st = all ? 'd' : (hit.done ? 'o' : t.st);
          }
        } else clQueueAction('t', hit.task, !hit.done);
        // Done from its own sheet: back to the list (or its task's sheet). A sub-task ticked on its task's sheet stays.
        if (clDetail.length() && !hit.done && hit.task == clDetail) {
          const ClTask *parent = nullptr;
          findTask(clDetail, nullptr, &parent);
          if (parent) { clDetail = parent->id; scrollY = 0; }
          else { clDetail = ""; scrollY = savedClScroll; }
        }
        break;
      case CH_CHECK: clQueueAction('c', hit.task, true); break;
      case CH_VERDICT:
        if (hit.task.startsWith("test-")) {
          for (auto &t : cl.train)
            if (hit.task == t.person.p)
              for (const char *v : VERDICTS) if (hit.verdict == v) t.verdict = PStr(v);  // static: PStr only points
        } else clQueueCheckIn(hit.task, hit.station, hit.verdict);
        break;
      case CH_REOPEN: clQueueAction('r', hit.task, false); break;
      case CH_DIRECT:
        if (clSwitching.length()) break;  // asked already
        clSwitching = hit.done ? "on" : "off";
        clSwitchMs = millis();
        clQueueAction('m', "", hit.done);
        break;
      case CH_EXPAND: {
        bool was = false;
        for (size_t i = 0; i < clExpanded.size(); i++)
          if (clExpanded[i] == hit.task) { clExpanded.erase(clExpanded.begin() + i); was = true; break; }
        if (!was) clExpanded.push_back(hit.task);
        break;
      }
    }
    velocity = 0;
    drawChecklist();
    return;
  }
}

// ---------- main ----------

void setup() {
  Serial.begin(115200);
  lock = xSemaphoreCreateMutex();
  tlsGate = xSemaphoreCreateMutex();
  mbedtls_platform_set_calloc_free(tlsCalloc, tlsFree);  // before any TLS: see tlsCalloc
  Serial.printf("PSRAM %u free %u, heap free %u\n", ESP.getPsramSize(), ESP.getFreePsram(), ESP.getFreeHeap());

  buildLut();

  for (auto &h : headerSpr) {
    h.setPsram(true);  // internal RAM is needed for bounce buffers and TLS
    h.setColorDepth(lgfx::palette_4bit);
    h.createSprite(HEADER_H, W);
    h.setRotation(1);
  }
  for (auto &t : tabsSpr) {
    t.setPsram(true);
    t.setColorDepth(lgfx::palette_4bit);
    t.createSprite(TABS_H, W);
    t.setRotation(1);
  }

  initPanel();
  Serial.printf("heap free after panel %u\n", ESP.getFreeHeap());
  xTaskCreatePinnedToCore(touchTask, "touch", 4096, nullptr, 2, nullptr, 0);

  // Show the saved schedule (if any) while WiFi and the first fetch happen.
  bool cached = false;
  initStorage();
  loadToken();
  if (!loadConfig()) {
    message("No configuration", "Put config.json on the SD card");
    Serial.println("config: none found");
    for (;;) delay(1000);
  }
  Serial.printf("firmware %s\n", *FW_VERSION ? FW_VERSION : "local build");
  time_t fetched = 0;
  if (loadPlan(plan, fetched)) {
    cached = true;
    lastOk = fetched;
    status = "Saved copy - updating...";
    rebuildContent(time(nullptr));
    Serial.printf("load: %d items\n", (int)plan.items.size());
  }
  loadChecklistFiles();
  drawHeader(time(nullptr), cached ? status : "");

  // From here on the card is used only by the storage task (core 0). It tests the card first, and
  // WiFi waits for that: a busy WiFi link makes card writes fail (see "saved copy").
  if (storeIsSd && !cached) message("Checking SD card", "");
  xTaskCreatePinnedToCore(storeTask, "store", 8192, nullptr, 1, &storeTaskHandle, 0);
  for (uint32_t t = millis(); !cardChecked && millis() - t < 15000;) delay(50);

  if (!cached) message("Connecting to WiFi", conf.ssid);
  WiFi.onEvent([](WiFiEvent_t, WiFiEventInfo_t) { resyncWanted = true; }, ARDUINO_EVENT_WIFI_STA_GOT_IP);
  WiFi.persistent(false);  // credentials come from config.json; don't write them to flash (see afterFlashWrite)
  WiFi.mode(WIFI_STA);
  WiFi.setAutoReconnect(true);
  // Join the strongest access point with the network's name. The default (fast scan) takes the first one found on
  // the lowest channel, however far away, and then stays on it: a screen 2 m from one AP sat at -70 dBm on another.
  // Set once, it holds for every later WiFi.begin and for the driver's own reconnects.
  WiFi.setScanMethod(WIFI_ALL_CHANNEL_SCAN);
  WiFi.setSortMethod(WIFI_CONNECT_AP_BY_SIGNAL);
  WiFi.begin(conf.ssid.c_str(), conf.pass.c_str());
  uint32_t t0 = millis();
  while (WiFi.status() != WL_CONNECTED && millis() - t0 < 30000) delay(200);
  if (WiFi.status() != WL_CONNECTED) { if (!cached) message("WiFi not connected", "Retrying in background..."); }
  else Serial.printf("WiFi ok %s, AP %s ch %d, %d dBm\n", WiFi.localIP().toString().c_str(), WiFi.BSSIDstr().c_str(), WiFi.channel(), WiFi.RSSI());
  resyncWanted = true;  // WiFi start-up can shift the panel; don't wait for a connection that may not come

  configTzTime("AEST-10", "pool.ntp.org", "time.google.com");
  if (!cached) message("Syncing clock", "");
  t0 = millis();
  while (time(nullptr) < 1700000000 && millis() - t0 < 20000) delay(200);
  if (!cached) message("Loading run sheet", "");

  xTaskCreatePinnedToCore(fetchTask, "fetch", 16384, nullptr, 1, &fetchTaskHandle, 0);
  xTaskCreatePinnedToCore(eventsTask, "events", 8192, nullptr, 1, &eventsTaskHandle, 0);
}

// ---------- developer menu ----------
// Hold the clock for 3 s: a keypad asks for the developer code, then a menu shows the firmware,
// network, server, storage and memory, sets the update channel (Stable, Beta, Off), checks for an
// update now, restarts, and changes the WiFi network (scan, pick, type the password).
//
// The server checks the code (and locks out repeated wrong guesses). A screen that can't reach the
// server (the case where changing the WiFi matters most) checks it against the last code the server
// accepted on this screen, kept as a hash in internal flash, with its own lockout. So a screen must
// have been unlocked once while online before it can be unlocked offline.
//
// A new network is saved only once the screen has joined it AND reached the server through it
// (GET /healthz), so a network that connects but can't see the server (another VLAN, a guest
// network) is never saved. Until then nothing is written; after 30 s without both, the screen goes
// back to the network it was on. The menu stays unlocked throughout.

enum DevPage : uint8_t { DEV_MAIN, DEV_WIFI, DEV_NAME, DEV_PASS };
static void drawDevScreen();
static bool devMode = false, devUnlocked = false;
static DevPage devPage = DEV_MAIN;
static String devPin, devMsg;
static uint8_t devMsgColor = C_DIM;
static uint32_t devIdleMs = 0, devDrawnMs = 0;
static String devShownUpdateMsg;
static const Btn B_DEV_UNLOCK{250, 590, 210, 62};
static const Btn B_CH[3] = {{20, 326, 140, 56}, {170, 326, 140, 56}, {320, 326, 140, 56}};
static const char *CH_NAME[3] = {"stable", "beta", "off"};
static const char *CH_LABEL[3] = {"Stable", "Beta", "Off"};
static const Btn B_DEV_WIFI{20, 420, 210, 56}, B_DEV_CHECK{250, 420, 210, 56};
static const Btn B_DEV_RESTART{20, 590, 210, 62}, B_DEV_CLOSE{250, 590, 210, 62};
// The WiFi list and the password keyboard share the bottom row: Back/Cancel, Rescan/Connect.
static const Btn B_DEV_BACK{20, 590, 210, 62}, B_DEV_ACTION{250, 590, 210, 62};

// Offline unlock: a hash of the last accepted code (salted with the MAC), in internal flash only.
static const char *DEV_CODE_FILE = "/devcode";
static int devFails = 0;
static uint32_t devLockedUntil = 0;

static String devHash(const String &pin) {
  String in = "gsbc-dev:" + WiFi.macAddress() + ":" + pin;
  uint8_t out[32];
  mbedtls_sha256((const unsigned char *)in.c_str(), in.length(), out, 0);
  char hex[65];
  for (int i = 0; i < 32; i++) sprintf(hex + 2 * i, "%02x", out[i]);
  return String(hex);
}

static String readDevHash() {
  if (!haveFlashFs) return "";
  File f = LittleFS.open(DEV_CODE_FILE, "r");
  if (!f) return "";
  String h = f.readString();
  f.close();
  h.trim();
  return h;
}

static void rememberDevCode(const String &pin) {
  if (!haveFlashFs) return;
  String h = devHash(pin);
  if (h == readDevHash()) return;  // flash writes upset the panel: only when it changed
  File f = LittleFS.open(DEV_CODE_FILE, "w");
  if (f) { f.print(h); f.close(); }
  afterFlashWrite();
}

// ----- WiFi scan and switch -----
// The list ends with a "Hidden network..." row (ssid empty), which asks for the name: hidden
// networks don't broadcast it. Its signal is the strongest hidden one heard, if any.
struct Net { String ssid; int rssi; wifi_auth_mode_t auth; };
static const int NO_RSSI = -999;
static bool netHidden = false;  // the network being picked was typed in (so may be open)
static std::vector<Net> nets;
static bool scanning = false;
static String netSsid, netPass;  // the network being picked, and its password as typed
static bool kbShift = false, kbSym = false;
static bool switching = false, switchJoined = false, switchSawDown = false;
static bool restartAllowed() { return !devMode && !switching; }

// WiFi is up but nothing new reaches the server (see tlsCalloc): free the stream's memory, then restart. In loop(),
// which always runs: the fetch task can sleep for 15 minutes while the stream is up.
static void connWatch() {
  uint32_t since = connFailSinceMs;
  if (!since || WiFi.status() != WL_CONNECTED) return;
  static uint32_t droppedFor = 0;
  uint32_t failing = millis() - since;
  if (failing > CONN_DROP_MS && droppedFor != since) {
    droppedFor = since;
    dropStream = true;
    Serial.printf("server: no new connection for %u s, dropping the stream (heap %u, largest %u)\n", failing / 1000,
                  ESP.getFreeHeap(), heap_caps_get_largest_free_block(MALLOC_CAP_INTERNAL));
  }
  if (failing > CONN_RESTART_MS && restartAllowed()) {
    Serial.printf("server: no new connection for %u s, restarting\n", failing / 1000);
    Serial.flush();
    esp_restart();
  }
}
static uint32_t switchStart = 0;
static const uint32_t SWITCH_MS = 30000;
static String prevSsid, prevPass;
static const int MAX_NETS = 7;
static Btn netRow(int i) { return {20, 96 + i * 64, 440, 58}; }

// ESP-IDF won't scan while the station is trying to join a network (the scan fails at once),
// and it tries non-stop when the saved network is out of range (a screen moved to another site).
// So stop trying for the scan (the fetch task turns auto-reconnect back on), and retry a scan
// that fails anyway: the attempt can take a moment to stop.
static int scanTries = 0;
static const int SCAN_TRIES = 5;

static void beginScan() {
  if (WiFi.status() != WL_CONNECTED) {
    WiFi.setAutoReconnect(false);
    WiFi.disconnect();
    delay(300);
  }
  WiFi.scanDelete();
  int r = WiFi.scanNetworks(true, true);  // async, hidden networks included: devPoll collects the result
  Serial.printf("wifi: scan started (try %d, %d)\n", scanTries + 1, r);
}

static void startScan() {
  wifiHold = true;
  scanning = true;
  nets.clear();
  scanTries = 0;
  beginScan();
}

static void collectScan(int n) {
  nets.clear();
  int hiddenRssi = NO_RSSI;
  for (int i = 0; i < n; i++) {
    String ssid = WiFi.SSID(i);
    int rssi = WiFi.RSSI(i);
    if (!ssid.length()) { hiddenRssi = max(hiddenRssi, rssi); continue; }
    bool dup = false;
    for (auto &x : nets) if (x.ssid == ssid) { dup = true; if (rssi > x.rssi) x.rssi = rssi; }
    if (!dup) nets.push_back({ssid, rssi, WiFi.encryptionType(i)});
  }
  std::sort(nets.begin(), nets.end(), [](const Net &a, const Net &b) { return a.rssi > b.rssi; });
  if ((int)nets.size() > MAX_NETS - 1) nets.resize(MAX_NETS - 1);
  nets.push_back({"", hiddenRssi, WIFI_AUTH_WPA2_PSK});
  WiFi.scanDelete();
  scanning = false;
  if (!switching) wifiHold = false;
}

static void startSwitch(const String &ssid, const String &pass) {
  prevSsid = conf.ssid;
  prevPass = conf.pass;
  netSsid = ssid;
  nets.clear();  // the page shows the attempt, then its outcome; Rescan lists them again
  switching = true;
  switchJoined = false;
  switchSawDown = false;
  switchStart = millis();
  wifiHold = true;
  devPage = DEV_WIFI;
  devMsg = "Connecting to " + ssid + "...";
  devMsgColor = C_DIM;
  Serial.printf("wifi: trying %s\n", ssid.c_str());
  WiFi.disconnect();
  delay(100);
  WiFi.begin(ssid.c_str(), pass.c_str());
}

// Called from devPoll while switching: saves the new network once the server answers through it,
// else goes back to the previous one.
static bool serverAnswers() {
  WiFiClientSecure c;
  int status = 0;
  bool ok = serverRequest(c, "GET", "/healthz", "", status) && status == 200;
  c.stop();
  return ok;
}

static void pollSwitch() {
  static uint32_t lastTry = 0;
  // Joined only after the old connection was seen to drop (disconnect is asynchronous, so the old
  // network could otherwise pass the server check). A hidden network may report a blank SSID.
  bool connected = WiFi.status() == WL_CONNECTED;
  if (!connected) switchSawDown = true;
  String now = connected ? WiFi.SSID() : String("");
  bool joined = connected && switchSawDown && (now == netSsid || !now.length());
  if (joined && !switchJoined) {
    switchJoined = true;
    devMsg = "Joined " + netSsid + ", checking the server...";
    devMsgColor = C_DIM;
    drawDevScreen();
    lastTry = 0;
  }
  if (joined && millis() - lastTry > 3000) {
    lastTry = millis();
    if (serverAnswers()) {
      conf.ssid = netSsid;
      conf.pass = netPass;
      saveConfig();
      switching = false;
      wifiHold = false;
      netPass = "";
      devPage = DEV_MAIN;
      devMsg = "Connected to " + conf.ssid + " (" + WiFi.localIP().toString() + "), server OK, saved";
      devMsgColor = C_ACCENT;
      Serial.printf("wifi: switched to %s, server reachable, saved\n", conf.ssid.c_str());
      if (eventsTaskHandle) xTaskNotifyGive(eventsTaskHandle);
      devIdleMs = millis();
      drawDevScreen();
      return;
    }
  }
  if (millis() - switchStart < SWITCH_MS) return;
  Serial.printf("wifi: %s %s, back to %s\n", netSsid.c_str(), switchJoined ? "has no route to the server" : "failed", prevSsid.c_str());
  WiFi.disconnect();
  delay(100);
  WiFi.begin(prevSsid.c_str(), prevPass.c_str());
  switching = false;
  wifiHold = false;
  netPass = "";
  devMsg = switchJoined ? "Joined " + netSsid + " but the server didn't answer. Not saved, back on " + prevSsid
                        : "Couldn't join " + netSsid + " (wrong password?). Not saved, back on " + prevSsid;
  devMsgColor = C_ERR;
  devIdleMs = millis();
  drawDevScreen();
}

// ----- the password keyboard -----
// Four rows of ten, then Shift, symbols, space and delete. Codes below ' ' are the special keys.
enum : char { K_SHIFT = 1, K_SYM = 2, K_DEL = 3 };
struct Key { Btn b; char c; };
static const char *KB_LOWER[4] = {"1234567890", "qwertyuiop", "asdfghjkl-", "zxcvbnm_.@"};
static const char *KB_UPPER[4] = {"1234567890", "QWERTYUIOP", "ASDFGHJKL-", "ZXCVBNM_.@"};
static const char *KB_SYM[4] = {"1234567890", "!@#$%^&*()", "-_=+[]{}\\|", ";:'\",.<>/?"};
static const int KB_Y = 196, KB_PITCH = 64, KB_H = 56;

static int kbKeys(Key *out) {
  const char **rows = kbSym ? KB_SYM : kbShift ? KB_UPPER : KB_LOWER;
  int n = 0;
  for (int r = 0; r < 4; r++)
    for (int i = 0; i < 10; i++) out[n++] = {{7 + i * 47, KB_Y + r * KB_PITCH, 43, KB_H}, rows[r][i]};
  int y = KB_Y + 4 * KB_PITCH;
  out[n++] = {{7, y, 90, KB_H}, K_SHIFT};
  out[n++] = {{101, y, 90, KB_H}, K_SYM};
  if (kbSym) {
    out[n++] = {{195, y, 43, KB_H}, '`'};
    out[n++] = {{242, y, 43, KB_H}, '~'};
    out[n++] = {{289, y, 90, KB_H}, ' '};
  } else {
    out[n++] = {{195, y, 184, KB_H}, ' '};
  }
  out[n++] = {{383, y, 90, KB_H}, K_DEL};
  return n;
}

// The longest tail of `s` that fits in maxW (so the end of a long password stays in view).
static String fitTail(const String &s, const lgfx::IFont *font, int maxW) {
  meas.setFont(font);
  int i = 0;
  while (i < (int)s.length() && meas.textWidth(s.substring(i)) > maxW) i++;
  return s.substring(i);
}

static String fitHead(const String &s, const lgfx::IFont *font, int maxW) {
  meas.setFont(font);
  if (meas.textWidth(s) <= maxW) return s;
  String t = s;
  while (t.length() > 1 && meas.textWidth(t + "...") > maxW) t.remove(t.length() - 1);
  return t + "...";
}

static const char *resetReason() {
  switch (esp_reset_reason()) {
    case ESP_RST_POWERON: return "power on";
    case ESP_RST_SW: return "restart (update or menu)";
    case ESP_RST_PANIC: return "CRASH";
    case ESP_RST_INT_WDT: case ESP_RST_TASK_WDT: case ESP_RST_WDT: return "WATCHDOG (hung)";
    case ESP_RST_BROWNOUT: return "BROWNOUT (power dip)";
    case ESP_RST_EXT: return "reset button";
    default: return "other";
  }
}

static String fmtUptime(uint32_t s) {
  char b[32];
  if (s >= 86400) snprintf(b, sizeof b, "%ud %uh %um", s / 86400, s / 3600 % 24, s / 60 % 60);
  else snprintf(b, sizeof b, "%uh %um", s / 3600, s / 60 % 60);
  return b;
}

static void drawDevMain(LGFX_Sprite &s) {
  s.setFont(&fonts::FreeSans9pt7b);
  s.setTextColor(C_DIM);
  bool up = WiFi.status() == WL_CONNECTED;
  Link lk = linkState;
  xSemaphoreTake(lock, portMAX_DELAY);
  String storage = storageInfo;  // from the storage task
  String approvedAs = screenName;
  xSemaphoreGive(lock);
  std::vector<String> lines = {
    (*FW_VERSION ? String("Firmware v") + FW_VERSION : String("Firmware: local build")) + "    up " + fmtUptime(millis() / 1000),
    String("Last restart: ") + resetReason(),
    up ? "WiFi " + WiFi.SSID() + "    " + WiFi.RSSI() + " dBm    channel " + WiFi.channel()
       : "WiFi " + conf.ssid + ": NOT CONNECTED",
    up ? "Access point " + WiFi.BSSIDstr() : String(""),
    up ? "IP " + WiFi.localIP().toString() + "    gateway " + WiFi.gatewayIP().toString() : String(""),
    "MAC " + WiFi.macAddress(),
    String("Server ") + (viaTunnel ? "via the tunnel" : "on the LAN (" + conf.server + ")") + "    link " +
      (lk == LINK_UP ? "up" : lk == LINK_TRYING ? "connecting" : "DOWN"),
    "Screen: " + (approvedAs.length() ? approvedAs : currentToken().length() ? String("approved") : String("not approved")),
    "Run sheet from the server at " + (lastOk ? fmtTime(lastOk, true) : String("never")),
    storage,
    "Memory free: " + String(ESP.getFreeHeap() / 1024) + " KB (lowest " + String(ESP.getMinFreeHeap() / 1024) +
      " KB), PSRAM " + String(ESP.getFreePsram() / 1024) + " KB",
  };
  int y = 56;
  for (auto &l : lines) {
    if (l.length()) s.drawString(fitHead(l, &fonts::FreeSans9pt7b, W - 40), 20, y);
    y += 23;
  }
  s.setFont(&fonts::FreeSansBold12pt7b);
  s.setTextColor(C_TEXT);
  s.drawString("Update channel", 20, 294);
  for (int i = 0; i < 3; i++) {
    bool on = conf.channel == CH_NAME[i];
    button(s, B_CH[i], CH_LABEL[i], on ? C_ACCENT : C_HEADING, on ? C_BG : C_TEXT, &fonts::FreeSansBold12pt7b);
  }
  s.setFont(&fonts::FreeSans9pt7b);
  s.setTextColor(C_DIM);
  s.setTextDatum(textdatum_t::top_left);
  s.drawString("Beta: newest build from any branch. Off: never update.", 20, 390);
  button(s, B_DEV_WIFI, "Change WiFi", C_HEADING, C_TEXT, &fonts::FreeSansBold12pt7b);
  button(s, B_DEV_CHECK, "Check update", C_HEADING, C_TEXT, &fonts::FreeSansBold12pt7b);
  button(s, B_DEV_RESTART, "Restart", C_HEADING, C_TEXT, &fonts::FreeSansBold12pt7b);
  button(s, B_DEV_CLOSE, "Close", C_HEADING, C_TEXT, &fonts::FreeSansBold12pt7b);
}

static void drawDevWifi(LGFX_Sprite &s) {
  s.setFont(&fonts::FreeSans9pt7b);
  s.setTextColor(C_DIM);
  bool up = WiFi.status() == WL_CONNECTED;
  s.drawString(fitHead(switching ? String("Trying ") + netSsid : up ? "On " + WiFi.SSID() : String("Not connected"),
                       &fonts::FreeSans9pt7b, W - 40), 20, 56);
  if (scanning) {
    s.setTextDatum(textdatum_t::middle_center);
    s.drawString("Scanning...", W / 2, 200);
  } else if (nets.empty() && !switching && !devMsg.length()) {
    s.setTextDatum(textdatum_t::middle_center);
    s.drawString("No networks found", W / 2, 200);
  }
  if (!scanning && !switching) {
    for (int i = 0; i < (int)nets.size(); i++) {
      Btn b = netRow(i);
      const Net &n = nets[i];
      bool current = up && n.ssid.length() && n.ssid == WiFi.SSID();
      bool enterprise = n.auth == WIFI_AUTH_WPA2_ENTERPRISE || n.auth == WIFI_AUTH_WPA3_ENTERPRISE ||
                        n.auth == WIFI_AUTH_WPA2_WPA3_ENTERPRISE;
      s.fillRoundRect(b.x, b.y, b.w, b.h, 10, C_HEADING);
      if (current) s.drawRoundRect(b.x, b.y, b.w, b.h, 10, C_ACCENT);
      String right = n.rssi == NO_RSSI ? String("") : String(n.rssi) + " dBm" + (enterprise ? "  (enterprise)" : n.auth == WIFI_AUTH_OPEN ? "  open" : "");
      s.setFont(&fonts::FreeSans9pt7b);
      s.setTextColor(C_DIM);
      s.setTextDatum(textdatum_t::middle_right);
      s.drawString(right, b.x + b.w - 14, b.y + b.h / 2);
      meas.setFont(&fonts::FreeSans9pt7b);
      int rw = meas.textWidth(right);
      s.setTextDatum(textdatum_t::middle_left);
      s.setTextColor(enterprise ? C_FAINT : current ? C_ACCENT : C_TEXT);
      String label = n.ssid.length() ? n.ssid : String("Hidden network...");
      s.drawString(fitHead(label, &fonts::FreeSansBold12pt7b, b.w - rw - 44), b.x + 14, b.y + b.h / 2);
      s.setFont(&fonts::FreeSansBold12pt7b);
    }
  }
  s.setTextDatum(textdatum_t::top_left);
  button(s, B_DEV_BACK, "Back", C_HEADING, switching ? C_FAINT : C_TEXT, &fonts::FreeSansBold12pt7b);
  button(s, B_DEV_ACTION, "Rescan", C_HEADING, scanning || switching ? C_FAINT : C_TEXT, &fonts::FreeSansBold12pt7b);
}

// A hidden network may be open: then the password is left empty.
static bool passReady() { return netPass.length() >= 8 || (netHidden && netPass.length() == 0); }

// The keyboard page, for a hidden network's name (DEV_NAME) or a password (DEV_PASS).
static void drawDevPass(LGFX_Sprite &s) {
  bool name = devPage == DEV_NAME;
  const String &text = name ? netSsid : netPass;
  s.setFont(&fonts::FreeSans9pt7b);
  s.setTextColor(C_DIM);
  s.drawString(fitHead(name ? String("The hidden network's name, exactly (capitals and spaces count)")
                            : "Password for " + netSsid + (netHidden ? " (empty if open)" : ""),
                       &fonts::FreeSans9pt7b, W - 40), 20, 56);
  s.drawRoundRect(20, 90, W - 40, 56, 8, C_ACCENT);
  s.setFont(&fonts::FreeSans12pt7b);
  s.setTextColor(C_TEXT);
  s.setTextDatum(textdatum_t::middle_left);
  s.drawString(fitTail(text + "_", &fonts::FreeSans12pt7b, W - 72), 36, 118);
  Key keys[48];
  int n = kbKeys(keys);
  for (int i = 0; i < n; i++) {
    char c = keys[i].c;
    char d[2] = {c, 0};
    const char *label = c == K_SHIFT ? "Shift" : c == K_SYM ? (kbSym ? "abc" : "#+=") : c == K_DEL ? "Del" : c == ' ' ? "space" : d;
    bool lit = (c == K_SHIFT && kbShift && !kbSym) || (c == K_SYM && kbSym);
    button(s, keys[i].b, label, lit ? C_ACCENT : C_HEADING, lit ? C_BG : C_TEXT,
           c < ' ' || c == ' ' ? &fonts::FreeSans9pt7b : &fonts::FreeSansBold12pt7b);
  }
  s.setTextDatum(textdatum_t::top_left);
  bool ready = name ? netSsid.length() > 0 : passReady();  // WPA needs 8 to 63
  button(s, B_DEV_BACK, name ? "Back" : "Cancel", C_HEADING, C_TEXT, &fonts::FreeSansBold12pt7b);
  button(s, B_DEV_ACTION, name ? "Next" : "Connect", ready ? C_ACCENT : C_HEADING, ready ? C_BG : C_FAINT, &fonts::FreeSansBold12pt7b);
}

static void drawDevScreen() {
  devDrawnMs = millis();
  LGFX_Sprite &s = newContent(VIEW_H);
  s.setTextDatum(textdatum_t::top_left);
  s.setFont(&fonts::FreeSansBold12pt7b);
  s.setTextColor(C_TEXT);
  s.drawString(!devUnlocked || devPage == DEV_MAIN ? "Developer" : devPage == DEV_WIFI ? "WiFi networks" : devPage == DEV_NAME ? "Hidden network" : "WiFi password", 20, 22);
  if (!devUnlocked) {
    // A dot per digit entered (the code's length isn't known here: 4-8).
    int n = devPin.length();
    for (int i = 0; i < n; i++) s.fillCircle(W / 2 - (n - 1) * 15 + i * 30, 190, 8, C_TEXT);
    s.setFont(&fonts::FreeSans9pt7b);
    s.setTextColor(devMsgColor);
    s.setTextDatum(textdatum_t::middle_center);
    s.drawString(devMsg.length() ? devMsg : String("Enter the developer code"), W / 2, 236);
    for (int i = 0; i < 12; i++) {
      char k = KEYS[i];
      const char *label = k == 'C' ? "Clear" : k == '<' ? "Del" : nullptr;
      char d[2] = {k, 0};
      button(s, keyBtn(i), label ? label : d, C_HEADING, C_TEXT, label ? &fonts::FreeSans12pt7b : &fonts::FreeSansBold18pt7b);
    }
    button(s, B_CANCEL, "Cancel", C_HEADING, C_TEXT, &fonts::FreeSansBold12pt7b);
    bool ready = n >= 4;
    button(s, B_DEV_UNLOCK, "Unlock", ready ? C_ACCENT : C_HEADING, ready ? C_BG : C_FAINT, &fonts::FreeSansBold12pt7b);
  } else {
    if (devPage == DEV_MAIN) drawDevMain(s);
    else if (devPage == DEV_WIFI) drawDevWifi(s);
    else drawDevPass(s);  // DEV_NAME or DEV_PASS
    // The message line: under the buttons on the main page, above the bottom row elsewhere.
    s.setFont(&fonts::FreeSans9pt7b);
    s.setTextColor(devMsgColor);
    s.setTextDatum(textdatum_t::middle_center);
    int y = devPage == DEV_MAIN ? 520 : devPage == DEV_WIFI ? 562 : 170;
    if (devPage == DEV_WIFI && nets.empty() && !scanning) {
      auto ls = wrap(devMsg, &fonts::FreeSans9pt7b, W - 40);  // long outcomes: wrapped, mid-page
      for (int i = 0; i < (int)ls.size(); i++) s.drawString(ls[i], W / 2, 200 + i * 24);
    }
    else s.drawString(fitHead(devMsg, &fonts::FreeSans9pt7b, W - 40), W / 2, y);
  }
  s.setTextDatum(textdatum_t::top_left);
  publishContent(contentCur ^ 1, VIEW_H);
}

static void openDev() {
  devMode = true;
  devUnlocked = false;
  devPage = DEV_MAIN;
  devPin = "";
  devMsg = "";
  devMsgColor = C_DIM;
  devIdleMs = millis();
  savedScroll = scrollY;
  scrollY = 0;
  velocity = 0;
  drawDevScreen();
}

static void closeDev(time_t now) {
  devMode = false;
  devUnlocked = false;
  devPin = "";
  netPass = "";
  if (scanning) { WiFi.scanDelete(); scanning = false; }
  if (!switching) wifiHold = false;
  scrollY = savedScroll;
  rebuildContent(now);
}

static void markUnlocked() {
  devUnlocked = true;
  devFails = 0;
  devMsg = "";
  devMsgColor = C_DIM;
  requestStorageInfo();
  xSemaphoreTake(lock, portMAX_DELAY);
  devShownUpdateMsg = updateMsg;  // show only outcomes from now on
  xSemaphoreGive(lock);
}

static void sendDevUnlock() {
  // With the server's hash, at once; the code is also remembered for unlocking offline.
  Codes k = currentCodes();
  if (k.known && k.dev.length()) {
    if (millis() < devLockedUntil) devMsg = "Too many wrong codes, try again later";
    else if (saltedHash(k.salt, devPin) == k.dev) { rememberDevCode(devPin); markUnlocked(); }
    else {
      devMsg = "Wrong code";
      if (++devFails >= 5) { devLockedUntil = millis() + 10 * 60 * 1000; devFails = 0; }
    }
    if (!devUnlocked) devMsgColor = C_ERR;
    Serial.printf("dev: unlock %s\n", devUnlocked ? "ok" : devMsg.c_str());
    devPin = "";
    drawDevScreen();
    return;
  }
  devMsg = "Checking...";
  devMsgColor = C_DIM;
  drawDevScreen();
  JsonDocument req;
  req["pin"] = devPin;
  String body;
  serializeJson(req, body);
  WiFiClientSecure c;
  int status = 0;
  JsonDocument res;
  bool sent = WiFi.status() == WL_CONNECTED && serverRequest(c, "POST", "/dev/unlock", body, status);
  if (sent) deserializeJson(res, c);
  c.stop();
  // Off site, a screen not yet approved isn't let in (401): check the code offline, as with no server, so the
  // WiFi can still be changed.
  bool unapproved = sent && status == 401;
  if (unapproved) sent = false;
  if (sent) {
    bool ok = status == 200 && (res["ok"] | false);
    if (ok) { rememberDevCode(devPin); markUnlocked(); }
    else { devMsg = String(res["message"] | "Wrong code"); devMsgColor = C_ERR; }
    Serial.printf("dev: unlock %s\n", ok ? "ok" : devMsg.c_str());
  } else {
    // No server: check the code this screen last had accepted, with a lockout of its own.
    String saved = readDevHash();
    if (millis() < devLockedUntil) devMsg = "Too many wrong codes, try again later";
    else if (!saved.length()) devMsg = unapproved ? "Approve this screen first (it was never unlocked on site)" : "Server unreachable (and never unlocked online)";
    else if (devHash(devPin) == saved) { markUnlocked(); devMsg = unapproved ? "Screen not approved yet: unlocked offline" : "Server unreachable: unlocked offline"; }
    else {
      devMsg = "Wrong code (offline check)";
      if (++devFails >= 5) { devLockedUntil = millis() + 10 * 60 * 1000; devFails = 0; }
    }
    if (!devUnlocked) devMsgColor = C_ERR;
    Serial.printf("dev: offline unlock %s\n", devUnlocked ? "ok" : devMsg.c_str());
  }
  devPin = "";  // don't keep the code around
  drawDevScreen();
}

static void devCheckNow() {
  updateNow = true;
  if (fetchTaskHandle) xTaskNotifyGive(fetchTaskHandle);
}

// Handles a tap on the developer screen (content coordinates). Returns true if it should close.
static bool devTap(int px, int py) {
  devIdleMs = millis();
  if (!devUnlocked) {
    if (B_CANCEL.hit(px, py)) return true;
    if (B_DEV_UNLOCK.hit(px, py)) {
      if (devPin.length() >= 4) sendDevUnlock();
      return false;
    }
    for (int i = 0; i < 12; i++) {
      if (!keyBtn(i).hit(px, py)) continue;
      char k = KEYS[i];
      if (k == 'C') devPin = "";
      else if (k == '<') { if (devPin.length()) devPin.remove(devPin.length() - 1); }
      else if (devPin.length() < 8) devPin += k;
      devMsg = "";
      devMsgColor = C_DIM;
    }
    drawDevScreen();
    return false;
  }
  if (switching) return false;  // wait for the attempt to finish (30 s at most)

  if (devPage == DEV_WIFI) {
    if (B_DEV_BACK.hit(px, py)) { devPage = DEV_MAIN; devMsg = ""; if (scanning) { WiFi.scanDelete(); scanning = false; } wifiHold = false; }
    else if (B_DEV_ACTION.hit(px, py) && !scanning) { devMsg = ""; startScan(); }
    else if (!scanning) {
      for (int i = 0; i < (int)nets.size(); i++) {
        if (!netRow(i).hit(px, py)) continue;
        const Net &n = nets[i];
        netHidden = !n.ssid.length();
        if (netHidden) {
          netSsid = "";
          netPass = "";
          kbShift = kbSym = false;
          devMsg = "";
          devPage = DEV_NAME;
        } else if (n.auth == WIFI_AUTH_WPA2_ENTERPRISE || n.auth == WIFI_AUTH_WPA3_ENTERPRISE || n.auth == WIFI_AUTH_WPA2_WPA3_ENTERPRISE) {
          devMsg = "Enterprise (username) networks aren't supported";
          devMsgColor = C_ERR;
        } else if (n.auth == WIFI_AUTH_OPEN) {
          netSsid = n.ssid;
          netPass = "";
          startSwitch(netSsid, "");
        } else {
          netSsid = n.ssid;
          netPass = "";
          kbShift = kbSym = false;
          devMsg = "";
          devPage = DEV_PASS;
        }
      }
    }
    drawDevScreen();
    return false;
  }

  if (devPage == DEV_NAME || devPage == DEV_PASS) {
    bool name = devPage == DEV_NAME;
    String &text = name ? netSsid : netPass;
    if (B_DEV_BACK.hit(px, py)) {
      netPass = "";
      devMsg = "";
      devPage = name || !netHidden ? DEV_WIFI : DEV_NAME;
    } else if (B_DEV_ACTION.hit(px, py)) {
      if (name) {
        if (netSsid.length()) { netPass = ""; kbShift = kbSym = false; devMsg = ""; devPage = DEV_PASS; }
      } else if (passReady()) startSwitch(netSsid, netPass);
      else { devMsg = "WiFi passwords are 8 to 63 characters"; devMsgColor = C_ERR; }
    } else {
      Key keys[48];
      int n = kbKeys(keys);
      for (int i = 0; i < n; i++) {
        if (!keys[i].b.hit(px, py)) continue;
        char c = keys[i].c;
        if (c == K_SHIFT) { kbShift = !kbShift; kbSym = false; }
        else if (c == K_SYM) kbSym = !kbSym;
        else if (c == K_DEL) { if (text.length()) text.remove(text.length() - 1); }
        else if ((int)text.length() < (name ? 32 : 63)) text += c;
        devMsg = "";
        devMsgColor = C_DIM;
      }
    }
    drawDevScreen();
    return false;
  }

  if (B_DEV_CLOSE.hit(px, py)) return true;
  if (B_DEV_RESTART.hit(px, py)) {
    message("Restarting", "");
    Serial.println("dev: restart");
    flushStorage(3000);  // let a channel or WiFi change finish saving
    delay(300);
    ESP.restart();
  }
  for (int i = 0; i < 3; i++) {
    if (!B_CH[i].hit(px, py) || conf.channel == CH_NAME[i]) continue;
    saveChannel(CH_NAME[i]);
    devMsg = String("Channel set to ") + CH_LABEL[i] + (i < 2 ? ", checking..." : "");
    devMsgColor = C_ACCENT;
    if (i < 2) devCheckNow();
  }
  if (B_DEV_CHECK.hit(px, py)) {
    devMsg = "Checking...";
    devMsgColor = C_DIM;
    devCheckNow();
  }
  if (B_DEV_WIFI.hit(px, py)) {
    devPage = DEV_WIFI;
    devMsg = "";
    startScan();
  }
  drawDevScreen();
  return false;
}

// While the developer menu is open: collects a scan, follows a network switch, shows each new
// outcome of an update check, and refreshes the main page's figures every 2 s.
static void devPoll() {
  if (!devUnlocked) return;
  if (scanning) {
    int n = WiFi.scanComplete();
    if (n >= 0) { Serial.printf("wifi: scan found %d\n", n); collectScan(n); drawDevScreen(); }
    else if (n == WIFI_SCAN_FAILED && ++scanTries < SCAN_TRIES) {
      Serial.println("wifi: scan failed, retrying");
      beginScan();
    } else if (n == WIFI_SCAN_FAILED) {
      Serial.println("wifi: scan failed");
      scanning = false;
      if (!switching) wifiHold = false;
      devMsg = "Scan failed, try Rescan";
      devMsgColor = C_ERR;
      drawDevScreen();
    }
  }
  if (switching) pollSwitch();
  xSemaphoreTake(lock, portMAX_DELAY);
  String m = updateMsg;
  xSemaphoreGive(lock);
  if (m != devShownUpdateMsg) {
    devShownUpdateMsg = m;
    if (devPage == DEV_MAIN) {
      devMsg = m;
      devMsgColor = C_DIM;
      drawDevScreen();
    }
  }
  if (devPage == DEV_MAIN && millis() - devDrawnMs > 2000) drawDevScreen();
}

// Test gestures over USB serial: "tap X Y" or "drag X1 Y1 X2 Y2 MS" (portrait pixels; MS how long the finger moves),
// "pattern MS": the whole panel white for MS, for tools/screen to find the screen in its camera's picture; and
// "train N": N pretend trainees on the checklist, to see "How did they go?" (their answers never leave the screen);
// "task 1": a pretend task with sub-tasks, first on its checklist ("task 0" takes it off; its ticks stay on the screen).
// Only from the USB port: the screen reads nothing else from serial, and the network never reaches this.
static void pollSerial() {
  static String line;
  static uint32_t whiteStart = 0, whiteMs = 0;
  if (testWhite && millis() - whiteStart >= whiteMs) testWhite = false;
  while (Serial.available()) {
    char c = Serial.read();
    if (c != '\n' && c != '\r') { if (line.length() < 80) line += c; continue; }
    int a, b, x, y, ms;
    if (sscanf(line.c_str(), "tap %d %d", &a, &b) == 2) {
      injX1 = injX2 = a; injY1 = injY2 = b; injStart = millis(); injMs = 80;
      Serial.printf("test: tap %d %d\n", a, b);
    } else if (sscanf(line.c_str(), "drag %d %d %d %d %d", &a, &b, &x, &y, &ms) == 5) {
      injX1 = a; injY1 = b; injX2 = x; injY2 = y; injStart = millis(); injMs = constrain(ms, 50, 5000);
      Serial.printf("test: drag %d %d to %d %d over %d ms\n", a, b, x, y, ms);
    } else if (sscanf(line.c_str(), "pattern %d", &ms) == 1) {
      whiteStart = millis(); whiteMs = constrain(ms, 100, 10000); testWhite = true;
      Serial.printf("test: pattern for %d ms\n", (int)whiteMs);
    } else if (sscanf(line.c_str(), "task %d", &a) == 1) {
      testTask = a != 0;
      xSemaphoreTake(lock, portMAX_DELAY);
      clChanged = true;
      xSemaphoreGive(lock);
      Serial.printf("test: pretend task %s\n", testTask ? "on" : "off");
    } else if (sscanf(line.c_str(), "train %d", &a) == 1) {
      testTrainees = constrain(a, 0, 6);
      xSemaphoreTake(lock, portMAX_DELAY);
      clChanged = true;
      xSemaphoreGive(lock);
      Serial.printf("test: %d pretend trainees\n", testTrainees);
    } else if (line.length()) Serial.printf("test: unknown \"%s\" (tap X Y, drag X1 Y1 X2 Y2 MS, pattern MS, train N, task 0|1)\n", line.c_str());
    line = "";
  }
}

void loop() {
  static uint32_t lastMs = millis(), lastHeaderMs = 0;
  pollSerial();
  static bool haveContent = false;
  uint32_t ms = millis();
  float dt = (ms - lastMs) / 1000.0f;
  lastMs = ms;
  time_t now = time(nullptr);

  String st;
  bool rebuild = false;
  xSemaphoreTake(lock, portMAX_DELAY);
  if (hasIncoming) {
    hasIncoming = false;
    if (incoming.sig != plan.sig) { plan = incoming; rebuild = true; queuePlanSave(plan, lastOk); }
  }
  if (hasServerProgress) {
    hasServerProgress = false;
    doneService = serverService;
    doneId = serverDone;
  }
  st = status;
  bool clReparse = clChanged;
  clChanged = false;
  // Enrolment's page stands in for the run sheet until the screen is approved (the developer menu still opens
  // over it, for changing the WiFi).
  static Enrol enrolNow;
  static bool enrolDrawn = false;
  if (enrolChanged) {
    enrolChanged = false;
    bool was = enrolNow.active;
    enrolNow = enrolState;
    enrolDrawn = false;
    if (was && !enrolNow.active) rebuild = true;
  }
  xSemaphoreGive(lock);
  if (haveContent && doneIndex() != doneIdx) rebuild = true;
  static bool clRedraw = false;
  // Asked to direct (or not): the button says "Switching..." till a checklist shows it, or 30 s (it was refused, say).
  if (clSwitching.length() && millis() - clSwitchMs > 30000) { clSwitching = ""; clRedraw = checklistMode; }
  if (clReparse) {
    parseChecklist();
    bool directing = cl.dir == "auto" || cl.dir == "on";
    if (!cl.dir.length() || directing == (clSwitching == "on")) clSwitching = "";
    lastHeaderMs = 0;
    clRedraw = checklistMode;
  }
  bool wantTabs = haveChecklist && !printMode && !devMode && !enrolNow.active;
  if (wantTabs != (tabsH > 0)) {
    setTabs(wantTabs);
    if (checklistMode) drawChecklist();
    else if (printMode) drawPrintScreen();
    else if (devMode) drawDevScreen();
    else if (rosterMode) drawRoster();
    else if (enrolNow.active) enrolDrawn = false;
    else if (haveContent) rebuildContent(now);
    clRedraw = false;
  }

  if (enrolNow.active && !devMode && !enrolDrawn) { drawEnrol(enrolNow); enrolDrawn = true; }

  if (!haveContent && plan.items.empty() && !enrolNow.active) {
    if (ms - lastHeaderMs > 1000) { lastHeaderMs = ms; if (st.length()) message("Waiting for server", st); }
    delay(30);
    return;
  }

  // While the print or roster screen is up, list changes wait until it closes (each redraws on closing).
  static bool rebuildLater = false;
  static bool identifying = false;
  if (identifyWanted) {
    identifyWanted = false;
    if (!printMode && !rosterMode && !checklistMode && !devMode && !enrolNow.active) {
      identifying = true;
      savedScroll = scrollY;
      scrollY = 0;
      velocity = 0;
      drawIdentify();
    }
  }
  bool overlay = printMode || rosterMode || checklistMode || devMode || enrolNow.active || identifying;
  if (overlay && rebuild) { rebuildLater = true; rebuild = false; }
  if (!overlay && (rebuild || rebuildLater || !haveContent)) {
    rebuildContent(now);
    haveContent = true;
    rebuildLater = false;
    lastHeaderMs = 0;
  }

  static bool headerRoster = false, headerChecklist = false;  // the people icon and badge are lit while theirs is up
  if (ms - lastHeaderMs > 1000 || headerRoster != rosterMode || headerChecklist != checklistMode) {
    lastHeaderMs = ms;
    headerRoster = rosterMode;
    headerChecklist = checklistMode;
    if (tabsH) drawTabs(now);
    drawHeader(now, st);
  }

  if (otaMessage) {
    otaMessage = false;
    message("Updating firmware", "Installing " + otaTag + ", restarting shortly");
  }

  if (resyncWanted) {
    resyncWanted = false;
    initPanel();
    Serial.println("panel recreated (resync)");
  }

  int tx, ty;
  bool tap = pollTap(tx, ty), tapped = tap;  // tapped: even one the tabs take, for the idle timers
  // Holding the clock for 3 s opens the developer menu.
  static uint32_t holdStart = 0;
  static bool holdFired = false;
  int clockY = H - 1 - touchX - tabsH;
  bool onClock = touchDown && touchPortraitX(touchY) >= W - 130 && clockY >= 0 && clockY < 60;
  if (!onClock) { holdStart = 0; holdFired = false; }
  else if (!holdStart) holdStart = ms | 1;
  else if (!holdFired && ms - holdStart > 3000 && !devMode && !printMode && !rosterMode && !checklistMode) { holdFired = true; openDev(); }

  // The tabs: Schedule closes the checklist (or the roster over it); Checklist opens it, or goes back to its cards.
  if (tap && tabsH && ty < tabsH) {
    tap = false;
    if (tx < W / 2) {
      if (checklistMode) { closeChecklist(now); rebuildLater = false; }
    } else if (!identifying) {
      if (rosterMode) { rosterMode = false; roster.clear(); scrollY = savedScroll; }
      if (!checklistMode) openChecklist();
      else if (clDetail.length()) { clDetail = ""; scrollY = savedClScroll; drawChecklist(); }
    }
  }

  if (devMode) {
    bool close = tap && ty >= topH() && devTap(tx, ty - topH());
    if (!close) devPoll();
    if (close || millis() - devIdleMs > 120000) {
      closeDev(now);
      rebuildLater = false;
      enrolDrawn = false;  // closing redraws the run sheet; the enrolment page goes back over it
    }
  } else if (printMode) {
    if (printDone) {
      printDone = false;
      xSemaphoreTake(lock, portMAX_DELAY);
      printMsg = printResult;
      printMsgColor = printResultOk ? C_ACCENT : C_ERR;
      if (printResultOk) printCloseAt = millis() + 3000;
      xSemaphoreGive(lock);
      drawPrintScreen();
    }
    bool close = tap && ty >= topH() && printTap(tx, ty - topH());
    if (close || millis() - printIdleMs > 60000 || (printCloseAt && millis() > printCloseAt)) {
      closePrint(now);
      rebuildLater = false;
    }
  } else if (rosterMode) {
    // Taps in content coordinates (the roster scrolls); a sideways swipe pages.
    int cy = ty - topH() + (int)scrollY, hy = ty - tabsH;
    int swiped = updateScroll(dt);  // every pass, so it sees each touch end
    if (touchDown || tapped) rosterIdleMs = ms;
    bool close = tap && ((hy >= 0 && hy < HEADER_H && tx >= W - 134 && tx < W - 74) || (ty >= topH() && rosterClose.hit(tx, cy)));
    if (close || ms - rosterIdleMs > ROSTER_IDLE_MS) {
      closeRoster(now);
      rebuildLater = false;
    } else if (tap && ty >= topH() && B_PREV.hit(tx, cy)) pageRoster(-1);
    else if (tap && ty >= topH() && B_NEXT.hit(tx, cy)) pageRoster(1);
    else if (swiped >= 0) pageRoster(swipeDx < 0 ? 1 : -1);
  } else if (checklistMode) {
    // Taps in content coordinates (it scrolls). It stays until the Schedule tab is tapped; a change from the server,
    // and each minute (due times), redraw it.
    int cy = ty - topH() + (int)scrollY;
    updateScroll(dt);
    bool close = !haveChecklist || enrolNow.active;
    if (!close && tap && ty >= topH()) checklistTap(tx, cy);
    else if (!close && !touchDown && velocity == 0 && (clRedraw || ms - clDrawnMs > 60000)) drawChecklist();
    clRedraw = false;
    if (close) {
      closeChecklist(now);
      rebuildLater = false;
    }
  } else if (enrolNow.active) {
    // Nothing to tap: approving happens on a phone.
  } else if (identifying) {
    if (tap || (int32_t)(ms - identifyUntil) >= 0) {
      identifying = false;
      scrollY = savedScroll;
      rebuildContent(now);
      rebuildLater = false;
    }
  } else {
    int hy = ty - tabsH;
    if (tap && hy >= 0 && hy < HEADER_H && tx >= W - 74) openPrint();
    else if (tap && hy >= 0 && hy < HEADER_H && tx >= W - 134) openRoster();
    else swipeItem(updateScroll(dt), now);
  }
  if (printMode || rosterMode || checklistMode || devMode || enrolNow.active || identifying) lastTouchMs = ms;  // counts as in use; don't move the list under it
  else updateFollow(ms, dt);
  publishScroll();

  static uint32_t statMs = 0, statFrames = 0;
  if (ms - statMs > 5000) {
    uint32_t calls = dbgCalls;
    Serial.printf("panel %.1f fps  bounce calls %u  avg %u us  max %u us  heap %u largest %u\n",
                  (frameCount - statFrames) * 1000.0f / (ms - statMs), calls,
                  calls ? dbgSumCycles / calls / 240 : 0, dbgMaxCycles / 240,
                  heap_caps_get_free_size(MALLOC_CAP_INTERNAL), heap_caps_get_largest_free_block(MALLOC_CAP_INTERNAL));
    dbgMaxCycles = dbgSumCycles = dbgCalls = 0;
    statFrames = frameCount;
    statMs = ms;
  }

  connWatch();
  delay(5);  // touch reports arrive every ~10 ms
}
