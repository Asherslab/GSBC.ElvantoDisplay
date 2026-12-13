# Songs: the song library, copied from ProPresenter

The web UI's **Songs** page (`/songs`) lists the songs in the church's ProPresenter so song leaders can find one on their
phone by its name or by any line they remember, and read it in the order it's sung. It's the same idea as GSBC.ImpactKids'
song library (its `docs/work/2026-10-songs-library.md`), built for the main ProPresenter and without an agent: this server
sits on the same LAN as ProPresenter and reads its network API itself.

Code: `server/Server/Songs/` (the copy, search and API), `server/Web/Pages/Songs.razor` (the list and, at `/songs/{id}`, a song: side by side from 1100px wide, one or the other below), `SongDetail.razor` (a song's words), `SongLibraries.razor`.

## ProPresenter is only read

ProPresenter is the machine putting words on screen during a service. The server calls four read routes and nothing else:
`/version`, `/v1/libraries`, `/v1/library/{uuid}` and `/v1/presentation/{uuid}` (`Songs/ProPresenter.cs`). ProPresenter's
API also acts on plain GETs (`…/trigger`, `…/focus`, `/v1/clear/…`, timers), so **don't add a call that changes ProPresenter
without the owner asking for it**. Reading is fine at any time, during a service included (the owner, 2026-12-13).

## Where it is, and which libraries

**Song libraries** (`/songs/libraries`, needs `songs.manage`) holds the address and port (default `192.168.3.221:49486`,
ProPresenter's Preferences, Network) and which libraries are copied. **Nothing is copied until a library is chosen**:
scripture readings, sermon notes and media are libraries too. On 2026-12-13 the songs were in Congregational (406),
Vocal Group (166), Choir (58), Multi-Use Songs (27) and Carols (14): 671 songs. Reading people's songs needs `songs.read`.
Admin holds both; give `songs.read` to a role for song leaders.

## The copy

Every 30 minutes, when the address or the libraries change, and on **Copy now**, the server reads every presentation in the
chosen libraries, one at a time (`Songs/SongCopy.cs`). ProPresenter's API doesn't say when a presentation changed, so a
copy reads them all: 671 songs took 41 seconds on 2026-12-13. Only rows whose name, library or words changed are written;
a second copy straight after reported "no changes".

Rules that keep a bad read from emptying the library:

| Case | What happens |
|---|---|
| Any call fails (ProPresenter closed halfway, a timeout) | **Nothing is saved**, and the page says how far it got. A song not read would otherwise be taken as deleted. |
| A song is gone from a chosen library | Marked removed (`Song.RemovedAt`), not deleted. A saved link still opens it, with a note. |
| A library is unticked | Its songs are marked removed. Ticking it again brings back the same rows and ids. |
| A copy would remove more than half the songs in libraries still chosen (and more than 10), including when ProPresenter stops listing a chosen library | **Not saved.** The page shows how many, names any library ProPresenter no longer lists, and offers **Copy and remove them**. |

That last rule is the safety net for a ProPresenter showing a different set of songs: a fresh install, or the cloud
version with another workspace open (below).

A song's row keys on its library's **name** and its presentation uuid together: a `.pro` file copied in Finder keeps its
uuid. Libraries are chosen and matched by name too, because ProPresenter 21 makes up new library uuids every time it starts
(seen 13 December 2026: a restart gave every library a new uuid, and the copy then took every song as gone). Presentation
uuids live in the `.pro` files and last. Renaming a library in ProPresenter means ticking it again under its new name.

## What ProPresenter 21.4 sends

Checked against the real library on 2026-12-13:

- Each group has its own uuid, and a song can have several groups of one name ("Chorus" with different words). Arrangements
  list group uuids in singing order, repeats included. There's no made-up "Master" arrangement (ProPresenter 22 adds one,
  carrying the presentation's own uuid; it's dropped).
- `current_arrangement` is a real arrangement's uuid. A song opens on it, else on one called "Default", else the first;
  **Every part once** is the groups in ProPresenter's order.
- A library item's name can carry an arrangement (`10,000 Reasons - [ Default ]`), so the name comes from the presentation.
- Group colours come as 0 to 1 channels and are shown as a small square beside each part's name. Disabled and blank slides
  are left out.
- Song names keep ProPresenter's spelling, hymnbook numbers included ("A Mighty Fortress Is Our God-036").

## Search

The server keeps the live songs in memory (`Songs/SongLibrary.cs`) and sends the phone only the matches, since the words of
every song are megabytes. Every searched word must start a word in the name or somewhere in the words ("fount" finds
fountain, not mountain), with apostrophes ignored ("hes" finds He's) and a comma between digits ignored ("10000" finds
10,000 Reasons). Names starting with the search come first, then other name matches, then songs with the words in them,
each A to Z. The preview line is the one holding the most searched words, with them in bold. `SongSearch` (in Contracts)
is shared so the server and the page agree on what matched.

The search and library filter stay in the address, so the back button from a song returns to them.

## Before moving to ProPresenter 22 (cloud workspaces)

The same four routes work (GSBC.ImpactKids reads them on ProPresenter 22), but **the API only sees the workspace that's
open**, and this server can't tell which one that is: ImpactKids reads it from ProPresenter's `registry-v1.sqlite3`, which
only works on the same Mac. Library uuids are derived from their names there, so another workspace's "Congregational" looks
like the same library. The removal limit above stops a wrong workspace from emptying the song library, but its songs could
still be added. Decide before upgrading: a check that the expected songs are there, or a small agent on the ProPresenter Mac
that reports the open workspace.

## Not built yet

- **Last sung and how often**, from Elvanto's service plans, matching song items to library songs by name (decided
  2026-12-13: later, once matching is checked against real plans).
- MCP tools for songs.
