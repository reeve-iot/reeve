import type { DeviceCommandValue } from '../../../contracts/capabilityAvailability'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import { CapabilityGroup } from './CapabilityGroup'
import { canonicalCommandForEntry } from './canonicalCommandForEntry'
import type { CapabilityModel, CapabilityModelEntry } from './capabilityRendering'
import {
  EnumChipGroupControl,
  EnumSelectControl,
  NumberSliderControl,
  ReadOnlyCapabilityRow,
  TextConfigControl,
  ToggleConfigControl,
  TokenSetChipsControl,
} from './ConfigCapabilityControls'

interface CapabilityControlProps {
  entry: CapabilityModelEntry | undefined
  canControl: boolean
  onSend: (values: DeviceCommandValue[], options?: { onError?: () => void }) => void
  fallbackLabel?: string
  trueLabel?: string
  falseLabel?: string
  disabledReason?: string | null
}

export function CapabilityControl({
  entry,
  canControl,
  onSend,
  fallbackLabel,
  trueLabel,
  falseLabel,
  disabledReason = null,
}: CapabilityControlProps) {
  if (entry === undefined) return null

  const label = fallbackLabel ?? entry.key
  const send = (value: boolean | number | string | string[], options?: { onError?: () => void }) => {
    const command = canonicalCommandForEntry(entry, value)
    if (command !== null) onSend([command], options)
  }

  if (!(entry.controllable ?? true)) {
    return <ReadOnlyCapabilityRow entry={entry} fallbackLabel={label} trueLabel={trueLabel} falseLabel={falseLabel} />
  }

  switch (entry.kind) {
    case CapabilityKind.Toggle:
      return (
        <ToggleConfigControl
          entry={entry}
          canControl={canControl}
          onToggle={(current) => send(!current)}
          fallbackLabel={label}
          disabledReason={disabledReason}
        />
      )
    case CapabilityKind.Number:
      return (
        <NumberSliderControl
          entry={entry}
          canControl={canControl}
          onCommit={send}
          fallbackLabel={label}
          disabledReason={disabledReason}
        />
      )
    case CapabilityKind.Enum:
      if ((entry.allowedTokens ?? []).length === 0) {
        return <ReadOnlyCapabilityRow entry={entry} fallbackLabel={label} />
      }
      return (
        <EnumChipGroupControl
          entry={entry}
          canControl={canControl}
          onChange={send}
          fallbackLabel={label}
          disabledReason={disabledReason}
        />
      )
    case CapabilityKind.OpenEnum:
      if ((entry.allowedTokens ?? []).length === 0) {
        return (
          <TextConfigControl
            entry={entry}
            canControl={canControl}
            onCommit={send}
            fallbackLabel={label}
            disabledReason={disabledReason}
          />
        )
      }
      return (
        <EnumSelectControl
          entry={entry}
          canControl={canControl}
          onChange={send}
          fallbackLabel={label}
          disabledReason={disabledReason}
        />
      )
    case CapabilityKind.Text:
      return (
        <TextConfigControl
          entry={entry}
          canControl={canControl}
          onCommit={send}
          fallbackLabel={label}
          disabledReason={disabledReason}
        />
      )
    case CapabilityKind.TokenSet:
      return (
        <TokenSetChipsControl
          entry={entry}
          canControl={canControl}
          onChange={send}
          fallbackLabel={label}
          disabledReason={disabledReason}
        />
      )
    default:
      return <ReadOnlyCapabilityRow entry={entry} fallbackLabel={label} />
  }
}

interface GenericCapabilityControlsProps {
  model: CapabilityModel | null
  skipKeys: ReadonlySet<string>
  canControl: boolean
  onSend: (values: DeviceCommandValue[], options?: { onError?: () => void }) => void
  title?: string
}

export function GenericCapabilityControls({
  model,
  skipKeys,
  canControl,
  onSend,
  title = 'Other',
}: GenericCapabilityControlsProps) {
  const leftovers = [...(model?.values() ?? [])].filter((entry) => !skipKeys.has(entry.key))

  return (
    <CapabilityGroup title={title} entries={leftovers}>
      {leftovers.map((entry) => (
        <CapabilityControl key={entry.key} entry={entry} canControl={canControl} onSend={onSend} />
      ))}
    </CapabilityGroup>
  )
}
