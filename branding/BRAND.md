# Reeve — Brand Guidelines

> **TL;DR** — Reeve is engineered home automation for serious operators. The brand is
> *competent, quiet, trusted* — senior-SRE energy, not framework-hipster energy. Three
> pillars: **Engineered**, **Open & extensible**, **Operator-grade**. Logo is a tally
> mark (four verticals + one brass diagonal). Colours: forest green `#1B4332`, brass gold
> `#C9A267`, cream `#F8F4ED`, slate `#475569` — nothing else. Type: Spectral (display),
> Inter (body/UI), JetBrains Mono (code).

This document defines the Reeve brand for designers and contributors: the name, tagline, logo, colours and
typography. Match what is written here, and do not invent colours, fonts, taglines or names.

---

## 1. At a glance

| Field | Value |
| --- | --- |
| **Name** | Reeve |
| **Tagline (5s, verbatim)** | Engineered home automation for serious operators. |
| **One-line story** | A reeve was the medieval estate manager — the trusted operator who actually ran a manor day-to-day. The lord owned it; the reeve made it work. Reeve plays exactly that role in your home. |
| **Category** | Self-hosted home-automation platform |
| **Archetype** | Competent, quiet, trusted. Senior SRE. |

**Pillars (exactly three, in this order):**

| # | Pillar | In one line |
| --- | --- | --- |
| 1 | **Engineered** | Typed workflows, audit, testable, reproducible. Built like you'd build a backend at work. |
| 2 | **Open & extensible** | C# plugins, MIT-licensed, Kubernetes, GitOps. The operator stays in control. No black box, no vendor lock, no SaaS. |
| 3 | **Operator-grade** | RBAC, OIDC, audit log, observability. Runs for real, in production. |

---

## 2. The name & story

### The reeve

A **reeve** was the medieval estate manager — the trusted operator who actually ran a manor
day-to-day. He kept the records, enforced the rules, knew every tenant and every harvest.
The lord owned the estate; the reeve made it *work*. Crucially, the reeve tallied — he kept
the count of stock, yield, and obligation on wooden sticks, a practice that predates
double-entry bookkeeping. The role is the record-keeper, the enforcer, the operator.

We named the product **Reeve** because that is exactly the role it plays in your home: a
competent, quiet operator that runs it the way you'd run production. It keeps the records
(audit log, telemetry), enforces the rules (RBAC, typed workflows), and knows every device
and every user. You own the home; Reeve makes it work.

### The archetype

Competent, quiet, trusted. **Senior SRE energy** — not a flashy JS-framework hipster. Reeve
earns trust through reliability, not volume. The defining sentence:

> *"You don't notice me when it's working — that's the whole point."*

Everything we ship and everything we say should be consistent with a calm, senior operator
who has run real systems and has nothing to prove.

---

## 3. Pillars

The three pillars are fixed in count and order. Every page, deck, and README should be
traceable back to at least one of them.

### Pillar 1 — Engineered

**What it means.** Reeve is built the way you'd build a backend at work. Workflows are
typed and node-based. Changes are audited. Behaviour is testable and reproducible. The
platform is .NET 11 on Clean Architecture, with a React 19 SPA and a .NET MAUI Android app.

- **We DO say:** "Typed visual workflows." "Audited, testable, reproducible." "Built like
  production software, because it is."
- **We DON'T say:** "It just works." "No config needed." "Magic automations." Anything that
  implies the system hides its own behaviour from the operator.

### Pillar 2 — Open & extensible

**What it means.** MIT-licensed. Extend it with native .NET plugins (trusted,
in-process) or sandboxed WebAssembly plugins. Deploy it on Kubernetes. Manage it with GitOps. The
operator stays in control of code, data, and deployment. No black box, no vendor lock-in,
no mandatory SaaS.

- **We DO say:** "Native .NET plugins, or sandboxed WebAssembly plugins." "MIT-licensed,
  self-hosted, your data stays yours." "Helm chart, GitOps-friendly."
- **We DON'T say:** "Cloud-connected for your convenience." "Premium tier." Anything that
  smells like a phone-home or a lock-in. If a feature requires our servers, we don't have
  that feature.

### Pillar 3 — Operator-grade

