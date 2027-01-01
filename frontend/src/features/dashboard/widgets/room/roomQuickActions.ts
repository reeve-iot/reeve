import type { TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'
import {
  canonicalToggle,
  canonicalEnum,
  canonicalNumber,
  CanonicalDeviceType,
  type CanonicalDeviceCommandRequest,
} from '../../../../contracts/capabilityAvailability'
import {
  buildCapabilityModel,
  getCapability,
  numberValue,
} from '../../../devices/controls/capabilityRendering'
import { isUnreachable } from '../../../devices/basic/basicAvailability'
import { normalizeDeviceCategory, DeviceCategory, presentedCategory } from '../../../devices/deviceCategory'
import { tileCapabilityEntries } from '../../../home/tileHeadline'

export interface RoomCommand {
  deviceId: string
  command: CanonicalDeviceCommandRequest
}

export interface RoomQuickAction {
  id: 'lights-off' | 'lights-on' | 'covers-open' | 'covers-close' | 'boost-heat'
  label: string
  commands: RoomCommand[]
}

const controllable = (devices: TypedDeviceSummary[], category: string) =>
  devices.filter(
    (d) => normalizeDeviceCategory(d.deviceType) === category && d.effectiveAccess?.canControl,
  )

function boostCommand(device: TypedDeviceSummary): RoomCommand | null {
  if (isUnreachable(device.availability)) return null
  const model = buildCapabilityModel(device)
  if (!model) return null

  const category = normalizeDeviceCategory(device.deviceType)

  if (category === DeviceCategory.Valve) {
    const position = getCapability(model, 'valve.position')
    if (position?.controllable) {
      return { deviceId: device.id, command: { deviceType: CanonicalDeviceType.Valve, values: [canonicalNumber('valve.position', position.max ?? 100)] } }
    }
    const isOpen = getCapability(model, 'valve.isOpen')
    if (isOpen?.controllable) {
      return { deviceId: device.id, command: { deviceType: CanonicalDeviceType.Valve, values: [canonicalToggle('valve.isOpen', true)] } }
    }
    return null
  }

  const preset = getCapability(model, 'climate.preset')
  if (preset && (preset.allowedTokens ?? []).includes('boost')) {
    return { deviceId: device.id, command: { deviceType: CanonicalDeviceType.Climate, values: [canonicalEnum('climate.preset', 'boost')] } }
  }

  const target = getCapability(model, 'climate.targetTemperature')
  const current = numberValue(target)
  if (target && current != null) {
    const max = target.max ?? null
    const next = max != null ? Math.min(current + 2, max) : current + 2
    if (next === current) return null
    return { deviceId: device.id, command: { deviceType: CanonicalDeviceType.Climate, values: [canonicalNumber('climate.targetTemperature', next)] } }
  }
  return null
}

const POWER_GANG = /^(switch|outlet)\.channels\[\d+\]\.isOn$/

function lightCommand(device: TypedDeviceSummary, on: boolean): RoomCommand | null {
  if (normalizeDeviceCategory(device.deviceType) === DeviceCategory.Light) {
    return { deviceId: device.id, command: { deviceType: CanonicalDeviceType.Light, values: [canonicalToggle('light.isOn', on)] } }
  }
  if (isUnreachable(device.availability)) return null
  const gangs = tileCapabilityEntries(device).filter((entry) => entry.controllable && POWER_GANG.test(entry.key))
  if (gangs.length === 0) return null
  const deviceType = normalizeDeviceCategory(device.deviceType) === DeviceCategory.Outlet ? CanonicalDeviceType.Outlet : CanonicalDeviceType.Switch
  return { deviceId: device.id, command: { deviceType, values: gangs.map((gang) => canonicalToggle(gang.key, on)) } }
}

export function buildRoomQuickActions(devices: TypedDeviceSummary[]): RoomQuickAction[] {
  const actions: RoomQuickAction[] = []

  const lights = devices.filter((d) => presentedCategory(d) === DeviceCategory.Light && d.effectiveAccess?.canControl)
  const lightsOff = lights.flatMap((d) => lightCommand(d, false) ?? [])
  const lightsOn = lights.flatMap((d) => lightCommand(d, true) ?? [])
  if (lightsOff.length > 0) {
    actions.push(
      { id: 'lights-off', label: 'All lights off', commands: lightsOff },
      { id: 'lights-on', label: 'All lights on', commands: lightsOn },
    )
  }

  const covers = controllable(devices, DeviceCategory.Cover)
  if (covers.length > 0) {
    actions.push(
      {
        id: 'covers-open',
        label: 'Open covers',
        commands: covers.map((d) => ({ deviceId: d.id, command: { deviceType: CanonicalDeviceType.Cover, values: [canonicalEnum('cover.state', 'open')] } })),
      },
      {
        id: 'covers-close',
        label: 'Close covers',
        commands: covers.map((d) => ({ deviceId: d.id, command: { deviceType: CanonicalDeviceType.Cover, values: [canonicalEnum('cover.state', 'close')] } })),
      },
    )
  }

  const heatables = devices.filter((d) => {
    const cat = normalizeDeviceCategory(d.deviceType)
    return (cat === DeviceCategory.Climate || cat === DeviceCategory.Valve) && d.effectiveAccess?.canControl
  })
  const boostCommands = heatables.map(boostCommand).filter((c): c is RoomCommand => c != null)
  if (boostCommands.length > 0) {
    actions.push({ id: 'boost-heat', label: 'Boost heat', commands: boostCommands })
  }

  return actions
}
