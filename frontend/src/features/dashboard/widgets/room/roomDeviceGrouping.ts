import type { TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'
import { presentedCategory } from '../../../devices/deviceCategory'

export interface RoomDeviceGroup {
  key: string
  label: string
  devices: TypedDeviceSummary[]
}

const GROUPS: { key: string; label: string; categories: string[] }[] = [
  { key: 'lighting', label: 'Lighting', categories: ['Light'] },
  { key: 'climate', label: 'Climate & comfort', categories: ['Climate', 'Valve', 'WaterHeater', 'Humidifier', 'Fan', 'AirPurifier'] },
  { key: 'covers', label: 'Covers', categories: ['Cover'] },
  { key: 'plugs', label: 'Switches & plugs', categories: ['Switch', 'Outlet', 'EvCharger'] },
  { key: 'safety', label: 'Safety', categories: ['SmokeCoDetector', 'GasDetector', 'Siren', 'AlarmControlPanel', 'Camera'] },
  { key: 'sensors', label: 'Sensors', categories: ['Sensor'] },
  { key: 'other', label: 'Other', categories: ['Lock', 'MediaPlayer', 'Vacuum', 'SceneController', 'Coordinator', 'Chime', 'Appliance', 'Unknown'] },
]

function groupKeyFor(device: TypedDeviceSummary): string {
  const normalized = presentedCategory(device)
  const match = GROUPS.find((g) => normalized != null && g.categories.includes(normalized))
  return match?.key ?? 'other'
}

export function groupRoomDevices(devices: TypedDeviceSummary[]): RoomDeviceGroup[] {
  const byKey = new Map<string, TypedDeviceSummary[]>()
  for (const device of devices) {
    const key = groupKeyFor(device)
    const list = byKey.get(key) ?? []
    list.push(device)
    byKey.set(key, list)
  }
  return GROUPS.filter((g) => byKey.has(g.key)).map((g) => ({
    key: g.key,
    label: g.label,
    devices: byKey.get(g.key)!.slice().sort((a, b) => a.friendlyName.localeCompare(b.friendlyName)),
  }))
}
