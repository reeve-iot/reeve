import { CapabilityKind } from '../../contracts/capabilityAvailability'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'

export const DIAL_ROTATED = 'dial.rotated'

export type RotationFilter = 'exclude' | 'latestPerButton'

export type ChannelLabelSource = Pick<TypedDeviceSummary, 'availabilityDescriptor'>

export function declaredChannelLabel(device: ChannelLabelSource | undefined, index: number): string | undefined {
  const declared = device?.availabilityDescriptor?.capabilities.find((capability) => capability.key === 'scenecontroller.channels')
  const label = declared?.kind === CapabilityKind.Channel ? declared.channels?.find((channel) => channel.number === index)?.label : undefined
  return label !== undefined && label !== null && label.trim() !== '' ? label : undefined
}

export function channelName(device: ChannelLabelSource | undefined, index: number, fallback: 'Button' | 'Dial'): string {
  return declaredChannelLabel(device, index) ?? `${fallback} ${index + 1}`
}

export function signedSteps(steps: number): string {
  return steps > 0 ? `+${steps}` : String(steps)
}
