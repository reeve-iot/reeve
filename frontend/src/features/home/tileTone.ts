import { DeviceCategory, type DeviceCategoryKey } from '../devices/deviceCategory'
import type { Tone } from '../ui/tone'
import type { ClimateActivity } from './tileHeadline'

export interface TileFacts {
  on: boolean
  climate: ClimateActivity | null
}

export function resolveTileTone(category: DeviceCategoryKey | null, facts: TileFacts): Tone | null {
  switch (category) {
    case DeviceCategory.Light:
      return facts.on ? 'warning' : null
    case DeviceCategory.Outlet:
    case DeviceCategory.Switch:
    case DeviceCategory.EvCharger:
      return facts.on ? 'success' : null
    case DeviceCategory.Climate:
      if (facts.climate === 'heating') return 'error'
      if (facts.climate === 'cooling') return 'info'
      return null
    default:
      return null
  }
}
