import type { TypedDeviceDetail, TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import type { DeviceRef, DeviceValue } from './frame'

export type { DeviceRef }
export type RoomDevicesRef = { kind: 'roomDevices'; roomId: string }
export type RoomsRef = { kind: 'rooms' }
export type HelperRef = { kind: 'helper'; id: string }
export type ScenesRef = { kind: 'scenes' }
export type HomeRef = { kind: 'home' }
export type CameraMotionRef = { kind: 'cameraMotion'; deviceId: string }

export type Ref = DeviceRef | RoomDevicesRef | RoomsRef | HelperRef | ScenesRef | HomeRef | CameraMotionRef

export interface DeviceView {
  id: string
  name: string
  roomId: string | null
  roomName: string | null
  type: string
  availability: TypedDeviceSummary['availability']
  freshness: TypedDeviceSummary['freshness']
  silent: boolean
  canControl: boolean
  descriptor: NonNullable<TypedDeviceSummary['availabilityDescriptor']> | null
  values: Readonly<Record<string, DeviceValue>>
}

export interface HostDeviceView extends DeviceView {
  silenceKnown: boolean
  model: TypedDeviceDetail & { silent: boolean }
}

export interface RoomDeviceView extends DeviceView {
  model: TypedDeviceSummary
  declaredKeys: readonly string[] | null
}

export interface HelperView {
  id: string
  name: string
  displayName: string | null
  valueJson: string
  canChange: boolean
  settings: { min?: number; max?: number; step?: number; unit?: string; defaultIncrement?: number }
}

export interface RoomView {
  id: string
  name: string
}

export interface SceneView {
  id: string
  name: string
  icon: string | null
  color: string | null
  isEnabled: boolean
  deviceIds: readonly string[]
}

export interface HomeView {
  timeZone: string | null
  currency: string | null
}

export interface CameraMotionView {
  active: boolean
}

export interface HostViews {
  device: HostDeviceView
  roomDevices: RoomDeviceView[]
  rooms: RoomView[]
  helper: HelperView
  scenes: SceneView[]
  home: HomeView
  cameraMotion: CameraMotionView
}

export type ViewOf<R extends Ref> = HostViews[R['kind']]
