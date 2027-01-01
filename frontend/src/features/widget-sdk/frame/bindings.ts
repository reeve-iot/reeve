import type { FrameSdkVersion } from './messages'

export interface FrameBinding {
  name: string
  type: string
}

const DEVICE_ID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

function isDeviceId(value: unknown): value is string {
  return typeof value === 'string' && DEVICE_ID.test(value)
}

function boundValues(binding: FrameBinding, value: unknown): unknown[] {
  switch (binding.type) {
    case 'Device':
      return [value]
    case 'DeviceList':
      return Array.isArray(value) ? value : []
    default:
      return []
  }
}

export function boundDeviceIds(
  bindings: readonly FrameBinding[],
  config: Readonly<Record<string, unknown>>,
): string[] {
  return [...new Set(bindings.flatMap((binding) => boundValues(binding, config[binding.name]).filter(isDeviceId)))]
}

export function frameSdkVersion(declared: unknown): FrameSdkVersion | null {
  switch (declared) {
    case undefined:
    case 1:
      return 1
    case 2:
      return 2
    default:
      return null
  }
}