**What it means.** Reeve has the access control and observability posture of a real
production system: a role-based access model over a closed catalogue of permission codes, with per-device and time-windowed overrides,
OIDC federation, an audit log, and OpenTelemetry instrumentation. It runs multi-replica
with a Redis SignalR backplane and advisory-lock leader election.

- **We DO say:** "RBAC with per-device, time-windowed overrides." "OIDC
  federation: Keycloak, Authentik, Auth0, Entra." "Multi-replica with advisory-lock leader
  election and OpenTelemetry."
- **We DON'T say:** "Enterprise-grade" as a hollow adjective. "Bank-level security." Vague
  trust claims with no mechanism behind them. Name the mechanism or don't make the claim.

---

## 4. Positioning

### Honest about scope

Reeve goes **deep, not wide**. We invest in **architecture, access control, and
operations** rather than chasing integration count. The canonical honest line, used
verbatim:

> **"Reeve goes deep, not wide — we invest in architecture, access control, and operations
> rather than chasing integration count. If breadth of device support is your single most
> important need, Reeve may not be your tool, and we'd rather say so now."**

State that tradeoff plainly. Honesty *is* the positioning: it is what a skeptical senior
engineer trusts.

### The ICP (who we're for)

Self-hosters and homelab operators who **run their lab like production**. Concretely:

- **.NET engineers** who want to extend their home automation in a language they ship in.
- **Kubernetes / DevOps people** who want enterprise posture — RBAC, OIDC, audit,
  observability — at home.
- Operators whose **device count, user count, or compliance posture** has outgrown
  single-box, single-admin automation.

They smell marketing fluff instantly. Write for the skeptical senior engineer.

### Who it's for

This is the core positioning frame. Reeve is **for homes that have outgrown single-box,
single-admin automation** — many devices, multiple people with different access, real
audit/compliance needs, deployed like production:

> Reeve is for homes that have outgrown single-box, single-admin automation.

Frame Reeve as where you go *after* a single-admin, single-machine setup stops fitting —
on its own merits, not as a replacement for any one product.

---

## 5. Messaging library

### 5-second tagline (verbatim — do not edit)

> Engineered home automation for serious operators.

### 30-second pitch (canonical wording — verbatim)

> Reeve is engineered home automation for serious operators. Typed visual workflows,
> granular RBAC, OIDC federation, Kubernetes-native deployment. Built the way you'd build a
> backend at work — testable, audited, multi-replica. It's for homes that have outgrown
> single-box, single-admin automation.

### 60-second elevator pitch

> Reeve is a self-hosted home-automation platform for people who run their homelab like
> production. The core is a .NET 11 backend on Clean Architecture with a React 19 SPA and a
> .NET MAUI Android app — and a node-based, typed visual workflow engine, so your
> automations are things you can read, test, and reproduce instead of YAML you're afraid to
> touch.
>
> Access control is operator-grade: role-based access control with per-device and
> time-windowed overrides, OIDC federation against Keycloak, Authentik, Auth0 or Entra,
> local PBKDF2 auth, scoped personal access tokens, and TOTP. You extend it with native
> .NET plugins (trusted, in-process) or sandboxed WebAssembly plugins, and you deploy it Kubernetes-native: a Helm
> chart, multiple replicas behind a Redis SignalR backplane, advisory-lock leader election,
> OpenTelemetry throughout.
>
> Reeve goes deep, not wide: we invest in architecture, access control, and operations
> rather than chasing integration count, and we say so. If breadth of device support is
> your single most important need, Reeve may not be your tool. It's for homes that have
> outgrown single-box, single-admin automation, when your device count, your user count,
> or your compliance posture has moved past that design. It's MIT-licensed.

### Three one-liners by audience

| Audience | One-liner |
| --- | --- |
| **Self-hoster / homelab** | Self-hosted home automation that runs like production — RBAC, audit log, Helm chart, your data stays on your hardware. |
| **.NET developer** | Extend your home automation in C#: native or sandboxed WebAssembly plugins, typed workflows, Clean Architecture, .NET 11. |
| **Kubernetes operator** | Kubernetes-native home automation: multi-replica, Redis SignalR backplane, advisory-lock leader election, OpenTelemetry. |

### Social bios

- **≤160 chars:**
  `Engineered home automation for serious operators. Self-hosted, .NET 11, typed visual workflows, RBAC + OIDC, Kubernetes-native. MIT.`
