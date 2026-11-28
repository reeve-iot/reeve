export const LAMP_AMBER = [255, 200, 50] as const

const DISC_FLOOR = 0.4

export function lampDiscAlpha(brightness: number | null): number {
  return brightness === null ? 0.9 : DISC_FLOOR + (brightness / 100) * (1 - DISC_FLOOR)
}

export function lampDiscFill(brightness: number | null): string {
  return `rgba(${LAMP_AMBER.join(', ')}, ${String(lampDiscAlpha(brightness))})`
}

export const LAMP_GLYPH_INK = { light: 'warning.dark', dark: 'warning.contrastText' } as const
