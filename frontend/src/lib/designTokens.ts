export const radiusPx = { chip: 6, control: 8, surface: 12, panel: 24, round: 36, card: 48 } as const
export type RadiusRole = keyof typeof radiusPx

const px = (value: number) => `${String(value)}px`
const radius: Record<RadiusRole, string> = {
  chip: px(radiusPx.chip),
  control: px(radiusPx.control),
  surface: px(radiusPx.surface),
  panel: px(radiusPx.panel),
  round: px(radiusPx.round),
  card: px(radiusPx.card),
}

export const reeveTokens = {
  radius,
  width: { content: 1440, start: 2200, drawer: 480 },
  size: { iconChip: 40, statusDot: 10 },
  tint: { chip: 0.2, tile: 0.28, panel: 0.1, panelBorder: 0.35 },
  elevation: { resting: 1, raised: 2 },
  space: { page: { xs: 2, sm: 3 } },
}

export type ReeveTokens = typeof reeveTokens
export type TintRole = keyof ReeveTokens['tint']