- **≤80 chars:**
  `Engineered home automation for serious operators. Self-hosted, K8s-native. MIT.`

---

## 6. Logo

### The mark — a tally mark

The Reeve logo is a **tally mark**: four vertical strokes plus one diagonal stroke crossing
them — the classic counting-of-five. It ties directly to the reeve's record-keeping:
medieval reeves tallied stock and obligation on wooden sticks, a practice that predates
double-entry bookkeeping. The mark *is* the role: counting, keeping the record, running the
books.

- The **diagonal is the accent**, rendered in **brass gold `#C9A267`**.
- The **four verticals are primary** — **forest green `#1B4332`** on light backgrounds, or
  **cream `#F8F4ED`** on dark backgrounds.

Canonical baseline geometry (refine but stay recognizably this):

```svg
<svg viewBox="0 0 60 60" stroke="currentColor" stroke-width="4" stroke-linecap="round" fill="none">
  <line x1="12" y1="10" x2="12" y2="50"/><line x1="22" y1="10" x2="22" y2="50"/>
  <line x1="32" y1="10" x2="32" y2="50"/><line x1="42" y1="10" x2="42" y2="50"/>
  <line x1="6" y1="48" x2="48" y2="12"/>
</svg>
```

### Asset files (in `logo/`)

| File | Use |
| --- | --- |
| [`logo/reeve-mark.svg`](logo/reeve-mark.svg) | Primary two-colour mark (forest verticals, brass diagonal) for light backgrounds. |
| [`logo/reeve-mark-on-dark.svg`](logo/reeve-mark-on-dark.svg) | On-dark variant (cream verticals, brass diagonal) for forest-green / dark backgrounds. |
| [`logo/reeve-mark-mono.svg`](logo/reeve-mark-mono.svg) | Single-colour fallback via `currentColor` — favicons, single-ink print, embossing. |
| [`logo/reeve-wordmark.svg`](logo/reeve-wordmark.svg) | Horizontal lockup: mark + "Reeve" wordmark in Spectral 600. |
| [`logo/reeve-favicon.svg`](logo/reeve-favicon.svg) | App-icon tile (forest square, cream tally, brass diagonal); drops to 3 verticals for 16px legibility. |
| [`logo/reeve-clearspace.svg`](logo/reeve-clearspace.svg) | Clear-space + minimum-size guide (visual companion to the usage rules below). |

Raster exports are generated into `logo/png/` — `reeve-mark` at 256/512/1024, on-dark and mono variants, the Spectral-rendered wordmark at 1024, and favicon tiles at 16/32/180/512 (use the 180 for `apple-touch-icon`) — plus the social/unfurl card `social/og-image.png` (1200×630). PNGs are not committed (the repository's `.gitignore` excludes `*.png`); regenerate them with [`tools/render-assets.cjs`](tools/render-assets.cjs) (Playwright + Chromium). SVG is the source of truth.

### Usage rules

- **Clear space.** Keep clear space around the mark equal to **one vertical-stroke height**
  (i.e. the height of one of the four bars) on all sides. Nothing — text, edges, other
  logos — intrudes into that zone.
- **Minimum size.** The mark must read at **16px** (favicon) and scale cleanly to **1024px**
  (hero). Below 16px, use the mono mark and verify the diagonal still reads.
- **Mono fallback.** Where two colours can't be reproduced (favicon at tiny size, single-ink
  print, laser/emboss), use `reeve-mark-mono.svg`. The diagonal must still be visible as a
  distinct crossing stroke.
- **Base mark has no gradients and no shadows.** Flat strokes only. The mark works in pure
  single colour.
- **Wordmark.** "Reeve" is set in **Spectral 600**, tight letter-spacing ≈ **−0.02em**. The
  mark sits to the left of the wordmark in the horizontal lockup.

### Do / Don't

| Do | Don't |
| --- | --- |
| Use brass `#C9A267` for the diagonal accent. | Recolour the diagonal to any non-brand hue. |
| Use forest verticals on light, cream verticals on dark. | Put forest verticals on a dark background (they vanish). |
| Keep the four verticals + one diagonal geometry. | Add a fifth vertical, drop the diagonal, or "complete" the box. |
| Render flat, single-weight strokes. | Add gradients, drop-shadows, bevels, or glow. |
| Scale uniformly. | Stretch, skew, or rotate the mark. |
| Place the mark with full clear space. | Crowd it against text or crop into the clear-space zone. |

