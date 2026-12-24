# Reeve — Brand Guidelines

> **TL;DR** — Reeve is home automation that lives on your own hardware. The brand is *calm, warm and trusted*. Three
> pillars: **Clear**, **Yours**, **Dependable**. Logo is a tally mark (four verticals + one brass diagonal). Colours:
> forest green `#1B4332`, brass gold `#C9A267`, cream `#F8F4ED`, slate `#475569` — nothing else. Type: Spectral
> (display), Inter (body/UI), JetBrains Mono (code).

This document defines the Reeve brand for designers and contributors: the name, tagline, logo, colours and
typography. Match what is written here, and do not invent colours, fonts, taglines or names.

---

## 1. At a glance

| Field | Value |
| --- | --- |
| **Name** | Reeve |
| **Tagline (verbatim)** | You own the home. Reeve runs it. |
| **One-line story** | A reeve was the medieval estate manager, the trusted person who ran a manor from day to day. The lord owned it, and the reeve made it work. Reeve plays that role in your home. |
| **Category** | Self-hosted home-automation platform |
| **Character** | Calm, capable, trusted. |

**Pillars (exactly three, in this order):**

| # | Pillar | In one line |
| --- | --- | --- |
| 1 | **Clear** | Automations you can read, and the right access for everybody at home. |
| 2 | **Yours** | Your hardware, your data, open source. No account, no subscription. |
| 3 | **Dependable** | Works without the internet. One machine is enough, and it grows with you. |

---

## 2. The name & story

### The reeve

A **reeve** was the medieval estate manager, the trusted person who ran a manor from day to day. He kept the records,
looked after the rules, and knew every tenant and every harvest. The lord owned the estate, and the reeve made it *work*.
He also tallied: he kept the count of stock, yield and obligation on wooden sticks, a practice older than double-entry
bookkeeping.

We named the product **Reeve** because that is the role it plays in your home. It keeps the records, looks after the
rules you set, and knows every device and every person. You own the home; Reeve runs it.

### The character

Calm, capable, trusted. The defining sentence:

> *"The best home automation is the one you forget is there."*

---

## 3. Pillars

### Pillar 1 — Clear

You draw an automation by connecting blocks, and Reeve checks every connection while you draw. Earlier versions are kept,
so you can go back to one. Everybody has an account of their own, with access down to a single device and certain hours of
the day, and a record shows who changed what.

- **We say:** "Automations you can read at a glance." "The right access for everyone under your roof."

### Pillar 2 — Yours

Reeve runs on your own hardware. There is no account with us and no subscription. It is MIT-licensed, and anybody can
write a plugin in C#, Rust, C or another compiled language.

- **We say:** "Free and open source." "None of your data leaves your home unless you connect it."

### Pillar 3 — Dependable

Your home keeps working when the internet is down. One small machine with Docker runs a whole house. The same Reeve also
runs on several machines, and when one stops, the others take over.

- **We say:** "One small machine is enough." "A home that outlives a broken server."

---

## 4. What we lead with

1. What life with Reeve is like: lights, heating, locks, sensors and cameras in one place.
2. How quickly it starts: one small machine with Docker, and a demo home to look around in.
3. What it is good at: automations you can read, access for each person, energy in real money.
4. How far it goes: several machines, plugins of your own, Kubernetes.

---

## 5. Messaging library

### Tagline (verbatim)

> You own the home. Reeve runs it.

### Short pitch

> Reeve is home automation that lives on your own hardware. Every light, lock and sensor in one place, automations you
> can read at a glance, and the right access for everyone under your roof. One small machine with Docker is enough.

### Long pitch

> Reeve brings your lights, heating, locks, sensors and cameras into one place and lets them work together. You draw
> automations by connecting blocks, and Reeve checks them while you draw, so a mistake shows up while you build and not
> on a cold morning. Everybody at home gets their own access, down to a single device and certain hours of the day. You
> see what electricity, gas and water cost you on your own tariff.
>
> It runs on a mini PC, a home server or a Raspberry Pi with Docker, needs no account and keeps working when the internet
> is down. When you want more, the same Reeve runs on several machines, so your home carries on when one of them fails.
> It is free, open source and MIT-licensed.

### One-liners

| Topic | One-liner |
| --- | --- |
| **At home** | Every light, lock and sensor in one place, on your own hardware. |
| **Plugins** | Write the plugin you miss in C#, Rust, C or another compiled language. |
| **Several machines** | Update or restart a machine without switching the house off. |

### Social bios

- **≤160 chars:**
  `Home automation that lives on your own hardware. Automations you can read, the right access for everyone at home. Free and open source.`
- **≤80 chars:**
  `Home automation on your own hardware. Free and open source.`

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

- **Bright blues**, such as `#03A9F4` and its neighbours. They pull against the forest green.
- **Violets**, such as `#6E56CF` and `#7C3AED`. They clash with the palette.
- Any hue outside the four locked colours and their tints/shades.

### Application theme tokens (light + dark)

The four locked colours above are the **brand** palette (logo, marketing, og-image, landing).
The Reeve **app UI ships two themes, light and dark, and opens in light**. Both derive from the brand palette. App colour
is driven by semantic CSS custom properties, not raw hex. Canonical token values:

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

Calm and friendly, in plain words. Five traits, each with an example.

### 1. Plain

Use the words of somebody at home. Explain a term when it first appears.

- ✅ **Good:** "Reeve keeps a history of every device."

### 2. Positive

Say what Reeve does and what the reader gets.

- ✅ **Good:** "One small machine with Docker is enough for a whole house."

### 3. Concrete

Name the feature. Claim only what the product does.

- ✅ **Good:** "Give the cleaner the front door on Tuesday mornings."

### 4. Respectful of time

Lead with the answer, details below.

- ✅ **Good:** "Run `./scripts/setup.sh`, then `docker compose up -d --wait`."

### 5. Helpful

In an error message, say what happened and what to do.

- ✅ **Good:** "Reeve cannot reach the MQTT broker. Check its address in the plugin's settings."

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
`reeve-plugin-bt`.

| Repository | Contents |
| --- | --- |
| `reeve` | The platform: backend, web application, mobile companion, Helm chart |
| `reeve-sdk` | The plugin SDK: packages, the `reeve-plugindev` tool, the plugin template and the test kit |
| `reeve-plugin-*` | One plugin each |
| `reeve-index` | The official plugin index |
| `reeve-blueprints` | The official blueprints |

### C# namespaces

Platform projects use the `Reeve.*` root, for example `Reeve.Api`, `Reeve.Domain`, `Reeve.Infrastructure`,
`Reeve.Contracts` and `Reeve.PluginAbstractions`. A plugin assembly is `Reeve.Plugins.<Name>`.
