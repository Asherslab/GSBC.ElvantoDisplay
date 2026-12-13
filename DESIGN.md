---
name: Desk
description: The GSBC tech desk's web UI. Stained glass at night, lead-black ground, bone type, each station a pane of its own glass.
colors:
  ground: "#101114"
  raised: "#191b21"
  raised-2: "#21242b"
  lead: "#0a0b0d"
  bone: "#ece8df"
  muted: "#a9a59b"
  rule: "#2a2c33"
  rule-strong: "#3a3d46"
  ruby: "#e0453a"
  ruby-text: "#ff8a80"
  amber: "#d99a2b"
  glass-cobalt: "#2f5fd0"
  glass-emerald: "#1f9e6e"
  glass-amethyst: "#8b5cf6"
  glass-clear: "#d9d4c7"
typography:
  code:
    fontFamily: "Hanken Grotesk, system-ui, sans-serif"
    fontSize: "3rem"
    fontWeight: 800
    lineHeight: 1
    letterSpacing: "0.08em"
  headline:
    fontFamily: "Hanken Grotesk, system-ui, sans-serif"
    fontSize: "1.875rem"
    fontWeight: 800
    lineHeight: 1.15
    letterSpacing: "-0.015em"
  countdown:
    fontFamily: "Hanken Grotesk, system-ui, sans-serif"
    fontSize: "1.875rem"
    fontWeight: 300
    letterSpacing: "-0.01em"
  title:
    fontFamily: "Hanken Grotesk, system-ui, sans-serif"
    fontSize: "1.375rem"
    fontWeight: 800
    letterSpacing: "-0.01em"
  row:
    fontFamily: "Hanken Grotesk, system-ui, sans-serif"
    fontSize: "1rem"
    fontWeight: 600
    lineHeight: 1.45
  body:
    fontFamily: "Hanken Grotesk, system-ui, sans-serif"
    fontSize: "0.9375rem"
    fontWeight: 400
    lineHeight: 1.45
    fontFeature: "\"tnum\" 1"
  button:
    fontFamily: "Hanken Grotesk, system-ui, sans-serif"
    fontSize: "0.875rem"
    fontWeight: 700
    lineHeight: 1.2
  small:
    fontFamily: "Hanken Grotesk, system-ui, sans-serif"
    fontSize: "0.8125rem"
    fontWeight: 400
  label:
    fontFamily: "Hanken Grotesk, system-ui, sans-serif"
    fontSize: "0.8125rem"
    fontWeight: 800
    letterSpacing: "0.12em"
  lyric:
    fontFamily: "Hanken Grotesk, system-ui, sans-serif"
    fontSize: "1.1875rem"
    fontWeight: 500
    lineHeight: 1.5
rounded:
  none: "0px"
spacing:
  lead: "6px"
  xs: "8px"
  sm: "16px"
  md: "24px"
  lg: "40px"
  xl: "56px"
  page: "40px"
  page-narrow: "20px"
  nav-height: "52px"