---

## 7. Colour

**Heritage Tech** palette — locked. Use these exact hex values. Derived tints/shades of
these four (for hovers, borders, disabled states) are permitted. **No new hues.**

| Role | Name | Hex | Where to use |
| --- | --- | --- | --- |
| **Primary** | Forest green | `#1B4332` | Backgrounds, headings on light, primary buttons, logo verticals on light. |
| **Accent** | Brass gold | `#C9A267` | The diagonal tally stroke, CTAs on dark, highlights, links on dark. |
| **Neutral light** | Cream | `#F8F4ED` | Page background on light, cards, text on dark green, logo verticals on dark. |
| **Text dark** | Slate | `#475569` | Body text, secondary UI text. |

### The signature CTA pairing

**Brass `#C9A267` on forest `#1B4332`.** This is *the* Reeve combination — use it for the
primary call-to-action on dark surfaces. It is high-contrast, warm, and unmistakably ours.

### Contrast rules

- **Slate `#475569`** is for **body text on cream** — it is the default reading colour.
- **White text on forest** is acceptable for **large text** (headings, hero copy), not for
  long body copy.
- **Cream on forest** is the on-dark body pairing when slate would be too low-contrast.

### Avoid

- **Home-automation-blue `#03A9F4`** and the whole blue zone around it. Avoid the
  home-automation-blue cliché; do not borrow that colour signal.
- **Generic-startup purple.** No `#6E56CF`/`#7C3AED`-style violets. They read as the exact
  framework-hipster energy we reject.
- Any hue outside the four locked colours and their tints/shades.

### Application theme tokens (light + dark)

