import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import { evChargerStateTokenSchema } from '../../../contracts/generated/canonicalDevices'
import type { CapabilityModelEntry } from './capabilityRendering'

export const EvChargerCapabilityKeys = {
  state: 'evcharger.state',
  chargingEnabled: 'evcharger.chargingEnabled',
  maximumChargeCurrent: 'evcharger.maximumChargeCurrent',
  circuitCapacity: 'evcharger.circuitCapacity',
  sessionEnergy: 'evcharger.sessionEnergy',
  sessionDuration: 'evcharger.sessionDuration',
  power: 'evcharger.power',
  energy: 'evcharger.energy',
  mode: 'evcharger.mode',
  fault: 'evcharger.fault',
  stateOfCharge: 'evcharger.stateOfCharge',
} as const

const STATE_WORDS: Readonly<Record<string, string>> = {
  not_plugged_in: 'Not plugged in',
  plugged_in_no_demand: 'Plugged in',
  plugged_in_demand: 'Ready to charge',
  plugged_in_charging: 'Charging',
  plugged_in_discharging: 'Discharging',
  session_ending: 'Session ending',
  fault: 'Fault',
}

export function evChargerStateWord(token: string | null): string | null {
  if (token === null || token === '') return null
  return STATE_WORDS[token] ?? null
}

export function evChargerStateOf(entry: CapabilityModelEntry | undefined): string | null {
  if (entry?.value?.kind !== CapabilityKind.Enum) return null
  const parsed = evChargerStateTokenSchema.safeParse(entry.value.text)
  return parsed.success ? parsed.data : null
}

export function isEvChargerActive(state: string | null): boolean {
  return state === 'plugged_in_charging' || state === 'plugged_in_discharging'
}