components:
  button-primary:
    backgroundColor: "{colors.bone}"
    textColor: "{colors.ground}"
    typography: "{typography.button}"
    rounded: "{rounded.none}"
    padding: "8px 16px"
    height: "40px"
  button-primary-big:
    backgroundColor: "{colors.bone}"
    textColor: "{colors.ground}"
    rounded: "{rounded.none}"
    padding: "14px 24px"
    height: "56px"
    width: "100%"
  button-secondary:
    backgroundColor: "{colors.raised}"
    textColor: "{colors.bone}"
    typography: "{typography.button}"
    rounded: "{rounded.none}"
    padding: "8px 16px"
    height: "40px"
  button-secondary-hover:
    backgroundColor: "{colors.raised-2}"
  button-quiet:
    textColor: "{colors.muted}"
    typography: "{typography.button}"
    padding: "8px 8px"
    height: "40px"
  button-danger:
    backgroundColor: "{colors.raised}"
    textColor: "{colors.ruby-text}"
    typography: "{typography.button}"
    padding: "8px 16px"
    height: "40px"
  toggle:
    textColor: "{colors.muted}"
    typography: "{typography.small}"
    rounded: "{rounded.none}"
    padding: "4px 10px"
    height: "32px"
  toggle-on:
    textColor: "{colors.bone}"
  input:
    backgroundColor: "{colors.ground}"
    textColor: "{colors.bone}"
    rounded: "{rounded.none}"
    padding: "10px 12px"
    height: "44px"
  nav:
    backgroundColor: "{colors.raised}"
    textColor: "{colors.muted}"
    padding: "0 40px"
    height: "52px"
  row:
    textColor: "{colors.bone}"
    typography: "{typography.row}"
    padding: "8px 0"
    height: "44px"
  row-now:
    backgroundColor: "{colors.raised}"
  window:
    backgroundColor: "{colors.lead}"
    padding: "6px"
  window-pane:
    height: "120px"
  glass-choice-pane:
    textColor: "{colors.bone}"
    padding: "12px"
    height: "96px"
---

# Design System: Desk

## Overview

**Creative North Star: "Stained Glass at Night"**

Desk is a dark tool for a church tech desk: lead-black ground, warm bone type, and four stations that each own a colour of glass. Progress is read as a lit window, not a grid of cards. The ground stays quiet so that the only saturated colour on a screen is either a station's glass or a status that needs someone. Lists sit on 1px lead-line rules with nothing boxed; corners are square everywhere; hierarchy comes from weight and tracked caps on one typeface rather than from size jumps or containers.

Density is moderate and glanceable: a slim raised nav, a header band with the service name heavy and the countdown at right, then a two-column work area of ruled rows. On a phone a page becomes one decision: the mark, a heavy headline, the facts, and one full-width bone slab at the bottom.

The GSBC church brand (logo, palette, Montserrat) is deliberately not binding here; the tool has its own identity. Dark is the owner's stated preference, kept even though the desk sits in normal room light.

