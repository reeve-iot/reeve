const DEFAULT_SATURATION = 0.72
const DEFAULT_LIGHTNESS = 0.48
const DARK_LIGHTNESS = 0.62

function clampChannel(value: number): number {
  return Math.max(0, Math.min(255, Math.round(value)))
}

function normalizeHex(hex: string): string | null {
  const value = hex.trim().toLowerCase()
  const full = /^#[0-9a-f]{6}$/
  const short = /^#[0-9a-f]{3}$/
  if (full.test(value)) return value
  if (!short.test(value)) return null
  const [, r, g, b] = value
  return `#${r}${r}${g}${g}${b}${b}`
}

function hexToRgb(hex: string): { r: number; g: number; b: number } | null {
  const normalized = normalizeHex(hex)
  if (!normalized) return null
  return {
    r: Number.parseInt(normalized.slice(1, 3), 16),
    g: Number.parseInt(normalized.slice(3, 5), 16),
    b: Number.parseInt(normalized.slice(5, 7), 16),
  }
}

function rgbToHex(r: number, g: number, b: number): string {
  return `#${clampChannel(r).toString(16).padStart(2, '0')}${clampChannel(g).toString(16).padStart(2, '0')}${clampChannel(b).toString(16).padStart(2, '0')}`
}

function rgbToHsl(r: number, g: number, b: number): { h: number; s: number; l: number } {
  const rn = r / 255
  const gn = g / 255
  const bn = b / 255
  const max = Math.max(rn, gn, bn)
  const min = Math.min(rn, gn, bn)
  const l = (max + min) / 2
  const delta = max - min

  if (delta === 0) {
    return { h: 0, s: 0, l }
  }

  const s = l > 0.5 ? delta / (2 - max - min) : delta / (max + min)
  const h = max === rn
    ? (gn - bn) / delta + (gn < bn ? 6 : 0)
    : max === gn
      ? (bn - rn) / delta + 2
      : (rn - gn) / delta + 4

  return { h: h * 60, s, l }
}

function hueSectorChannels(hp: number, c: number, x: number): [number, number, number] {
  if (hp >= 0 && hp < 1) return [c, x, 0]
  if (hp < 2) return [x, c, 0]
  if (hp < 3) return [0, c, x]
  if (hp < 4) return [0, x, c]
  if (hp < 5) return [x, 0, c]
  return [c, 0, x]
}

function hslToRgb(h: number, s: number, l: number): { r: number; g: number; b: number } {
  const c = (1 - Math.abs(2 * l - 1)) * s
  const hp = ((h % 360) + 360) % 360 / 60
  const x = c * (1 - Math.abs((hp % 2) - 1))
  const [r1, g1, b1] = hueSectorChannels(hp, c, x)

  const m = l - c / 2
  return {
    r: (r1 + m) * 255,
    g: (g1 + m) * 255,
    b: (b1 + m) * 255,
  }
}

function circularHueDistance(a: number, b: number): number {
  const raw = Math.abs(a - b) % 360
  return raw > 180 ? 360 - raw : raw
}

function extractHue(hex: string): number | null {
  const rgb = hexToRgb(hex)
  if (!rgb) return null
  return rgbToHsl(rgb.r, rgb.g, rgb.b).h
}

export function pickMostDistantColor(usedColors: string[], dark = false): string {
  const lightness = dark ? DARK_LIGHTNESS : DEFAULT_LIGHTNESS
  const usedHues = usedColors
    .map(extractHue)
    .filter((hue): hue is number => hue !== null)

  if (usedHues.length === 0) {
    const rgb = hslToRgb(210, DEFAULT_SATURATION, lightness)
    return rgbToHex(rgb.r, rgb.g, rgb.b)
  }

  let bestHue = 0
  let bestScore = -1
  for (let hue = 0; hue < 360; hue += 3) {
    const distance = Math.min(...usedHues.map((used) => circularHueDistance(hue, used)))
    if (distance > bestScore) {
      bestScore = distance
      bestHue = hue
    }
  }

  const rgb = hslToRgb(bestHue, DEFAULT_SATURATION, lightness)
  return rgbToHex(rgb.r, rgb.g, rgb.b)
}
