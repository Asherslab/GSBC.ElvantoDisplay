# Desk: station checklists, web admin and fleet

Design for growing the run sheet displays into the sound desk's tool: per-station preflight checklists, a
Director overview, a web admin, and remote management of the screens. Decided with the owner 2026-12-07.
Nothing here is built yet; the build order is at the end.

## Screens and stations

Every screen keeps the run sheet, roster and printing. What else it shows depends on its **station**,
assigned on the server (never on the card), so screens can be swapped or reassigned from the web UI.

| Kind | Stations | Shows |
|---|---|---|
| Checklist | Presenter PC, Mixer, Livestream | its own tasks |
| Overview | Director | its own tasks, every station's progress, tasks to check |
| Schedule only | the two other ministries' screens | run sheet, roster, printing (as today) |

Stations are data, not code: another ministry can become a checklist station later.

A station change, or a rename, on the Fleet page reaches the screen at once over its event stream (`me` and `cl`): no
restart.

### Directing from a station's screen

Someone who mixes and directs needn't juggle two screens (asked for 2026-12-19). A station's screen shows the
Director's overview for the service on show, its own station's tasks a card in it, when:

- **the roster says so:** whoever is rostered on its station is on Director too, for that service; or
- **someone chose it on the screen:** "Direct this service" at the top of its checklist (`POST /device/director`),
  offered only when the person rostered on that station holds `screens.direct` (Admin holds every permission), matched
  by their display name to the roster's. Nobody else is asked (decided 2026-12-19).

While directing, the bar says why and offers "Back to Mixer" to anyone, which wins over the roster. A choice is for that service
only: the next one goes by its roster again. The server decides (Checklists/ScreenChecklists.cs, `RoleAsync`), so
ticks and checks from a directing screen count as the Director's. The Director's own screen has no switch.

### What the screen shows when

A screen with a station has two tabs, Schedule and Checklist, and stays on whichever is showing until someone taps
the other (decided 2026-12-09: it used to switch by itself, 90 minutes before the start and after the service, which
got in the way of setting up). On the schedule, the list still goes back to the current item after 30 s untouched.
The Checklist tab shows the pre-service tasks before the service and the after-service ones once the last item is
swiped done.

A header button with a "3 left" badge opens the checklist at any time; amber when a task is near its due
time, red when overdue.

### A task on screen

