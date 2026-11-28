import type { TriggerTypeResponse } from '../../contracts/generated/automations'

export function sortTriggerTypes(types: readonly TriggerTypeResponse[]): TriggerTypeResponse[] {
  return [...types].sort((a, b) =>
    a.displayName.localeCompare(b.displayName, undefined, { sensitivity: 'base', numeric: true })
    || (a.triggerTypeId < b.triggerTypeId ? -1 : a.triggerTypeId > b.triggerTypeId ? 1 : 0))
}