The four locked colours above are the **brand** palette (logo, marketing, og-image, landing).
The Reeve **app UI ships two themes — light and dark — with dark as the default** ("operator
console" look). Both derive from the brand palette. App colour is driven by semantic CSS
custom properties, not raw hex. Canonical token values:

| Token | Light | Dark | Role |
| --- | --- | --- | --- |
| `--bg` | `#F8F4ED` | `#0F1714` | page background |
| `--surface` | `#FFFFFF` | `#172420` | cards / panels |
| `--surface-2` | `#F1EADC` | `#1F2E28` | nested surface |
| `--border` | `#E5DCCB` | `#2C3D36` | hairlines |
| `--text` | `#22302A` | `#EDEAE1` | primary text |
| `--text-dim` | `#5C6A61` | `#9DB0A6` | secondary text |
| `--primary` | `#1B4332` | `#7FB89A` | brand colour on content (icons, toggles, active) |
| `--primary-ink` | `#F8F4ED` | `#0F1714` | text/icon on `--primary` elements |
| `--accent` | `#C9A267` | `#D2A969` | brass highlight |
| `--cta` | `#1B4332` | `#D2A969` | primary action button background |
| `--cta-ink` | `#F8F4ED` | `#13201A` | text on `--cta` |
| `--sidebar-bg` | `#1B4332` | `#0C140F` | nav sidebar background |
| `--sidebar-ink` | `#F8F4ED` | `#E7EFE8` | nav sidebar text / icons |
| `--ok` | `#3F7D5A` | `#5FB089` | semantic success |
| `--warn` | `#B8862F` | `#D9B97E` | semantic warning |
| `--danger` | `#B4533E` | `#D9755C` | semantic danger |

`--sidebar-bg` / `--sidebar-ink` are intentionally decoupled from `--primary` so the sidebar
stays a dark panel in the dark theme while `--primary` lightens to read on dark cards.
Reference mockups in both themes (plus the rejected slate / terracotta explorations) are
generated into `mockups/png/` (not committed — see above) with
[`tools/render-mockups.cjs`](tools/render-mockups.cjs), which palette-swaps the
CSS-variable block in `mockups/dashboard.html` and `mockups/workflow.html`.

---

## 8. Typography

All three families are on Google Fonts and MIT/OFL-safe.

| Family | Role | Weights |
| --- | --- | --- |
| **Spectral** (serif) | Display — logo wordmark, hero headings, section titles. | 500 / 600 / 700 |
| **Inter** (sans) | Body and UI — paragraphs, labels, buttons, navigation. | 400 / 500 / 600 |
| **JetBrains Mono** | Code, config, terminal output, technical identifiers. | 400 / 500 |

### Wordmark spec

The "Reeve" wordmark is set in **Spectral 600** with tight letter-spacing of **≈ −0.02em**.
Do not substitute another serif, do not use a lighter weight, do not loosen the tracking.

### Suggested type scale

A modular scale (~1.25 / major third), 16px base. Display in Spectral, everything else in
Inter; code in JetBrains Mono.

| Token | Size / line-height | Family · weight | Use |
| --- | --- | --- | --- |
| Display | 48 / 56 | Spectral 700 | Hero headline |
| H1 | 39 / 48 | Spectral 600 | Page title |
| H2 | 31 / 40 | Spectral 600 | Section heading |
| H3 | 25 / 32 | Spectral 500 | Subsection |
| H4 | 20 / 28 | Inter 600 | Card / block title |
| Body L | 18 / 28 | Inter 400 | Lead paragraph |
| Body | 16 / 26 | Inter 400 | Default body (slate on cream) |
| Small | 14 / 20 | Inter 500 | Captions, labels |
| Code | 14 / 22 | JetBrains Mono 400 | Inline + block code |

---

## 9. Voice & tone

Five traits. Each with a concrete good/bad pair. The voice itself should read like a calm
senior operator — direct, technical, respectful of the reader's time.

### 1. Direct

State cause and fix. No hedging, no padding.

- ✅ **Good:** "The replica lost the advisory lock during a network partition. Restart it; it
  rejoins as a follower."
- ❌ **Bad:** "Oops! Something went a little sideways with your setup — but don't worry, this
  happens sometimes!"

### 2. Honest

Name what Reeve does *not* do, and point to the right tool when it isn't us.

- ✅ **Good:** "Reeve goes deep, not wide. If breadth of device support is your single most
  important need, Reeve may not be your tool, and we'd rather say so now."
- ❌ **Bad:** "Reeve supports every device on the market, and then some!"

### 3. Technical

Use real terminology. Trust the reader to know it or look it up.

- ✅ **Good:** "Telemetry lands in TimescaleDB hypertables; multi-replica coordination uses a
  Postgres advisory lock for leader election."
- ❌ **Bad:** "Your data is stored super efficiently and the system magically picks a leader."

### 4. Respectful of time

TL;DR on top, drill-down below. Lead with the answer.

- ✅ **Good:** "**TL;DR:** set `REEVE__SIGNALR__BACKPLANE=redis`. Details on why below."
- ❌ **Bad:** A 600-word preamble about the history of real-time messaging before the one
  setting the reader came for.

### 5. Quietly confident

Reliability over volume. Let the mechanism do the bragging.

- ✅ **Good:** "Runs multi-replica with OpenTelemetry tracing. You don't notice it when it's
  working."
- ❌ **Bad:** "The most powerful, revolutionary home automation platform ever built!!!"

### Banned words & phrases

Never use, in any copy:

`revolutionary` · `next-gen` · `blazing fast` · `AI-powered` *(unless literally true)* ·
`magical` / `magic` · `awesome` · `game-changer` · `you'll love this` · emoji-spam ·
**any Polish words in English copy.**

Also avoid hollow trust adjectives with no mechanism behind them ("enterprise-grade",
"bank-level security") — name the mechanism instead.

---

## 10. Naming

### Writing the name

Capitalise "Reeve" as a proper noun everywhere in prose, never `reeve` or `REEVE`. Code, package ids, repository names and
command names keep their own spelling.

### Repositories

Lowercase and hyphenated, under `github.com/reeve-iot`. Plugins are named `reeve-plugin-*`, for example
`reeve-plugin-zwave`.

| Repository | Contents |
| --- | --- |
| `reeve` | The platform: backend, web application, mobile companion, Helm chart, SDKs |
| `reeve-plugin-*` | One plugin each |
| `reeve-index` | The official plugin index |
| `reeve-blueprints` | The official blueprints |

### C# namespaces

Platform projects use the `Reeve.*` root, for example `Reeve.Api`, `Reeve.Domain`, `Reeve.Infrastructure`,
`Reeve.Contracts` and `Reeve.PluginAbstractions`. A plugin assembly is `Reeve.Plugins.<Name>`.