- **Title** in the row, about 40 characters, ASCII only (the screen's fonts). Tap the box to tick, with undo.
- **Hint:** tap the text for a detail sheet (any task has one; an arrow means a hint or guide): a few plain
  lines or numbered steps, with who did it and when.
- **Guide:** the detail sheet shows a QR code to a wiki page, opened on a phone or the station PC.

Tasks are independent, so they are ticked with a tap, not the run sheet's swipe (which means "done through
here").

### Director overview

Stacked, top to bottom: **To check**, then one card per station (name, progress bar, outstanding tasks only,
overdue in red; tap its name for the full list), then the Director's **own tasks**. The Director can tick any
station's task; it is recorded as ticked by the Director.

## Checklists

- **Per service**, not per day: two services on one day each get the full setup and pack-down.
- **Templates per Elvanto service type** (Sunday, Wednesday), chosen automatically. The server reads the
  service type from Elvanto (not fetched today).
- **Task fields:** station, phase (before / after), order, title, hint, optional wiki page, optional due time
  relative to the start ("by T-30"), and **Needs Director check**.
- **Changes for one service** (keyed by Elvanto's service id): extra tasks (Carols), or template tasks
  turned off. Set from a list of upcoming services in the web UI, with a preview per station.
- **Resolved live**, template plus that service's changes, so editing a template on Sunday morning just works.
- **Copying a task** (decided 2026-12-09): a template's task, with its sub-tasks, can be copied to other service types'
  templates ("Copy to…", or `copy_checklist_task`). Each copy goes to the end of that template at the same station and phase,
  and is a task of its own afterwards (no link back, so changing one doesn't change the others).
- **Sub-tasks** (decided 2026-12-09): a task can have sub-tasks, one level deep ("Set up sermon slides": check the
  graphic, print the notes, enter the verses). Each is a task of its own (title, hint, guide, due time, Director's
  check), always at its task's station and before or after with it, and ticked on its own: on the screen, on Live, or
  by the Director. Ticking the last open one ticks the task, and the task can't be ticked any other way (its box waits
  until they're all done: the web and the screens' firmware show it so, and the server refuses it); unticking or
  reopening one reopens it. Turning the task off for a service turns its sub-tasks off; removing it removes them. The
  screens get them inside their task ("sub"), so firmware from before them shows the task as it was.
- **Ticks** are stored by service and task, with who (station, Director, or person), when, and a copy of the
  task's title, so history survives template edits.

### Director check

A flagged task goes **Open → Done → Checked**. The station never sees the third state and nothing is blocked:
once the station ticks it, it appears under **To check** on the Director's overview.

- The Director **checks** it, or **reopens** it (un-ticks it on the station: the one time the station hears
  about it).
- If the station un-ticks a checked task, the check is cleared.
- If the Director ticks a flagged task themselves it is done and checked, recorded as one pair of eyes.

### Offline

The screen saves its checklist to the card and queues ticks, as it does the run sheet and swipes. Losing the
server mid-service never blocks a tick.

## Web UI

**Blazor WASM** with MudBlazor, hosted by the server (one origin). No Blazor Server. Designed with the
impeccable skill from the first screen.

- **Sign-in is a cookie** on that one origin (no tokens in the browser): HttpOnly, SameSite=Strict. Every write must carry this site's `Origin`; a write that carries the session cookie but no `Origin` is refused (screens post without the cookie).
- **Live data over server-sent events**, the same stream model the screens use, so there is one realtime
  path. The browser reads it with streaming `fetch` (`SetBrowserResponseStreamingEnabled`). gRPC-Web would
  suit the browser but the ESP32 can't speak it; one protocol for both is less to build and secure.
- **Areas:** live overview (the Director view, in the browser), the roster and its planner, templates, upcoming
  services and their extras, history, wiki, fleet, people and roles.
- **Songs:** the song library copied from ProPresenter's network API (read only), for song leaders on their
  phones: see [songs.md](songs.md).
- **Roles** are made on the People page by anyone with `people.manage`: a name and the permissions it grants,
  ticked from the list in `Permissions.All`. Admin is built in and always holds every permission. Changing a
  role's permissions renews its holders' security stamps, so their sessions pick it up within a minute; a role is
  removed only once nobody holds it and no unused invitation gives it. Since a people manager can make any role
  and give it to anyone, themselves included, `people.manage` is as good as Admin: grant it like Admin.
- **View as** (admins only, from a role on the People page) shows the desk as someone holding only that role. A
  browser-session cookie (`desk.view-as`, the role id) narrows each request's permissions on the server
  (`ViewAs`, a claims transformation), so pages and APIs answer exactly as they would for that role. It is honoured
  only for a cookie-signed-in person whose own claims carry `desk:admin`, so a hand-made cookie gains nothing. An
  amber line on every page says so and has Stop; signing out or closing the browser ends it too. The admin is
  still themselves: anything done meanwhile is done as them, within the role's permissions.

## Roster planner

The Roster page (`/rosters`; `/roster` is the screens' JSON) shows the desk roster a month at a time, and plans the
months Elvanto doesn't have yet. Decided 2026-12-09:

- **Elvanto stays the roster of record.** Its API reads rosters (`services/getAll` with volunteers, `people/getAll`
  with departments) but can't assign anyone to a service position, and doesn't share unavailable dates. So the plan is
  ours, and a person enters it in Elvanto: "To enter in Elvanto" lists every planned name on a service Elvanto has but
  without them on it, and each line goes once Elvanto has it. People still get Elvanto's emails and reminders.
- **Handing it to Elvanto:** "Copy for Elvanto" (and the MCP's `roster_handoff`) gives the lines as steps for
  whoever enters them, a person or Claude in Chrome: each service with its date and Elvanto id, each person by
  Elvanto's department > team > position. It reads Elvanto first, and leaves out, with why, anyone now away or on
  hold and any position where Elvanto has someone else (Elvanto's stands). It lists the planned services Elvanto
  doesn't have yet, and says not to create them unless asked. The steps say to change nothing else and to stop and ask
  when Elvanto offers something unexpected. Checking is Refresh (or `roster_handoff` with fresh): entered lines go.
- **The desk's department** is the Elvanto department with the most positions named like the stations (Production
  Ministry). Everyone in it in Elvanto, with a position or not, is the team. Each service's team is the sub-department
  rostered on it (Sunday AM, Sunday PM), else the one its type usually has.
- **Who does what is kept here** (decided 2026-12-09), not in Elvanto: each person's positions by name, whatever the
  team ("Director", "Mixer"), set on the "Who does what" page (/rosters/who; each position a column, people dragged onto it
  from the department below, or tapped and added) or with the MCP's `set_roster_positions`. Trainee positions ("Mixer -
  Trainee") are never someone's positions: training has its own page. Until a planner sets
  them, they are the names of the person's positions in Elvanto. Elvanto's AM and PM teams were a way round its own
  auto-rosterer; rules (not a team, prefers a team) do that here. Where Elvanto lacks someone in the position they're
  planned for, the hand-off says so: Elvanto may not offer them until they're added to it there.
- **Weeks Elvanto doesn't have yet** are expected from each weekly type's usual day and time (a service on the same
  weekday in half the weeks of the last six months), a year past Elvanto's last desk service. A week with no service
  is marked so. Only past every desk service Elvanto has: a missing week before then means no service (Carols Night
  instead of the Sunday night).
- **Auto-fill** fills the core positions (filled at half or more of the team's services in the last six months: not
  trainees, nor a team no one has been rostered on lately, such as Wednesdays since April) that have no one in Elvanto
  and no choice made by a person, a month or three at a time. It solves each month as a whole: a first fill, hardest
  position first, then a search that moves one person, or swaps two, wherever that lowers the month's total cost, until
  nothing does. "Redo the auto-fill" chooses again only for what auto-fill chose; filling again also replaces its own
  picks that a new away date or "Always" rule now breaks. Elvanto's own auto-roster has none of this.
- **What it weighs** (`Rosters/RosterWeights.cs`): turns in the eight weeks either side, a turn within three weeks,
  turns already that month, the day's other service, positions and teams someone seldom does (from Elvanto's history),
  and the rules below. It learns from Elvanto's history whether the team does every service of a day: the desk does
  (two in three of a Sunday night's people did that morning too), so a Sunday is one turn, and being on the morning
  makes someone likelier for the night, on the same position where they can. That pull is kept moderate, so people
  who only do nights still get turns (on the real roster, about four in five do both, near the history's).
- **Rules** are a planner's, about one person, each "Always" (never broken: auto-fill keeps to it, and a name that
  breaks it is flagged and held back from the hand-off) or weighed: not or prefers a position or a team, not the same
  day as someone or serves with someone (a family, a lift), not a week of the month, about this many a month, at least
  this many weeks apart. Set on the person's row, by telling Claude (MCP `save_roster_rule`), or by answering why.
- **Regulars** (2026-12-09): "a position whenever they can" (Director, for the planner) and "on every time they can"
  (someone often away who'd rather be on whenever they're here). Auto-fill seats a regular on their position first and
  counts each service (or Sunday) they're free for and not given as a cost: heavy when Always, light when weighed. Free
  means not away, on hold, at their monthly most or against a hard rule. Someone on every time they can isn't spread
  out: turns nearby and that month don't count against them. A planner's own pick always stands over a regular.
- **Why, on every swap** (decided 2026-12-09): replacing an auto-fill pick asks why. "Away that day" records it; "doesn't
  do the position", "would rather not do the team", "likes the position", "shouldn't be on with" and "serves with"
  become rules; "spread the turns out" and "a better fit" are lessons; "just this once" is kept but teaches nothing.
  A lesson keeps what was weighed for both people, and the weights are learned by replaying the lessons from their
  defaults: each takes a small step (at most 15% of a weight) toward the chosen person costing less, so one answer
  nudges and the same answer often moves it a long way; a weight never changes sign nor passes three times its
  default. "How it learns" shows each weight, where it started and the lessons, any of which can be forgotten. Not a
  trained model: the desk has about ten services a month and fifteen people, too little for one, and this way every
  choice can say why.
- **Added services** (decided 2026-12-09; /rosters/services): the roster has every Elvanto service with the desk's
  positions. A planner can add one of Elvanto's service types (every service of it Elvanto has, as it shows: Wednesday
  nights, once they start) or one service (once), each on a team's positions. A team only from being added doesn't
  count toward that team's core positions. The hand-off says when Elvanto's service has no desk positions yet, to add
  them there first. Services Elvanto doesn't have can't be added: add them in Elvanto.
- **Training** (decided 2026-12-09; /rosters/training; MCP `roster_training`, `set_training`,
  `record_training_check_in`): kept here per person and station, in stages. *Watching*, then *running it* while someone
  trained oversees, both on Elvanto's "- Trainee" seat beside whoever is on the station; then *on their own*, on the
  position itself, only with a director on (no stricter: a director is enough); then *trained*, which makes the
  position theirs. A planner moves people on. Auto-fill gives a trainee their turns a month (2 unless set; 1 to 8) on
  the trainee seat, spread out, beside someone trained and at services not marked advanced. Check-ins (more time,
  getting there, ready) come from the station's screen and the Director's (from the service's start, on the
  Checklist tab), from the web, or from Claude, each as mentor,
  director or planner. Two "ready" since the last move, or a director's latest "ready", marks someone ready to move
  on; a "more time" after them doesn't. People Elvanto has had on a trainee seat who aren't tracked are suggested.
- **Advanced** (decided 2026-12-09): a planner marks people advanced on a position (Who does what, "Adv") and marks a
  service advanced (a high-stress one: the row's "Advanced?"). Auto-fill then weighs anyone not advanced on their
  position there heavily (`notAdvanced`), keeps trainees off it entirely, and the Roster page flags (amber, not held
  back) anyone it couldn't do better than. Never shown to the team.
- **Choosing by hand:** a planner taps a cell for the people who do that position, best first, each
  with why (on that day's other service, a week after their last, 2 other days this month) or why not (away, on hold,
  already on that service, at their most). Others in the department are listed apart. "Nobody" leaves a cell empty on
  purpose. Elvanto's own names can't be changed here.
- **Away dates and limits** are kept here, by Elvanto person id (MCP: `record_away`). A planned or Elvanto name on a
  day its person is away, or that breaks an "Always" rule, is flagged.
- Reading needs a signed-in person; planning needs `roster.plan` (Admin has it). Elvanto is read once every 10
  minutes for the page, or on Refresh.

## Identity: hybrid

Local accounts are the **source of authorization**. ChurchApp is one way to *sign in* to a local account,
added once it is in production (UAT until about February 2027). If ChurchApp is down, only its sign-ins stop.

| Principal | Signs in with | Notes |
|---|---|---|
| Person | Passkey on this site; later also "Sign in with ChurchApp" | Admin's passkey always works without ChurchApp |
| Station (browser) | Device flow: the station PC's browser shows a code, a person approves it | For opening guides and ticking from the station PC; no passkey, no ChurchApp |
| Screen | Device flow (below) | Long-lived token |

- **Passkeys:** ASP.NET Core Identity's built-in support, relying party **`production.baptist.com.au`**.
  Deliberately not `baptist.com.au` (ChurchApp's), so nobody ends up with two passkeys for one name.
- **First admin:** a one-time setup code from the server log or an environment variable. After that, invite
  links. At least two admins, and an environment-variable fallback that issues an invite, since a lost
  phone is otherwise a lockout.
- **ChurchApp sign-in** (later) is an external login on a local account (`AspNetUserLogins`), linked only by
  accepting an invite while signed in to ChurchApp, never matched by email. ChurchApp has to become an
  OpenID Connect provider for this; that work is in GSBC.ChurchApp.
- **Permissions** take ChurchApp's shape so a later move is cheap: permissions defined in code
  (`desk.tasks.edit`, `desk.fleet.manage`, `wiki.read`), roles made of them, grants that can be scoped (a wiki
  space).

### Screens: device flow

The RFC 8628 shape, without an OAuth server:

1. A new screen asks the server for a code and shows it as a QR code and text.
2. A signed-in person scans it, sees the screen's MAC and the code, picks a station and a name, and approves.
3. The screen polls until it gets its token.

A screen enrols whenever the server answers it 401 (no token, or a revoked one): it forgets any token it had
and shows the QR code until approved. Wrong print or developer codes are 403, never 401.

The token is random, stored hashed on the server, never expires (it must never run out during a service) and
is revoked per screen from the fleet page. It is kept in **internal flash only**, in its own LittleFS file,
not in `config.json`, which is mirrored to the removable card. A copied token would work from the internet
now the API is public. It is written once, at enrolment, while the screen shows the QR code, and read at
boot. A screen that loses it shows the QR code again; approving it keeps its fleet record.

`PRINT_PIN` stays: an approved screen still sits on an open desk.

### Apps: MCP with OAuth

An app such as Claude Code can act as a person through `/mcp` (streamable HTTP, stateless; built 2026-12-07,
`server/Server/Mcp/`). The server is its own OAuth 2.1 authorization server, as the MCP authorization spec lays
out, so the app needs only the address: a 401 points it at `/.well-known/oauth-protected-resource`, it
registers itself (dynamic client registration: public clients, PKCE S256, redirects https or http on
localhost), and the browser lands on the web UI's **/connect** page, where the person signs in with their
passkey and says yes. The app gets an access token (an hour, prefixed `mcp_`) and a refresh token (renewed
at each use, 30 days unused); only hashes are stored. It acts as that person: each tool checks their
permissions at the call, and the tokens open `/mcp` only, never the web UI's API. **/connect** also lists the
apps connected as you and disconnects them; removing the person ends them too.

Tools, all needing `fleet.manage`: list screens, identify, restart, update now, set the channel, show
firmware, check GitHub now, hold the fleet. Left out on purpose: approving, revoking or removing screens,
and WiFi (the password would pass through the app).

### Wiki and signed links

Guides are wiki pages with permissions. A screen's QR code is a **signed link** to one page: read-only, about
12 hours, no sign-in. Only pages marked "may be opened from the desk" accept one, so a restricted page can't
leak through a QR code. Guides never hold secrets (stream keys, passwords); they say where those are kept.

## Network path

There is no control over on-site DNS, so the screen does split DNS itself:

1. **LAN first:** TLS to `192.168.3.150`, presenting `production.baptist.com.au` (SNI) and checking the
   certificate against that name (`NetworkClientSecure::connect(IPAddress, port, host, …)`).
2. **Else the public name**, through DNS and the Cloudflare Tunnel.
3. Remember which worked; while on the tunnel, retry the LAN every few minutes. The fleet config holds both
   addresses.

- Requests are HTTP/1.0 with `Connection: close` (no chunking to undo), except `/events`: Cloudflare holds
  back a streamed body from an HTTP/1.0 client, so the stream is HTTP/1.1 and the screen undoes the chunking.
- One TLS handshake at a time: each takes ~40 KB of internal RAM at its peak, and ~40 KB is free with the
  event stream open. A handshake costs 1.3 to 1.8 s on the ESP32-S3 (no ECC hardware), so the roster is
  prefetched. If checklists need instant two-way traffic, move the screens' protocol onto one WebSocket in
  place of the event stream: one handshake per boot, no extra RAM.
- Certificates: ESP-IDF's built-in root bundle (`useBuiltinCACertBundle`), which covers Let's Encrypt on the LAN and
  Cloudflare's edge. No more `setInsecure()`.
- Wait for NTP before the first TLS connection (certificate dates); run from the saved run sheet meanwhile.
- gsbc.argo: the LAN ingress gets a `tls:` block and the cert-manager annotation (DNS-01, as `accounting`
  does), and a `TunnelBinding` on `baptist-tunnel-mini`.
- Cloudflare caching: every API response and event stream sends `Cache-Control: no-store`; the WASM app's
  files are fingerprinted (`immutable`), `index.html` never cached. Checked through the public name after
  each deploy.

## Fleet

One row per screen: name, station, MAC, firmware and channel, online or last seen, **path (LAN or tunnel)**,
signal, uptime, last reset reason, SD card health, free memory. The screen sends these (most are already
gathered for the developer menu) when its event stream connects and every few minutes after.

Actions, sent down the event stream and acknowledged by the screen: update now (one or all online), set the
channel, hold the fleet on a version, restart, identify (a full-screen station name), rename or reassign,
revoke, add a WiFi network (through the developer menu's safe switch: saved only once joined *and* the server
is reached).

### Updates

- **The server decides.** It reads GitHub releases and tells each screen the version and SHA-256; the screen
  checks the hash before installing.
- **The server serves the firmware**, at `/firmware/<sha256>.bin` (fingerprinted, `immutable`). The screen
  then talks to one host only: no GitHub API, no CDN redirects, updates work with the internet down, and the
  church's shared address never meets GitHub's anonymous rate limit.
- **A GitHub webhook makes new releases show up at once** (nice to have). The repository's `release` events
  POST to `/webhooks/github` on the public name. The server checks the `X-Hub-Signature-256` HMAC against
  `GITHUB_WEBHOOK_SECRET` (constant-time) and ignores everything else in the payload: the webhook only means
  "check now", and the server then reads the release from the GitHub API as it would anyway. A forged or
  replayed call can at most cause an extra check. `deleted` events (the workflow keeps only five
  pre-releases) drop that version from the list. If the asset isn't attached yet when the event arrives, the
  server retries for a few minutes. Polling stays, hourly, for a missed delivery or a server that was down.
- **No updates during the live window** (an hour before the start until the service ends) unless forced.
  Today a power blip mid-service means an update on boot.

The developer menu stays as the fallback when a screen can't reach the server.

## Storage

Postgres in the `elvanto-display` namespace, as church-app-uat runs its own: a StatefulSet on local-path,
migrations as an Argo sync-hook Job, backed up by Databasus with a read-only role. The deployment stops being
stateless; gsbc.argo's comments and README say otherwise today and change with it.

## Build order

1. **Foundations:** Postgres and EF Core; the WASM web UI shell (impeccable from the start); passkeys,
   invites, permissions; `production.baptist.com.au` on the tunnel and LAN TLS; device enrolment and tokens;
   firmware TLS with LAN-first. Firmware ships *before* the server requires tokens, behind
   `REQUIRE_DEVICE_AUTH`, so no screen is stranded.
2. **Fleet:** inventory, server-driven updates with hash check and live-window hold, remote actions. *Built
   2026-12-07 (README, "Fleet page" and "Updates"). As built: commands ride in /events' state line as
   `cmds` (older firmware ignores the field); the WiFi action moves a screen to one network (the screen
   keeps one), it doesn't add a second; until a screen's channel is set on the Fleet page, the server
   uses the one the screen reports.*
3. **Checklists:** templates by service type, per-service changes, station screens, Director overview and
   checks. *Built 2026-12-07 (server, web, firmware on the branch). As built: the web edits templates and one
   service's extras and skips (Checklists page) and ticks and checks from the Live page; a screen fetches
   GET /device/checklist when /events' `cl` (its version) changes, ticks with POST /device/tick (queued on the
   card while offline, sent with the time it was ticked) and the Director's screen checks with POST
   /device/check. Undo is tapping the box again. Claude (MCP) can read and edit checklists too. Finished
   2026-12-09: a station's card on the overview counts, and collapsed lists what's left of, the part of the
   service it's in (before it until the run sheet's last item is swiped done, then after); tapping its name
   shows the full list with who did each task. Every task opens a detail sheet (station, due time, who did it
   and when, hint, QR code); Done there goes back to the list. The checklist's text stays in PSRAM, so a full
   checklist with long hints costs internal RAM almost nothing (measured: 31 tasks, ~11 KB of hints).
   Then (2026-12-09): who is rostered on each station, from Elvanto: the position named like the station (case,
   spaces and punctuation ignored, so "Live Stream" is the Livestream station), shown beside the station's name on
   the overview's cards, a station screen's header and the Live page, and in the MCP `roster` tool. A pre-service
   task without its own time is due by the start (amber ten minutes out, red once it starts). The run sheet's
   header counts down to the start for the three hours before it.*
4. **Wiki:** pages, permissions, signed links. *Built 2026-12-08 (server and web only). As built: Markdown
   pages by address (/wiki/{slug}), rendered on the server with raw HTML off and script links dropped; every
   save kept as a revision (the editor brings one back), and a save from a stale copy refused rather than
   overwriting. Permissions wiki.read and wiki.edit, no spaces yet. A task's guide is a wiki page or an https
   address; a page's guide reaches the screen as /g/{token}, a 43-character HMAC token (page, expiry) made
   per 6-hour window and lasting 12 to 18 hours, opened only while the page is marked "may be opened from the
   desk". No firmware change: the screen already shows "g" as a QR code. Claude (MCP) can read and write pages.
   Then: pages filed by section (the list groups them; a page shows its section's other pages); a link to another
   page is its address ([Scenes](mixer-scenes)), and from the desk it opens as that page's own signed link if it
   may be opened from the desk; pictures (PNG, JPEG, GIF, WebP, by their bytes; never SVG) are stored in the
   database at /wiki-files/{id}, and a desk page shows only the pictures it uses, through its own link.*
5. **Later:** ChurchApp sign-in; cues tied to run sheet items (for example "start recording" under the
   Sermon item on the Livestream screen).
