# Product

<!-- impeccable:product-schema 1 -->

## Platform

web

## Users

- **Admins** (the owner and one or two tech leads). Midweek on a laptop: editing checklist templates and
  per-service extras, managing the fleet of screens, people and roles. Sometimes on the Presenter PC at the
  desk. On a phone at the desk on a Sunday: approving a new screen by scanning its QR code, a quick fix
  before the service.
- **Director** during a service: the live overview of every station's checklist, open in a browser on a
  laptop or tablet at the desk, alongside the 7" Director screen.
- **Volunteers** on their own phones: opening a guide from a QR code on a station screen, with no account
  (a signed link). Not necessarily technical.
- **Stations** (Presenter PC, Mixer, Livestream): a station PC's browser signed in as the station, for guides
  and ticking tasks.

## Product Purpose

The sound desk's tool at Good Shepherd Baptist Church. It already puts the Elvanto run sheet, roster and
printing on a 7" screen at every station; this web UI adds what the screens can't do themselves: per-station
preflight and pack-down checklists configured by service type, a Director view of every station's progress,
remote management of the screens, and (later) a help wiki. Success: every service's setup and pack-down
happens without anyone having to remember it, and the Director can see at a glance what's done.

## Positioning

Built around this church's own desk and its Elvanto data: checklists follow Elvanto's services and service
types, and the same state shows on the desk's dedicated screens, in the browser and on phones at once.

## Operating Context

- The sound desk, in normal room light during services. Four stations: Presenter PC (ProPresenter), Mixer
  (Behringer Wing), Livestream (Wirecast), Director. Two more screens serve other ministries (schedule only).
- Services: Sunday and Wednesday (distinct Elvanto service types; Wednesday is lighter and different), plus
  occasional specials (Carols) with extra tasks. Checklists belong to each service.
- The 7" screens (ESP32, ASCII fonts, portrait 480x800) carry titles and short hints; anything longer
  (guides with screenshots) lives on the web and reaches the desk by QR code.
- Hosted on-site (k3s on the church's Mac mini), public at production.baptist.com.au through a Cloudflare
  Tunnel.

## Capabilities and Constraints

- Phase 1: the app shell, passkey sign-in, invites, screen enrolment approval (device flow, approved from a
  phone). Then fleet management, checklists and templates, the Director live overview, the wiki.
- Passkeys only for people; no passwords. Stations and screens are approved by a signed-in person.
- Live data arrives over server-sent events; the app must show when it is not live.
- Full design and decisions: docs/desk.md.

## Brand Commitments

- Its own tool identity: the GSBC church brand (logo, palette, Montserrat) is deliberately **not** binding here.
- **Dark screens.** The owner prefers dark mode (stated 2026-12-07), even though the desk is in normal room light.
- Rejected directions, for future rounds: a transit line-map overview ("too radical"), a departure-board look ("too
  heavy on the train motif", though its dense glanceable board was liked), and a paper prompt-book look ("not my style").

## Evidence on Hand

No screenshots, logos or other assets for this tool yet. The 7" screens' look (dark UI, amber current-item
accent) exists in firmware (src/main.cpp) but is not a commitment for the web.

## Product Principles

- Never in the way of a service: anything used at the desk on a Sunday is fast, obvious and forgiving.
- Glanceable state first: what's done, what's not, what's late, readable from a step away.
- One truth everywhere: the screens, the browser and phones show the same state at once.
- Built for a few admins and many occasional volunteers: admin depth where it's needed, no jargon where
  volunteers land.

## Accessibility & Inclusion

Volunteers of all ages and technical comfort open guides on their own phones: readable sizes, plain words,
large touch targets on anything used at the desk.
