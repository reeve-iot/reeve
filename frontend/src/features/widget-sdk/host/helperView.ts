import { parseHelperConfig, type Helper } from '../../../contracts/helperContracts'
import type { HelperView } from '../contract/refs'

export interface HelperAccess {
  managesHelpers: boolean
  controlsDevices: boolean
}

export function deviceDecidingAccess(helper: Helper, access: HelperAccess): string | null {
  return !access.managesHelpers && access.controlsDevices ? helper.attachedToLogicalDeviceId : null
}

export function canChangeHelper(helper: Helper, access: HelperAccess, mayControlDevice: boolean): boolean {
  if (access.managesHelpers) return true
  if (!access.controlsDevices) return false
  return helper.attachedToLogicalDeviceId === null || mayControlDevice
}

const NUMBER_SETTINGS = ['min', 'max', 'step', 'defaultIncrement'] as const

function settingsOf(configJson: string): HelperView['settings'] {
  const config: Record<string, unknown> = { ...parseHelperConfig(configJson) }
  const settings: HelperView['settings'] = {}
  for (const name of NUMBER_SETTINGS) {
    const value = config[name]
    if (typeof value === 'number') settings[name] = value
  }
  if (typeof config.unit === 'string') settings.unit = config.unit
  return settings
}

export function helperView(helper: Helper, canChange: boolean): HelperView {
  return {
    id: helper.id,
    name: helper.name,
    displayName: helper.displayName,
    valueJson: helper.valueJson,
    canChange,
    settings: settingsOf(helper.configJson),
  }
}
