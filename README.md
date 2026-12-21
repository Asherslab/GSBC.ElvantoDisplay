# GSBC Elvanto Display

A portrait run sheet for the next service, on a 7" ESP32-S3 display (Sunton ESP32-8048S070C,
800x480 RGB, GT911 touch). It shows the plan as a touch-scrollable list: item titles, with the
verses note (or the song's arrangement order) under each song.

The on-site server (`server/`) fetches the plan from Elvanto every minute, and every 5 seconds
(`FAST_REFRESH_SECONDS`) from an hour before the service until every item is marked done or two
hours past Elvanto's estimated end (start plus item durations), whichever comes first. It pushes
changes to the displays over server-sent events (`GET /events`), so an edit in Elvanto reaches the
screens within one refresh.

## Which service it shows

The next service with a non-empty plan. A service stays up until **2 hours before the next one**
or **midnight at the end of its own day**, whichever comes first (only start times are reliable,
so item durations are ignored for this).

## Keeping track of where the service is up to

Swipe an item sideways to mark it done: it and everything above it go grey, and the next item is
highlighted as the current one. Swipe a done item to bring it back (with everything below it). With
nothing marked done, nothing is highlighted; Elvanto's item times are not used for this.

Every display shows the same progress. The server holds it (in memory, so a server restart clears
it, as does the run sheet moving on to the next service); a display posts a swipe straight away and
the server pushes it to every display over the events stream, so it shows on the others at once.

## Connection to the server

The server is `production.baptist.com.au`, always over TLS, its certificate checked against ESP-IDF's built-in
root store. On site a display connects to the node's IP (`192.168.3.150`, the `server` in `config.json`) and
names the host for TLS, since nobody here controls the building's DNS; anywhere else that fails and it goes
through the Cloudflare tunnel by name, trying the LAN again every 5 minutes. The developer menu shows which.
A TLS handshake costs the ESP32 1.3 to 1.8 s (elliptic-curve maths in software), so nothing the screen waits on
opens a connection when it can avoid it.

### Approving a screen

Every request carries the screen's token. A screen without one, or whose token was revoked, shows **Approve
this screen** with a QR code and a code (`BCDF-GHJK`): scan it with a phone signed in to the web UI (or type
the code on its Fleet page), pick a name and station, and approve; the screen carries on within seconds. The
token is kept in internal flash only (`/devtoken`), never on the card or in `config.json`, and survives
updates. Until every screen is approved the server also answers token-less screens on the LAN
(`REQUIRE_DEVICE_AUTH` off), never from the internet.

Each display holds one long-lived `GET /events` connection (server-sent events). The server sends
`{"service", "done", "sheet", "fetched"}` on connecting and whenever any of it changes, and a ping
comment every 15 seconds. `sheet` is the run sheet's version: when it differs from the display's
copy, the display fetches `/display`. Nothing heard for 40 seconds counts as a dead connection and
it reconnects (backing off to 30 seconds while the server is unreachable). Without the stream it
falls back to fetching the run sheet every minute.

The link icon right of the WiFi icon shows the stream: green connected, yellow connecting, red not
connected.

When the current item changes, each display scrolls to it (with up to two done items above it),
unless someone has touched that display in the last 8 seconds. A display left alone for 30 seconds
goes back to the current item too.

## Roster

Tap the people icon in the header (left of the printer) to see who is rostered: the service on show
first, then every service with a plan in the next three weeks. Page between them with the arrows or
a sideways swipe; tap the icon or Close to go back (it also closes itself after 2 minutes untouched).
Everyone Elvanto has on the service is listed whatever their reply, grouped by sub-department. The
display fetches it from the server (`GET /roster`) in the background every 10 minutes and opens that copy
at once (fetching first only if it is over an hour old); the server refreshes it with the run sheet every
minute. A position named like a station (Mixer, Presenter PC, Live Stream for the Livestream station, and their
trainees) has a bar down its left edge in that station's glass.

The web UI's **Roster** page plans the desk roster months ahead: see docs/desk.md, "Roster planner".

## Configuration

Released firmware contains no credentials. The device reads `/config.json` from the microSD card,
or from internal flash if there is no card:

```json
{ "wifi_ssid": "...", "wifi_pass": "...", "elvanto_key": "..." }
```

The card's `config.json` always wins. On boot the device copies the config it uses to internal flash
(so it keeps working with the card removed), and gives a card with no `config.json` one. A
`config.json` that can't be read (bad JSON, no `wifi_ssid`) is left untouched and the device falls
back to flash. To change the WiFi, use the developer menu (below), or edit `config.json` on the card and reboot.

To provision a blank device over USB, create `src/secrets.h` (git-ignored) and flash a local build.
It is used only when neither the card nor internal flash has a config; it never overwrites one:

```c
#pragma once
#define WIFI_SSID "..."
#define WIFI_PASS "..."
#define ELVANTO_KEY "..."
```

## Updates

Every push to `main` builds the firmware in GitHub Actions and publishes a release (`VERSION` holds
MAJOR.MINOR; the patch number counts up). **The server decides what each approved screen runs.** It reads
the releases every hour (and at once on the repository's release webhook, `POST /webhooks/github`, when
`GITHUB_WEBHOOK_SECRET` is set), keeps the images a screen may want (the latest stable, the newest beta whose
file matches GitHub's digest, and a held version) and serves them itself at `/firmware/<sha256>.bin`, so a
screen talks to one host only and updates work with the internet down. A screen asks `GET /device/update`
on boot, every 6 hours, and whenever its event stream's `fw` names a version other than its own; it
downloads the image from the server and installs it only if its SHA-256 matches. Nothing is installed during
a service (an hour before the start until it ends) or over a local `999.x` build unless someone asked for it
(the Fleet page's **Update**, or the developer menu). A screen without a token, or a server too old to say,
checks GitHub directly as before. A new version only confirms itself after a successful Elvanto fetch; if it
never gets that far, the next reset rolls back to the previous version.

The update downloads into PSRAM first, then copies to flash in about 5 s with the backlight off
(flash writes upset the panel). Each boot tests the SD card (one 64 KB write, under a second)
before WiFi starts. A card that fails a write three times running, even after being
re-initialised, shows a red SD card icon in the header until the display is unplugged.

**Testing builds without releasing them:** push any other branch and the same workflow publishes a
pre-release, `v<next version>-beta.<run>`. Only displays on the **Beta** channel install it. A screen's
channel is set on the Fleet page (**Edit**), or in the developer menu (hold the clock for 3 s; its code is
the server's `DEV_PIN`): **Stable** (releases from `main`; also leaves a beta build), **Beta** (the newest
build of any kind) or **Off** (never update, for a build flashed over USB). The Fleet page's setting wins
and is sent to the screen; without one, the server uses the screen's own. **Hold every screen on** a
version (the Fleet page) puts the whole fleet on it, whatever their channels. The footer shows the channel
when it isn't Stable.

## Songs

The web UI's **Songs** page lists the songs in the church's ProPresenter (21.4, at `192.168.3.221:49486`), searchable by
name or by any line, each readable by arrangement on a phone. The server copies the chosen libraries every 30 minutes
through ProPresenter's network API, which it only ever reads. See docs/songs.md. To let someone read songs without being an admin, make a role
on the People page (Roles, New role) granting "Read the songs copied from ProPresenter" and give it to them.

## RF spectrum

The web UI's **Spectrum** page shows the RF Explorer's live spectrum (trace, peak hold, waterfall) with each wireless
mic's channel marked and its live level listed, for checking the mics before a service and watching them during one. The
RF Explorer plugs into the Mac mini, where a small bridge (`server/RfBridge`) passes its serial port to the server over
TCP: the server runs in a VM that can't reach USB. See docs/spectrum.md.

## Fleet page

Every approved screen reports its state (`POST /device/state`) 15 s after its event stream connects and
every 5 minutes after: firmware, channel, WiFi and signal, uptime, why it last restarted, SD card and memory.
The server adds LAN or tunnel from how the request arrived. The Fleet page shows it, with tags for a failing
card, a crash, hang or power dip, a weak signal, or memory that ran low.

From the Fleet page: **Identify** (its name full-screen for 30 s), **Restart**, **Update** (now, even during
a service), **WiFi** (move it to another network, with the developer menu's safe switch: kept only once the
server answers through it, else back to the old one; the password is forgotten once the screen answers), and
**Edit** (name, station, update channel). Each goes down the screen's event stream inside the state line
(`"cmds"`), is acknowledged with its outcome (`POST /device/ack`), and is sent again until it is, or expires
after 10 minutes. The page updates itself as reports and acknowledgements come in.

## Claude (MCP)

The server has an MCP endpoint, `https://production.baptist.com.au/mcp`, so Claude Code (or another MCP app) can
see the fleet and act on it as you: list screens, identify, restart, update now, set the update channel, show
firmware and hold the fleet on a version. It also reads and edits checklists and the wiki, and says who is
rostered on a service and on each station (`roster`). It reads the desk roster for a month, planned weeks included
(`desk_roster_month`), records who is away (`record_away`), keeps the planners' rules about people (`roster_rules`, `save_roster_rule`,
`remove_roster_rule`: say "Grace would rather not do nights" and it becomes one), and gives what is still to enter in
Elvanto as steps (`roster_handoff`), for entering it there with Claude in Chrome. Add it once:

```sh
claude mcp add --transport http --scope user desk https://production.baptist.com.au/mcp
```

then run `/mcp` in Claude Code and pick **desk** to sign in: the browser opens Desk's **Connect** page, you sign
in with your passkey and say yes. The app can do what your roles allow, nothing more; the **Apps** link at the top
of Desk lists the apps connected as you and disconnects them (docs/desk.md, "Apps: MCP with OAuth").

## Developer menu

Hold the clock (top right) for 3 s and enter the developer code: the server's `DEV_PIN`. A
screen that can't reach the server, or isn't approved yet and is off site, checks the code against the last one the server accepted on that
screen (a hash in internal flash), so each screen must be unlocked once while online first. Wrong
codes lock out for 10 minutes after 5 tries, on the server and offline alike.

The menu shows the firmware, uptime and why it last restarted (crash, watchdog, brownout...), the
WiFi network, signal, access point, IP and gateway, the MAC, the server link, when the run sheet
last came from the server, storage and memory. It sets the update channel, checks for an update,
restarts, and **changes the WiFi**: it scans, you pick a network and type its password, and the
screen saves it (to the card and internal flash) only once it has joined the network **and**
reached the server through it. Until then nothing is written; after 30 s without both, it goes
back to the network it was on, so a wrong password or a network that can't see the server never
sticks. For a hidden network, tap **Hidden network...** at the bottom of the list and type its
name (exactly), then its password (empty if it's open). Enterprise (username) networks need
`config.json`.

## Building locally

PlatformIO 6.2 on Python 3.10 to 3.14 (the pioarduino platform rejects newer Python):

```sh
uv venv -p 3.14 .venv && uv pip install -p .venv platformio==6.2.0
.venv/bin/pio run -t upload --upload-port /dev/cu.usbserial-10
```

A screen on the stable or beta channel replaces a local build at its next restart. Set the one you're developing
on to **off** (fleet page, or the MCP's `set_update_channel`) first.

## The camera jig

A Logitech C922 hangs over a dev board in a printed jig (`mount/jig.scad`), so a computer (Claude, in practice) can
see the screen and touch it while working on the UI. `tools/screen` does both:

```sh
tools/screen flash                  # build, upload, wait for it to start
tools/screen snap --grid 40         # .screen/latest.png: the screen straightened to 480x800 portrait
tools/screen tap 360 22 --snap      # touch it (the picture's pixels are the screen's), then look
tools/screen drag 240 600 240 200   # swipe
tools/screen log -n 50              # the firmware's serial output
```

The board takes `tap X Y`, `drag X1 Y1 X2 Y2 MS`, `pattern MS` and `train N` (N pretend trainees, to see "How did
they go?" before a service; their answers stay on the screen) and `task 0|1` (a pretend task with sub-tasks) on USB serial (`pollSerial()`), and nothing else reads
serial. Opening the port resets the board, so the tool keeps it open in a background server (`stop` lets
go of it, for a serial monitor) and logs everything to `.screen/serial.log`.

When the camera has been moved, `tools/screen calibrate` finds the screen again: it shows `pattern` (white, with a
black 80 px square in the top-left corner), fits a line to each edge (and the lens's distortion, which is small),
takes the square's corner for which way up it is, then straightens a second picture and measures the square to
check. `tools/screen focus` sweeps the focus (about a minute) if the camera is nearer or further. Both save to
`tools/screen.json`, with the camera's settings: manual focus and exposure (its autofocus can't lock at 12 cm, and
auto exposure blooms white text), and white balance at 6500 K, so colours come out as the panel shows them. The
camera forgets them when unplugged, so every command sets them again. Nothing else may have the camera open.

It needs ffmpeg, the repo's `.venv` (for pyserial), and [uvc-util](https://github.com/jtfrey/uvc-util), which it
builds from a pinned commit into `tools/.bin/` the first time.

## How the display is driven

The panel has no memory of its own, so the ESP32 streams every pixel about 59 times a second.
There is no framebuffer: ESP-IDF's RGB driver runs in bounce-buffer mode, and `onBounce()` fills
each 24-line buffer from 4-bit palette images of the list and header, at the current scroll
offset, through a byte-to-two-pixels lookup table. The scroll offset is latched once per frame, so
there is no tearing. Notes for anyone changing it:

- Each refill (~400 us) must beat 24 lines of scan-out (~760 us); the serial log prints both
  every 5 s.
- The vertical back porch must outlast the two-buffer prefill at each frame start, or the image
  shifts sideways and wraps.
- Flash writes (and WiFi start-up) stall PSRAM and can knock the stream out of step for good, so
  the panel driver is recreated after them. The saved schedule goes to the SD card for this
  reason; WiFi is set not to persist its settings.
- Touch is polled on core 0 so its I2C interrupts never delay the refill on core 1.
- An interrupt during an SD card transfer can break it (the card's status reply comes back as
  `0x33`, then the card answers nothing until re-initialised). The refill interrupt makes this
  frequent on core 1 and busy WiFi makes it happen on core 0 too, so all card access runs in a
  storage task on core 0, and every write is read back and retried after re-initialising the card.
  This happens with any card; one failure doesn't mean a bad card.
- Below about 55 Hz the panel visibly flickers.
