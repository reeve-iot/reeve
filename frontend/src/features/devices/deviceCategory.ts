import { createElement, type ComponentType, type ReactElement } from 'react'
import type { SvgIconProps } from '@mui/material/SvgIcon'
import LightbulbOutlinedIcon from '@mui/icons-material/LightbulbOutlined'
import ToggleOnOutlinedIcon from '@mui/icons-material/ToggleOnOutlined'
import PowerOutlinedIcon from '@mui/icons-material/PowerOutlined'
import ThermostatOutlinedIcon from '@mui/icons-material/ThermostatOutlined'
import SensorsOutlinedIcon from '@mui/icons-material/SensorsOutlined'
import HubOutlinedIcon from '@mui/icons-material/HubOutlined'
import BlindsOutlinedIcon from '@mui/icons-material/BlindsOutlined'
import LockOutlinedIcon from '@mui/icons-material/LockOutlined'
import AirOutlinedIcon from '@mui/icons-material/AirOutlined'
import BlurCircularOutlinedIcon from '@mui/icons-material/BlurCircularOutlined'
import LocalFireDepartmentOutlinedIcon from '@mui/icons-material/LocalFireDepartmentOutlined'
import GasMeterOutlinedIcon from '@mui/icons-material/GasMeterOutlined'
import PlumbingOutlinedIcon from '@mui/icons-material/PlumbingOutlined'
import CampaignOutlinedIcon from '@mui/icons-material/CampaignOutlined'
import NotificationsActiveOutlinedIcon from '@mui/icons-material/NotificationsActiveOutlined'
import WaterDropOutlinedIcon from '@mui/icons-material/WaterDropOutlined'
import WaterDamageOutlinedIcon from '@mui/icons-material/WaterDamageOutlined'
import CleaningServicesOutlinedIcon from '@mui/icons-material/CleaningServicesOutlined'
import SpeakerOutlinedIcon from '@mui/icons-material/SpeakerOutlined'
import ShieldOutlinedIcon from '@mui/icons-material/ShieldOutlined'
import DashboardCustomizeOutlinedIcon from '@mui/icons-material/DashboardCustomizeOutlined'
import DeviceUnknownOutlinedIcon from '@mui/icons-material/DeviceUnknownOutlined'
import SmartphoneOutlinedIcon from '@mui/icons-material/SmartphoneOutlined'
import VideocamOutlinedIcon from '@mui/icons-material/VideocamOutlined'
import EvStationOutlinedIcon from '@mui/icons-material/EvStationOutlined'
import KitchenOutlinedIcon from '@mui/icons-material/KitchenOutlined'
import type { DeviceCapabilityResponse } from '../../contracts/generated/devices'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'

export const DeviceCategory = {
  Unknown: 'Unknown',
  Light: 'Light',
  Switch: 'Switch',
  Outlet: 'Outlet',
  Sensor: 'Sensor',
  Climate: 'Climate',
  Coordinator: 'Coordinator',
  Cover: 'Cover',
  Lock: 'Lock',
  Fan: 'Fan',
  SmokeCoDetector: 'SmokeCoDetector',
  GasDetector: 'GasDetector',
  Valve: 'Valve',
  Siren: 'Siren',
  Humidifier: 'Humidifier',
  WaterHeater: 'WaterHeater',
  Vacuum: 'Vacuum',
  MediaPlayer: 'MediaPlayer',
  AlarmControlPanel: 'AlarmControlPanel',
  SceneController: 'SceneController',
  Camera: 'Camera',
  Chime: 'Chime',
  Appliance: 'Appliance',
  AirPurifier: 'AirPurifier',
  EvCharger: 'EvCharger',
  Presence: 'Presence',
} as const

export type DeviceCategoryKey = (typeof DeviceCategory)[keyof typeof DeviceCategory]

const presenceDeviceTypes = ['phone', 'car', 'wearable', 'gpstracker'] as const

const normalizedLookup: Record<string, DeviceCategoryKey> = {
  ...Object.fromEntries(Object.values(DeviceCategory).map((value) => [value.toLowerCase(), value])),
  ...Object.fromEntries(presenceDeviceTypes.map((value) => [value, DeviceCategory.Presence])),
}

export function normalizeDeviceCategory(value: string | null | undefined): DeviceCategoryKey | null {
  if (!value) return null
  return normalizedLookup[value.toLowerCase()] ?? null
}

export function presentedCategory(
  device: Pick<TypedDeviceSummary, 'deviceType' | 'basicTilePreferences'>,
): DeviceCategoryKey | null {
  const category = normalizeDeviceCategory(device.deviceType)
  const presentsAs = device.basicTilePreferences?.presentsAs
  if (presentsAs === 'light' && (category === DeviceCategory.Switch || category === DeviceCategory.Outlet)) return DeviceCategory.Light
  if (presentsAs === 'outlet' && category === DeviceCategory.Switch) return DeviceCategory.Outlet
  return category
}