**Key Characteristics:**
- Lead-black ground (#101114) with one raised tone for the nav and the current row; no shadows.
- Station glass is data: each station's colour comes from the station, at full strength wherever that station appears.
- 1px lead-line rules separate everything; the 6px thick lead appears only in the window and the station chooser.
- Square corners on every element, MudBlazor included.
- Hanken Grotesk only, ranked by weight (300 to 800) and caps tracking.
- One motion moment: a chosen pane fills with its glass from below.

## Colors

A near-black, slightly cool ground carrying warm bone type, with saturated colour reserved for station glass and for status.

### Primary
- **Bone** (`bone`): all primary text, the primary action slab, the focus ring, the selection highlight, the active nav underline, the "on" live marker and selected-state edges. It is the system's only accent that is not a station or a status.

### Secondary (status)
- **Ruby** (`ruby`): overdue, danger, revoked, invalid fields, the problem marker square and the error bar. On the ground, ruby is drawn as an edge or a 6 to 12% wash; the text over it uses **Ruby Text** (`ruby-text`), the lighter ruby that clears contrast on the dark ground.
- **Amber** (`amber`): due soon, offline, reconnecting. Used as text colour or a small marker, never as a fill behind text.

### Tertiary (station glass, seeded defaults)
- **Cobalt Glass** (`glass-cobalt`): Presenter PC.
- **Emerald Glass** (`glass-emerald`): Mixer.
- **Amethyst Glass** (`glass-amethyst`): Livestream.
- **Clear Glass** (`glass-clear`): Director (the overview station).

These four values are the seeded `Station.Colour` rows and the favicon's four panes. The UI never hard-codes them: pages receive a station's colour from the API and paint it through `--glass` (and `--on-glass` for text on it). A station added or recoloured later changes every surface without a stylesheet edit.

### Neutral
- **Ground** (`ground`): page background and input wells; also the text colour on bone.
- **Raised** (`raised`): nav bar, secondary buttons, the "now" row, notices, skeleton bars.
- **Raised Two** (`raised-2`): secondary button hover.
- **Lead** (`lead`): the thick lead between window panes and chooser panes, the pressed state of secondary buttons, and the dark text on light glass.
- **Muted Bone** (`muted`): secondary text, section headings, labels, unselected nav links, done rows, details.
- **Lead Line** (`rule`): every 1px rule, row divider, input and button edge.
- **Strong Lead Line** (`rule-strong`): the hover edge of secondary buttons, inputs and toggles.

### Named Rules

**The Glass Is Data Rule.** Station colour belongs to the station (`Station.Colour`) and reaches the page only through `--glass` / `--on-glass` set from the API. Nothing but a station is ever painted in glass, and a station's glass is never used for anything but that station.

**The Status Is Not Glass Rule.** Status speaks in ruby (late, danger), amber (soon, offline) and bone (fine, live, next). Never use a station's colour to mean success, info or progress.

**The On-Glass Contrast Rule.** Text on full-strength glass is bone where bone clears 4.5:1 against the glass, otherwise lead. The rule is computed, not chosen by eye: cobalt takes bone; emerald, amethyst and clear take lead.

## Typography

**Display Font:** Hanken Grotesk (self-hosted variable woff2, 100 to 900, with system-ui, sans-serif)
**Body Font:** Hanken Grotesk
**Label/Mono Font:** Hanken Grotesk; numbers use tabular figures everywhere (`font-variant-numeric: tabular-nums` on body).

**Character:** One grotesque on a tight scale. Rank comes from weight (300 light countdown words against an 800 heavy number) and from tracked caps for labels, not from big size steps.

### Hierarchy
- **Code** (800, 3rem, line-height 1, tracking 0.08em): the screen's pairing code on the approve page. One per page.
- **Headline** (800, 1.875rem, line-height 1.15, tracking -0.015em, balanced wrap): the page's h1 in the header band and on standalone pages.
- **Countdown** (300, 1.875rem, tracking -0.01em, with the amount at 800): "Starts in **42 min**". Drops to 1.375rem under 900px.
- **Title** (800, 1.375rem, tracking -0.01em): the Desk wordmark in nav and standalone pages; the fleet line's count.
- **Row** (1rem; time at 700, title at 600, done rows at 500): run-sheet, fleet and people rows; run-sheet section headings at 700 in bone.
- **Body** (400, 0.9375rem, line-height 1.45): running text; ledes cap at 62ch, empty-state text at 56ch.
- **Small** (400, 0.8125rem): row details, field hints, chooser sub-labels, toggles (at 700).
- **Label** (800, 0.8125rem, tracking 0.12em, uppercase, muted): section headings (h2) and field labels. Tags and window labels use the same voice at 0.75rem and 0.6875rem with 0.1em tracking, as do a song's part names.
- **Lyric** (500, 1.1875rem, line-height 1.5, 1.125rem under 900px): a song's words, read on a phone at arm's length. The one reading size above row text; it never carries a heading.
- **Search field on Songs** (1.0625rem): 16px and up, so a phone doesn't zoom into it when tapped.

### Named Rules

**The Weight Not Size Rule.** Separate levels by weight and case before reaching for a larger size. The largest text on a working page is 1.875rem.

**The Labels Name Sections Rule.** Tracked caps are the voice of a real section heading or a field label, each naming the content beneath it. They are not placed above a headline as decoration.

## Layout

- **Shell:** a 52px raised nav bar across the top (wordmark, links, the person and Sign out at right), then a header band (min 84px, 16px block padding, bottom rule) carrying the h1, a muted sub, and at right the countdown and the live marker, divided from it by a 1px rule.
- **Work area:** page padding 28px top, 40px sides, 64px bottom. Two columns: a fluid main column and a 420px aside, 56px apart; the aside stacks its sections 40px apart.
- **Standalone pages** (sign-in, welcome, approve): centred card up to 440px wide in a full-height viewport, 24px between blocks.
- **Rows:** grid rows with a min height of 44px, 8px block padding, 14px column gap, ruled at top with the list closed by a bottom rule. Each list sets its own column template (time / title / state; chip / name / state / actions).
- **Rhythm:** 6px (lead), 8px, 14 to 16px, 24px, 28px, 40px, 56px.
- **Responsive (900px):** page padding drops to 20px; columns collapse to one with 40px between; the person's name hides from the nav; row actions wrap under their row and align left.

## Elevation & Depth

Flat. There are no drop shadows anywhere. Depth is tonal: ground, one raised tone (and a second for hover), and lead for the darkest recess. The only `box-shadow` in the build is a 1px inset lead-line edge on the Schedule-only pane, which is a border drawn inside, not elevation.

### Named Rules

**The Lead-Line Rule.** Separate with a 1px `rule` line, never a box or card. Lists are rows on rules; groups are separated by space and a section heading. A bordered container is reserved for things that must stand apart: an input, a button, a notice, a problem.

**The Thick Lead Rule.** The 6px `lead` gap is the window's material. It appears only between glass panes (the window and the station chooser), never as a general border.

## Shapes

Square corners throughout (`rounded.none`), including MudBlazor's components through the theme's 0px default radius. Markers are small squares too: the 12px station chip, the 8px live marker and the 8px ruby problem marker. A station with no glass (schedule only) is drawn as an empty 1px muted frame. A song's part carries its ProPresenter group colour as a 10px square before its name (`--part`, never `--glass`): data from ProPresenter, like a station's glass, but not glass, and never a border down the lyrics.

## Components

### Buttons
Slabs: square, heavy-labelled, quick to respond.
- **Shape:** square (0px), min height 40px, padding 8px 16px, 700 at 0.875rem.
- **Primary:** a bone slab with ground text. Hover brightens to a warmer white; pressed darkens slightly. On standalone pages it goes big: full width, 56px, 1rem.
- **Secondary:** raised slab with a 1px lead-line edge; hover lifts to raised-2 with the strong edge; pressed sinks to lead.
- **Quiet:** no fill or edge, muted text, 8px side padding; hover turns bone on raised. Used for Edit, Cancel, Keep, Sign out, Turn it away.
- **Danger:** ruby text with a 60% ruby edge; hover adds a 12% ruby wash. Shown only after a quiet first click asks to confirm.
- **Disabled / busy:** 45% opacity; busy adds a 12px bar after the label that breathes in width (900ms), never a spinner.
- **Transitions:** background and border colour, 150ms ease-out.

### Toggles
- **Style:** a small lead-line toggle (min 32px, 4px 10px, 0.8125rem at 700), muted text on transparent.
- **State:** on is a 1px bone edge with bone text and no fill. Hover brings bone text and the strong edge.

### Tags
- **Style:** inline caps tag, 0.75rem at 800, 0.1em tracking, 1px 6px, square, 1px lead-line edge in muted text.
- **Variants:** bone edge with bone text (Online, Next); ruby edge with ruby text (Revoked); amber edge with amber text. Never filled: a filled bone slab means the primary action.

### Rows / Lists
- **Style:** grid rows on 1px rules, 44px minimum.
- **States:** done rows go muted; the current row takes the raised tone; late rows take a 10% ruby wash with the state in bold ruby text; soon states are amber text.
- **Loading:** lead-line skeleton rows (a raised bar across 20 to 60% of a ruled 44px row), never a centred spinner.
- **Empty:** muted text between two rules, with an optional action beneath.

### Inputs / Fields
- **Style:** label in tracked caps above; input on the ground, 1px lead-line edge, square, min 44px, 10px 12px.
- **Hover / Focus:** strong edge on hover; bone edge on focus, plus the 2px bone focus ring for keyboard focus.
- **Error:** the field's edge turns ruby, and a problem block states what to do.

### Problems and Notices
- **Problem:** a 60% ruby edge with an 8% ruby wash, bone text, led by an 8px ruby square. Always says what happened and what to do.
- **Notice:** a raised block with a lead-line edge, for consequences worth reading before acting.

### Navigation
- **Style:** raised 52px bar with a bottom rule. Wordmark at 800, 1.375rem. Links in muted 500, 28px apart (20px narrow), scrolling horizontally on narrow screens.
- **Active:** bone text at 700 with a 2px bone underline flush with the bar's bottom. Hover turns bone.

### Live Marker
An 8px square and a word, after a 1px rule in the header band: bone square when live, amber when reconnecting, muted while connecting.

### Station Chooser (signature)
Each station is a pane of its glass on 6px lead, two across, 96px tall, labelled in tracked caps with a small kind beneath. Unchosen panes show their glass at 30% over the ground (42% on hover). Choosing a pane lights it: its full glass fills from the bottom (clip-path, 420ms, `cubic-bezier(0.16, 1, 0.3, 1)`) and its text switches to the on-glass colour. "Schedule only" is clear glass: a full-width sill under the four panes, on the ground with an inner 1px edge, lit bone when chosen.

### The Window (signature)
The four stations as equal panes on 6px lead, labels in small tracked caps beneath. In phase 1 the panes are unlit, each at 14% of its glass (`--unlit`), with a line saying they fill once checklists exist. In phase 3 each pane is divided into task segments that light at full glass as tasks are done, the station needing attention brightest; that window band then moves into the Live page's first viewport beneath the header band. Only the unlit window is built.

### Songs
- **Song rows:** name at 600 over a muted preview line, the matched words in bone 700; the library at right on wide screens and under the preview on phones. 56px minimum.
- **Filters and arrangements:** toggles at 40px (touch), single choice, the chosen one with the bone edge. The library filter scrolls sideways on phones.
- **List and song side by side** from 1100px: the list in its own scrolling column (about 30rem), the open song highlighted in it, the words beside; from 1500px the parts flow into two columns in sung order. Phones keep one or the other.
- **Lyrics:** a plain column (max 40rem) of parts 32px apart, each a part label with its colour square and its slides 14px apart. Never boxed, barred or shrunk.
- **Copy status:** the day at 800 and time, a 6px bone bar on raised while copying, problems in the ruby block under their own section's buttons. Removing most of a library's songs is a quiet "Copy anyway" before the danger button.

### Motion
One moment only: the chosen pane filling from below. Everything else is a 150 to 200ms colour transition. Reduced-motion turns all transitions and animations off.

## Do's and Don'ts

### Do:
- **Do** take a station's colour from the station (`Glass.Style(station.Colour)`) and paint it through `--glass` / `--on-glass`.
- **Do** compute on-glass text with the 4.5:1 rule: bone where it clears, lead otherwise.
- **Do** reserve the bone slab for the page's primary action; show a selected or on state with a 1px bone edge.
- **Do** separate content with 1px lead-line rules and space; keep corners square (0px).
- **Do** speak status in ruby (late, danger), amber (soon, offline) and bone (live, fine).
- **Do** show loading as lead-line skeleton rows and busy buttons with the breathing bar.
- **Do** keep touch targets at 40px or more (44px for rows and inputs, 56px for the big phone slab).
- **Do** serve every response as either fingerprinted and `immutable` or `no-store`: Cloudflare overrides anything in between with a four-hour cache.

### Don't:
- **Don't** hard-code a station hex in CSS or markup, or use glass for anything that isn't its station.
- **Don't** use a station colour for status (success, info, progress).
- **Don't** fill a status or state marker with a bone slab; bone fill means "the action to take".
- **Don't** box content in cards or add drop shadows; depth is ground, raised and lead.
- **Don't** use the 6px thick lead outside the window and the station chooser.
- **Don't** round corners.
- **Don't** add a second motion moment or animate layout; the pane fill is the one.
- **Don't** put tracked-caps labels above headlines as decoration.
- **Don't** center a spinner on the page.
