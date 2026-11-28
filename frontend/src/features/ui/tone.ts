import type { Theme } from '@mui/material/styles'

import type { TintRole } from '../../lib/designTokens'

export type Tone = 'warning' | 'error' | 'info' | 'success'

const INK: Record<Tone, string> = {
  warning: 'warningText.main',
  error: 'errorText.main',
  info: 'info.main',
  success: 'successText.main',
}

export function toneInk(tone: Tone): string {
  return INK[tone]
}

export function toneKnob(tone: Tone): string {
  return `${tone}.contrastText`
}

export const TILE_INK_TEXT_SHARE = 0.3

export function toneInkOnTile(theme: Theme, tone: Tone): string {
  const palette = theme.vars?.palette
  if (palette === undefined) return INK[tone]
  const ink = { warning: palette.warningText, error: palette.errorText, info: palette.info, success: palette.successText }[tone].main
  return `color-mix(in srgb, ${palette.text.primary} ${String(TILE_INK_TEXT_SHARE * 100)}%, ${ink})`
}

export function toneTint(theme: Theme, tone: Tone | 'primary', role: TintRole): string {
  const channel = theme.vars?.palette[tone].mainChannel
  return channel === undefined ? 'transparent' : `rgba(${channel} / ${String(theme.reeve.tint[role])})`
}
