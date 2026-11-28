import { describe, it, expect } from 'vitest'
import { toneInkOnTile, toneKnob, toneTint, type Tone } from '../features/ui/tone'
import { alertRing, theme } from './theme'

type Rgb = [number, number, number]

const toRgb = (color: string): Rgb => {
  const hex = /^#([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i.exec(color)
  if (hex) return [parseInt(hex[1], 16), parseInt(hex[2], 16), parseInt(hex[3], 16)]
  const fn = /^rgba?\(\s*(\d+)[\s,]+(\d+)[\s,]+(\d+)\s*\)$/.exec(color)
  if (!fn) throw new Error(`not an opaque colour: ${color}`)
  return [Number(fn[1]), Number(fn[2]), Number(fn[3])]
}
const channel = (v: number) => { const c = v / 255; return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4 }
const lum = ([r, g, b]: Rgb) => 0.2126 * channel(r) + 0.7152 * channel(g) + 0.0722 * channel(b)
const ratioRgb = (a: Rgb, b: Rgb) => { const [hi, lo] = [lum(a), lum(b)].sort((x, y) => y - x); return (hi + 0.05) / (lo + 0.05) }
const ratio = (a: string, b: string) => ratioRgb(toRgb(a), toRgb(b))
const mix = (top: Rgb, bottom: Rgb, topShare: number): Rgb => top.map((v, i) => Math.round(v * topShare + bottom[i] * (1 - topShare))) as Rgb

type Scheme = 'light' | 'dark'
type PaletteTree = Record<string, Record<string, string>>
const paletteOf = (scheme: Scheme) => theme.colorSchemes![scheme]!.palette as unknown as PaletteTree

function resolveVars(css: string, scheme: Scheme): string {
  const palette = paletteOf(scheme)
  return css.replace(/var\(--mui-palette-([\w-]+)(?:,[^)]*)?\)/g, (_, path: string) => {
    const parts = path.split('-')
    const leaf = parts.pop()!
    const owner = parts.reduce<Record<string, unknown>>((o, k) => o[k] as Record<string, unknown>, palette)
    if (leaf.endsWith('Channel')) return toRgb(owner[leaf.slice(0, -'Channel'.length)] as string).join(' ')
    return owner[leaf] as string
  })
}

function colourMix(css: string): Rgb {
  const m = /^color-mix\(in srgb, (\S+) ([\d.]+)%, (\S+)\)$/.exec(css)
  if (!m) throw new Error(`unexpected colour mix: ${css}`)
  return mix(toRgb(m[1]), toRgb(m[3]), Number(m[2]) / 100)
}

function tintOver(css: string, surface: Rgb): Rgb {
  const m = /^rgba\((\d+) (\d+) (\d+) \/ ([\d.]+)\)$/.exec(css)
  if (!m) throw new Error(`unexpected tint: ${css}`)
  return mix([Number(m[1]), Number(m[2]), Number(m[3])], surface, Number(m[4]))
}

const SHADE_COLORS = ['primary', 'success', 'warning', 'error', 'info'] as const

type PaletteShades = Record<string, Record<string | number, string>>

