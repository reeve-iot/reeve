import type { SceneActivationResponse } from '../../../lib/api'
import type { CanonicalDeviceCommandRequest, DeviceCommandValue } from '../../../contracts/capabilityAvailability'
import type { DeviceCommandResponse } from '../../../contracts/generated/devices'

type DeviceCommandForm =
  | { form: 'typed'; deviceType: CanonicalDeviceCommandRequest['deviceType']; values: DeviceCommandValue[] }
  | { form: 'byValue'; values: Record<string, unknown> }
  | { form: 'raw'; properties: Record<string, unknown> }

export interface DeviceCommandBatchItem {
  deviceId: string
  deviceType: CanonicalDeviceCommandRequest['deviceType']
  values: DeviceCommandValue[]
}

export type Action =
  | ({ kind: 'deviceCommand'; deviceId: string } & DeviceCommandForm)
  | { kind: 'deviceCommands'; commands: readonly DeviceCommandBatchItem[] }
  | { kind: 'setHelper'; helperId: string; valueJson: string }
  | { kind: 'incrementHelper'; helperId: string; delta: number }
  | { kind: 'activateScene'; sceneId: string }

interface Results {
  deviceCommand: DeviceCommandResponse
  deviceCommands: void
  setHelper: void
  incrementHelper: void
  activateScene: SceneActivationResponse
}

export type ResultOf<A extends Action> = Results[A['kind']]
