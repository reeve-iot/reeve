import { CapabilityKind, type CapabilityAvailability } from '../../contracts/capabilityAvailability'
import { areaDisplayName, type AreaLabels } from '../../lib/fallbackNames'

export const VACUUM_SELECTED_AREAS_KEY = 'vacuum.selectedAreas'
export const VACUUM_CURRENT_AREA_KEY = 'vacuum.currentArea'

const AREA_KEYS: ReadonlySet<string> = new Set([VACUUM_SELECTED_AREAS_KEY, VACUUM_CURRENT_AREA_KEY])

export function isAreaKey(key: string): boolean {
  return AREA_KEYS.has(key)
}

export function areaTextFor(key: string, token: string, pool: readonly string[] | null | undefined, labels?: AreaLabels): string {
  return isAreaKey(key) ? areaDisplayName(token, pool ?? [], labels) : token
}

export function offeredAreasOf(capabilities: readonly CapabilityAvailability[] | null | undefined): readonly string[] | undefined {
  const entry = capabilities?.find((capability) => capability.key === VACUUM_SELECTED_AREAS_KEY)
  return entry?.kind === CapabilityKind.TokenSet ? (entry.allowedTokens ?? undefined) : undefined
}
