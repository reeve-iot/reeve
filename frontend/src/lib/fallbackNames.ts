export const CHANNEL_FALLBACK_LABEL = 'Channel'
export const AREA_FALLBACK_LABEL = 'Unnamed area'

export function channelFallbackName(position: number): string {
  return `${CHANNEL_FALLBACK_LABEL} ${position}`
}

const GENERIC_CHANNEL = /^(?:state|channel|gang|ch|state[\s_-]*l?(\d+))$/i

export function isUnlabelledChannel(label: string): boolean {
  const trimmed = label.trim()
  return trimmed === '' || GENERIC_CHANNEL.test(trimmed)
}

export function genericChannelToken(label: string): number | null {
  const digits = GENERIC_CHANNEL.exec(label.trim())?.[1]
  const token = digits === undefined ? 0 : Number(digits)
  return token >= 1 ? token : null
}

export function isUnnamedArea(area: string): boolean {
  return /^(area\s*)?\d+$/i.test(area.trim())
}

export type AreaLabels = Readonly<Record<string, string>>

export function areaDisplayName(area: string, pool: readonly string[], labels?: AreaLabels): string {
  const position = pool.indexOf(area)
  return position >= 0
    ? areaDisplayNames(pool, labels)[position]
    : (areaDisplayNames([...pool, area], labels).at(-1) ?? area)
}

export function areaDisplayNames(areas: readonly string[], labels?: AreaLabels): string[] {
  const unnamed = areas.filter(isUnnamedArea).length
  let seen = 0
  return areas.map((area) => {
    const label = labels?.[area]
    if (!isUnnamedArea(area)) return label ?? area
    seen += 1
    return label ?? (unnamed > 1 ? `${AREA_FALLBACK_LABEL} ${seen}` : AREA_FALLBACK_LABEL)
  })
}
