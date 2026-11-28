import { describe, expect, it } from 'vitest'

import { theme } from '../../../lib/theme'
import { LAMP_AMBER, LAMP_GLYPH_INK, lampDiscAlpha } from './lampDisc'

type Rgb = [number, number, number]
type Scheme = 'light' | 'dark'

const channel = (v: number) => { const c = v / 255; return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4 }
const lum = ([r, g, b]: Rgb) => 0.2126 * channel(r) + 0.7152 * channel(g) + 0.0722 * channel(b)
const ratio = (a: Rgb, b: Rgb) => { const [hi, lo] = [lum(a), lum(b)].sort((x, y) => y - x); return (hi + 0.05) / (lo + 0.05) }
const toRgb = (color: string): Rgb => {
  const hex = /^#(..)(..)(..)$/.exec(color)
  if (hex) return [parseInt(hex[1], 16), parseInt(hex[2], 16), parseInt(hex[3], 16)]
  const fn = /^rgb\((\d+), (\d+), (\d+)\)$/.exec(color)
  if (!fn) throw new Error(`not an opaque colour: ${color}`)
  return [Number(fn[1]), Number(fn[2]), Number(fn[3])]
}

function glyphOnDisc(scheme: Scheme, brightness: number | null): number {
  const palette = theme.colorSchemes![scheme]!.palette as unknown as Record<string, Record<string, string>>
  const [tone, shade] = LAMP_GLYPH_INK[scheme].split('.')
  const alpha = lampDiscAlpha(brightness)
  const card = toRgb(palette.background.paper)
  const disc = LAMP_AMBER.map((v, i) => Math.round(v * alpha + card[i] * (1 - alpha))) as Rgb
  return ratio(toRgb(palette[tone][shade]), disc)
}

describe('lamp disc', () => {
  it.each([12, 50, 100, null])('keeps its glyph readable against the disc at %s %% brightness, in both schemes', (brightness) => {
    for (const scheme of ['light', 'dark'] as const) {
      expect(glyphOnDisc(scheme, brightness), `${scheme} glyph at ${String(brightness)}`).toBeGreaterThanOrEqual(3)
    }
  })
})