function getCategoryLabel(key: string | null | undefined): string {
  switch (normalizeDeviceCategory(key)) {
    case DeviceCategory.Light:
      return 'Light'
    case DeviceCategory.Switch:
      return 'Switch'
    case DeviceCategory.Outlet:
      return 'Outlet'
    case DeviceCategory.Climate:
      return 'Climate'
    case DeviceCategory.Sensor:
      return 'Sensor'
    case DeviceCategory.Coordinator:
      return 'Coordinator'
    case DeviceCategory.Cover:
      return 'Cover'
    case DeviceCategory.Lock:
      return 'Lock'
    case DeviceCategory.Fan:
      return 'Fan'
    case DeviceCategory.SmokeCoDetector:
      return 'Smoke/CO Detector'
    case DeviceCategory.GasDetector:
      return 'Gas detector'
    case DeviceCategory.Valve:
      return 'Valve'
    case DeviceCategory.Siren:
      return 'Siren'
    case DeviceCategory.Humidifier:
      return 'Humidifier'
    case DeviceCategory.WaterHeater:
      return 'Water heater'
    case DeviceCategory.Vacuum:
      return 'Vacuum'
    case DeviceCategory.MediaPlayer:
      return 'Media player'
    case DeviceCategory.AlarmControlPanel:
      return 'Alarm panel'
    case DeviceCategory.SceneController:
      return 'Scene controller'
    case DeviceCategory.Camera:
      return 'Camera'
    case DeviceCategory.Chime:
      return 'Chime'
    case DeviceCategory.Appliance:
      return 'Appliance'
    case DeviceCategory.AirPurifier:
      return 'Air purifier'
    case DeviceCategory.EvCharger:
      return 'EV charger'
    case DeviceCategory.Presence:
      return 'Presence'
    default:
      return 'Unknown'
  }
}

export function getCategoryName(key: string | null | undefined): string {
  return getCategoryLabel(key)
}

const CATEGORY_ICONS: Record<DeviceCategoryKey, ComponentType<SvgIconProps>> = {
  [DeviceCategory.Light]: LightbulbOutlinedIcon,
  [DeviceCategory.Switch]: ToggleOnOutlinedIcon,
  [DeviceCategory.Outlet]: PowerOutlinedIcon,
  [DeviceCategory.Climate]: ThermostatOutlinedIcon,
  [DeviceCategory.Sensor]: SensorsOutlinedIcon,
  [DeviceCategory.Coordinator]: HubOutlinedIcon,
  [DeviceCategory.Cover]: BlindsOutlinedIcon,
  [DeviceCategory.Lock]: LockOutlinedIcon,
  [DeviceCategory.Fan]: AirOutlinedIcon,
  [DeviceCategory.SmokeCoDetector]: LocalFireDepartmentOutlinedIcon,
  [DeviceCategory.GasDetector]: GasMeterOutlinedIcon,
  [DeviceCategory.Valve]: PlumbingOutlinedIcon,
  [DeviceCategory.Siren]: CampaignOutlinedIcon,
  [DeviceCategory.Humidifier]: WaterDropOutlinedIcon,
  [DeviceCategory.WaterHeater]: WaterDamageOutlinedIcon,
  [DeviceCategory.Vacuum]: CleaningServicesOutlinedIcon,
  [DeviceCategory.MediaPlayer]: SpeakerOutlinedIcon,
  [DeviceCategory.AlarmControlPanel]: ShieldOutlinedIcon,
  [DeviceCategory.SceneController]: DashboardCustomizeOutlinedIcon,
  [DeviceCategory.Camera]: VideocamOutlinedIcon,
  [DeviceCategory.Chime]: NotificationsActiveOutlinedIcon,
  [DeviceCategory.Appliance]: KitchenOutlinedIcon,
  [DeviceCategory.AirPurifier]: BlurCircularOutlinedIcon,
  [DeviceCategory.EvCharger]: EvStationOutlinedIcon,
  [DeviceCategory.Presence]: SmartphoneOutlinedIcon,
  [DeviceCategory.Unknown]: DeviceUnknownOutlinedIcon,
}

export function getCategoryIcon(key: string | null | undefined, props?: SvgIconProps): ReactElement {
  const Icon = CATEGORY_ICONS[normalizeDeviceCategory(key) ?? DeviceCategory.Unknown] ?? DeviceUnknownOutlinedIcon
  return createElement(Icon, props)
}

export function resolveCapabilityLabel(capabilities: DeviceCapabilityResponse[], capabilityKey: string): string {
  const capability = capabilities.find((c) => c.capabilityKey === capabilityKey)
  if (!capability) return capabilityKey

  const sameNameCount = capabilities.filter((c) => c.displayName === capability.displayName).length
  if (sameNameCount > 1) {
    return `${capability.displayName} (${capability.capabilityKey})`
  }

  return capability.displayName
}
