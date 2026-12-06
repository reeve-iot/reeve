export interface RgbChannels {
  red: number
  green: number
  blue: number
}

export function hexToRgb(hex: string): RgbChannels | null {
  const match = /^#?([0-9a-fA-F]{6})$/.exec(hex)
  if (!match) return null
  const int = Number.parseInt(match[1], 16)
  return { red: (int >> 16) & 0xff, green: (int >> 8) & 0xff, blue: int & 0xff }
}

export function rgbToHex(rgb: RgbChannels): string {
  const toHex = (n: number) => clampByte(n).toString(16).padStart(2, '0')
  return `#${toHex(rgb.red)}${toHex(rgb.green)}${toHex(rgb.blue)}`
}

export function hsToRgb(hueDeg: number, saturationPct: number): RgbChannels {
  const h = ((hueDeg % 360) + 360) % 360
  const s = Math.min(Math.max(saturationPct / 100, 0), 1)
  const c = s
  const x = c * (1 - Math.abs(((h / 60) % 2) - 1))
  const m = 1 - c

  let r1: number
  let g1: number
  let b1: number
  if (h < 60) { r1 = c; g1 = x; b1 = 0 }
  else if (h < 120) { r1 = x; g1 = c; b1 = 0 }
  else if (h < 180) { r1 = 0; g1 = c; b1 = x }
  else if (h < 240) { r1 = 0; g1 = x; b1 = c }
  else if (h < 300) { r1 = x; g1 = 0; b1 = c }
  else { r1 = c; g1 = 0; b1 = x }

  return {
    red: clampByte((r1 + m) * 255),
    green: clampByte((g1 + m) * 255),
    blue: clampByte((b1 + m) * 255),
  }
}

export function rgbToHs(rgb: RgbChannels): { hue: number; saturation: number } {
  const r = clampByte(rgb.red) / 255
  const g = clampByte(rgb.green) / 255
  const b = clampByte(rgb.blue) / 255

  const max = Math.max(r, g, b)
  const min = Math.min(r, g, b)
  const delta = max - min

  let hue: number
  if (delta === 0) hue = 0
  else if (max === r) hue = 60 * (((g - b) / delta) % 6)
  else if (max === g) hue = 60 * ((b - r) / delta + 2)
  else hue = 60 * ((r - g) / delta + 4)

  return {
    hue: Math.round(((hue % 360) + 360) % 360),
    saturation: Math.round(max === 0 ? 0 : (delta / max) * 100),
  }
}

function clampByte(n: number): number {
  return Math.max(0, Math.min(255, Math.round(n)))
}
