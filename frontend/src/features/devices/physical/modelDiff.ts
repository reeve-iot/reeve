import type { DeviceModelDelta, DeviceModelEvent } from '../../../contracts/deviceModelEventContracts'

const FAILURE_REASONS: Record<string, string> = {
  'not-supported': 'This source’s plugin cannot re-describe devices.',
  unreachable: 'The device could not be reached.',
  'no-owner': 'No Reeve replica held the device’s connection before the deadline.',
  timeout: 'The plugin gave no answer before the deadline.',
  'plugin-not-running': 'The source’s plugin is not running.',
  'invalid-options': 'The plugin rejected the request options.',
  'plugin-error': 'The plugin failed while describing the device.',
  'unknown-result': 'The plugin answered in a way this version of Reeve does not understand.',
  'invalid-descriptor': 'The plugin described a different device or an invalid model.',
  'apply-failed': 'The new model could not be saved.',
  'registration-failed': 'The new model could not be registered.',
  'handler-failed': 'The re-discovery handler failed.',
  'relay-unavailable': 'The replica that holds the device’s connection could not be reached.',
}

export function describeFailureReason(reason: string | null | undefined): string {
  if (!reason) return 'Re-discovery failed.'
  return FAILURE_REASONS[reason] ?? `Re-discovery failed (${reason}).`
}

const DELTA_TEXT: Record<string, string> = {
  'channel-added': 'Channel added',
  'channel-removed': 'Channel removed',
  'channel-renumbered': 'Channel renumbered',
  'channel-identity-changed': 'Channel identity changed',
  'channel-label-changed': 'Channel label changed',
  'channel-controllability-changed': 'Channel controllability changed',
  'capability-added': 'Capability added',
  'capability-removed': 'Capability removed',
  'capability-kind-changed': 'Capability kind changed',
  'capability-controllability-changed': 'Capability controllability changed',
  'capability-label-changed': 'Capability label changed',
  'value-domain-changed': 'Value range changed',
  'option-metadata-changed': 'Option details changed',
  'criticality-changed': 'Criticality changed',
  'device-type-changed': 'Device type changed',
  'device-type-assigned': 'Device type assigned',
  'option-added': 'Option added',
  'option-removed': 'Option removed',
  'allowed-tokens-cleared': 'Allowed values cleared',
  'allowed-tokens-restricted': 'Allowed values restricted',
}

export function describeDelta(delta: DeviceModelDelta): string {
  const text = DELTA_TEXT[delta.kind] ?? 'Other model change'
  const target = delta.key ? ` · ${delta.key}` : ''
  const moved = delta.oldNumber != null && delta.newNumber != null
    ? ` (${delta.oldNumber} → ${delta.newNumber})`
    : delta.oldNumber != null
      ? ` (was ${delta.oldNumber})`
      : delta.newNumber != null
        ? ` (${delta.newNumber})`
        : ''
  return `${text}${target}${moved}`
}

export function describeRenumber(entry: DeviceModelEvent['renumberMap'][number]): string {
  return entry.newNumber == null
    ? `${entry.capabilityKey}: channel ${entry.oldNumber} no longer exists`
    : `${entry.capabilityKey}: channel ${entry.oldNumber} is now channel ${entry.newNumber}`
}
