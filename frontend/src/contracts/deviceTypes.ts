import type { CanonicalDeviceType, DeviceTypeToken } from './generated/devices'

export const DeviceTypes = {
  Light: 'Light',
  Switch: 'Switch',
  Outlet: 'Outlet',
  Sensor: 'Sensor',
  Climate: 'Climate',
  Cover: 'Cover',
  Lock: 'Lock',
  Fan: 'Fan',
  SmokeCoDetector: 'SmokeCoDetector',
  GasDetector: 'GasDetector',
  Valve: 'Valve',
  Coordinator: 'Coordinator',
  Siren: 'Siren',
  Humidifier: 'Humidifier',
  WaterHeater: 'WaterHeater',
  Vacuum: 'Vacuum',
  SceneController: 'SceneController',
  MediaPlayer: 'MediaPlayer',
  AlarmControlPanel: 'AlarmControlPanel',
  Camera: 'Camera',
  Chime: 'Chime',
  Appliance: 'Appliance',
  AirPurifier: 'AirPurifier',
  EvCharger: 'EvCharger',
  Unknown: 'Unknown',
} as const satisfies { readonly [K in DeviceTypeToken | 'Unknown']: K }

export type DeviceType = CanonicalDeviceType

export const DEVICE_TYPE_VALUES: readonly DeviceType[] = Object.values(DeviceTypes)

export const USER_FACING_DEVICE_TYPES: readonly DeviceType[] = [
  DeviceTypes.Light,
  DeviceTypes.Switch,
  DeviceTypes.Outlet,
  DeviceTypes.Sensor,
  DeviceTypes.Climate,
  DeviceTypes.Cover,
  DeviceTypes.Lock,
  DeviceTypes.Fan,
  DeviceTypes.SmokeCoDetector,
  DeviceTypes.GasDetector,
  DeviceTypes.Valve,
  DeviceTypes.Siren,
  DeviceTypes.Humidifier,
  DeviceTypes.WaterHeater,
  DeviceTypes.Vacuum,
  DeviceTypes.SceneController,
  DeviceTypes.MediaPlayer,
  DeviceTypes.AlarmControlPanel,
  DeviceTypes.Camera,
  DeviceTypes.Chime,
  DeviceTypes.Appliance,
  DeviceTypes.AirPurifier,
  DeviceTypes.EvCharger,
]