describe('Reeve theme invariants', () => {
  it('exposes both light and dark color schemes', () => {
    expect(theme.colorSchemes?.light).toBeDefined()
    expect(theme.colorSchemes?.dark).toBeDefined()
  })

  it('grey ladder differs between schemes (neutral tiles must not stay light on dark)', () => {
    const light = theme.colorSchemes!.light!.palette as unknown as PaletteShades
    const dark = theme.colorSchemes!.dark!.palette as unknown as PaletteShades
    expect(light.grey[50]).not.toBe(dark.grey[50])
    expect(light.grey[200]).not.toBe(dark.grey[200])
  })

  it('every augmented .50/.200 shade is a non-empty string in BOTH schemes', () => {
    for (const scheme of ['light', 'dark'] as const) {
      const palette = theme.colorSchemes![scheme]!.palette as unknown as PaletteShades
      for (const c of SHADE_COLORS) {
        expect(typeof palette[c]['50'], `${scheme}.${c}.50`).toBe('string')
        expect(palette[c]['50'].length, `${scheme}.${c}.50`).toBeGreaterThan(0)
        expect(typeof palette[c]['200'], `${scheme}.${c}.200`).toBe('string')
        expect(palette[c]['200'].length, `${scheme}.${c}.200`).toBeGreaterThan(0)
      }
    }
  })

  it('no chromatic color literal survives in theme.components (palette colors must use theme.vars/applyStyles)', () => {
    const HEX = /#[0-9a-fA-F]{3,8}\b/
    const CHROMATIC_RGBA = /rgba?\(\s*(?!(0,\s*0,\s*0|255,\s*255,\s*255)\b)\d+\s*,/
    const scan = (v: unknown): string => {
      if (typeof v === 'string') return v
      if (typeof v === 'function') return v.toString()
      if (v && typeof v === 'object') return Object.values(v).map(scan).join(' ')
      return ''
    }
    const blob = scan(theme.components)
    expect(blob, 'hex literal in theme.components').not.toMatch(HEX)
    expect(blob, 'chromatic rgba literal in theme.components').not.toMatch(CHROMATIC_RGBA)
  })

  it('status ink clears 4.5:1 on every fill it is drawn over, in both schemes', () => {
    for (const scheme of ['light', 'dark'] as const) {
      const palette = theme.colorSchemes![scheme]!.palette as unknown as Record<string, Record<string, string>>
      for (const c of ['info', 'success', 'warning', 'error']) {
        const { main, hover, contrastText } = palette[c]
        expect(ratio(main, contrastText), `${scheme}.${c} main`).toBeGreaterThanOrEqual(4.5)
        expect(ratio(hover, contrastText), `${scheme}.${c} hover`).toBeGreaterThanOrEqual(4.5)
      }
      const alert = palette.Alert
      for (const c of ['success', 'warning', 'error']) {
        expect(ratio(alert[`${c}FilledBg`], alert[`${c}FilledColor`]), `${scheme}.${c} filled alert`).toBeGreaterThanOrEqual(4.5)
      }
    }
  })

  it('a switch knob is distinguishable from its tone track, in both schemes', () => {
    for (const scheme of ['light', 'dark'] as const) {
      const palette = paletteOf(scheme)
      for (const tone of ['success', 'warning', 'error', 'info'] as const) {
        const [owner, leaf] = toneKnob(tone).split('.')
        expect(ratio(palette[tone].main, palette[owner][leaf]), `${scheme} ${tone} knob on track`).toBeGreaterThanOrEqual(3)
      }
    }
  })

  it('every Typography ink clears 4.5:1 on every surface they are drawn over, in both schemes', () => {
    for (const scheme of ['light', 'dark'] as const) {
      const palette = paletteOf(scheme)
      const alert = palette.Alert
      const surfaces = {
        default: palette.background.default,
        paper: palette.background.paper,
        grey50: palette.grey[50],
        inset: palette.surface.inset,
        warning50: palette.warning[50],
        errorAlert: alert.errorStandardBg,
        warningAlert: alert.warningStandardBg,
        infoAlert: alert.infoStandardBg,
        successAlert: alert.successStandardBg,
      }
      const inks = {
        textPrimary: palette.text.primary,
        textSecondary: palette.text.secondary,
        primary: palette.primary.main,
        info: palette.info.main,
        successText: palette.successText.main,
        errorText: palette.errorText.main,
        warningText: palette.warningText.main,
      }
      for (const [inkName, ink] of Object.entries(inks)) {
        for (const [surfaceName, surface] of Object.entries(surfaces)) {
          expect(ratio(ink, surface), `${scheme} ${inkName} on ${surfaceName}`).toBeGreaterThanOrEqual(4.5)
        }
      }
      for (const c of ['info', 'success', 'warning', 'error']) {
        expect(ratio(alert[`${c}Color`], alert[`${c}StandardBg`]), `${scheme} ${c} standard alert text`).toBeGreaterThanOrEqual(4.5)
      }
    }
  })

  it('the ring of a dark standard alert is distinguishable from the card it sits in', () => {
    const palette = paletteOf('dark')
    for (const c of ['info', 'success', 'warning', 'error'] as const) {
      const ring = tintOver(resolveVars(alertRing(theme, c), 'dark'), toRgb(palette.Alert[`${c}StandardBg`]))
      expect(ratioRgb(ring, toRgb(palette.background.paper)), `dark ${c} alert ring on card`).toBeGreaterThanOrEqual(1.3)
    }
  })

  it('text on a tone tint clears its floor once composited over the card, in both schemes', () => {
    for (const scheme of ['light', 'dark'] as const) {
      const palette = paletteOf(scheme)
      const card = toRgb(palette.background.paper)
      const tint = (tone: Tone, role: 'tile' | 'chip' | 'panel') => tintOver(resolveVars(toneTint(theme, tone, role), scheme), card)
      const plainInk: Record<Tone, string> = {
        success: palette.successText.main,
        warning: palette.warningText.main,
        error: palette.errorText.main,
        info: palette.info.main,
      }
      for (const tone of ['success', 'warning', 'error', 'info'] as const) {
        const tile = tint(tone, 'tile')
        const tileInk = colourMix(resolveVars(toneInkOnTile(theme, tone), scheme))
        expect(ratioRgb(tileInk, tile), `${scheme} ${tone} tile ink`).toBeGreaterThanOrEqual(4.5)
        expect(ratioRgb(toRgb(palette.text.primary), tile), `${scheme} ${tone} tile name`).toBeGreaterThanOrEqual(4.5)
        expect(ratioRgb(toRgb(plainInk[tone]), tint(tone, 'chip')), `${scheme} ${tone} chip glyph`).toBeGreaterThanOrEqual(3)
        const panel = tint(tone, 'panel')
        for (const [name, text] of Object.entries({ primary: palette.text.primary, secondary: palette.text.secondary, ink: plainInk[tone] })) {
          expect(ratioRgb(toRgb(text), panel), `${scheme} ${tone} panel ${name}`).toBeGreaterThanOrEqual(4.5)
        }
      }
    }
  })
})
