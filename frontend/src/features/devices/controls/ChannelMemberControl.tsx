import { CapabilityKind, type DeviceCommandValue } from '../../../contracts/capabilityAvailability'
import { canonicalCommandForEntry } from './canonicalCommandForEntry'
import type { CapabilityModelEntry } from './capabilityRendering'
import { EnumChipGroupControl } from './ConfigCapabilityControls'
import { CapabilityControl } from './GenericCapabilityControls'
import { IS_ON_MEMBER } from './channelMembers'

interface ChannelMemberControlProps {
  member: string
  entry: CapabilityModelEntry
  canControl: boolean
  onSend: (values: DeviceCommandValue[]) => void
}

const MEMBER_LABELS: Readonly<Record<string, string>> = {
  [IS_ON_MEMBER]: 'Power',
}

function hasTokens(entry: CapabilityModelEntry): boolean {
  return (entry.kind === CapabilityKind.Enum || entry.kind === CapabilityKind.OpenEnum) && (entry.allowedTokens ?? []).length > 0
}

export function ChannelMemberControl({ member, entry, canControl, onSend }: ChannelMemberControlProps) {
  const labelled = MEMBER_LABELS[member] === undefined ? entry : { ...entry, label: MEMBER_LABELS[member] }
  if (hasTokens(labelled) && labelled.controllable) {
    return (
      <EnumChipGroupControl
        entry={labelled}
        canControl={canControl}
        fallbackLabel={labelled.label}
        onChange={(token) => {
          const command = canonicalCommandForEntry(labelled, token)
          if (command !== null) onSend([command])
        }}
      />
    )
  }
  return <CapabilityControl entry={labelled} canControl={canControl} onSend={onSend} fallbackLabel={labelled.label} />
}
