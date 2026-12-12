import { CapabilityKind, deviceCommandValueSchema, type CapabilityAvailability, type DeviceCommandValue } from '../../../contracts/capabilityAvailability'
import { formatEnumLabel } from '../../../lib/enumLabel'
import { channelFallbackName, genericChannelToken, type AreaLabels } from '../../../lib/fallbackNames'
import { formatNumber } from '../../../lib/formatNumber'
import { getDeclaredCanonicalChannels, resolveChannelLabels } from '../controls/capabilityRendering'
import { getCategoryName } from '../deviceCategory'
import { areaTextFor, VACUUM_SELECTED_AREAS_KEY } from '../areaNames'

export interface CommandKeyInfo {
  label: string
  unit?: string | null
  tokens?: readonly string[] | null
  isChannel?: boolean
}

const CHANNEL_TOGGLE_KEY = /^(.+)\.channels\[(\d+)\]\.isOn$/

const MAX_INLINE_TEXT = 40

export function buildCommandKeyInfo(capabilities: readonly CapabilityAvailability[] | null | undefined): Map<string, CommandKeyInfo> {
  const info = new Map<string, CommandKeyInfo>()
  for (const capability of capabilities ?? []) {
    if (capability.kind === CapabilityKind.Channel) {
      const declared = getDeclaredCanonicalChannels(capability)
      const labels = resolveChannelLabels(declared)
      declared.forEach((channel, position) => {
        info.set(`${capability.key}[${channel.index}].isOn`, { label: labels[position] })
        const sourceId = capability.channels?.find((declaration) => declaration.number === channel.index)?.sourceId
        if (sourceId) info.set(sourceId, { label: labels[position], isChannel: true })
      })
    } else {
      info.set(capability.key, {
        label: capability.label,
        unit: capability.kind === CapabilityKind.Number ? capability.unit : null,
        tokens: capability.kind === CapabilityKind.TokenSet ? capability.allowedTokens : null,
      })
    }
  }
  return info
}

export function listsAreas(info: ReadonlyMap<string, CommandKeyInfo>): boolean {
  return info.has(VACUUM_SELECTED_AREAS_KEY)
}

function lastSegment(key: string): string {
  return key.slice(key.lastIndexOf('.') + 1)
}

function keyLabel(key: string, info: ReadonlyMap<string, CommandKeyInfo>): string {
  const known = info.get(key)?.label
  if (known !== undefined && known.trim() !== '') return known
  const channel = CHANNEL_TOGGLE_KEY.exec(key)
  if (channel !== null) return channelFallbackName(Number(channel[2]) + 1)
  const token = genericChannelToken(lastSegment(key))
  if (token !== null) return channelFallbackName(token)
  return formatEnumLabel(lastSegment(key))
}

const COMMAND_PAST: Record<string, string> = {
  start: 'started',
  stop: 'stopped',
  pause: 'paused',
  resume: 'resumed',
  play: 'started playing',
  next: 'skipped to the next track',
  previous: 'went back to the previous track',
  open: 'opened',
  close: 'closed',
  lock: 'locked',
  unlock: 'unlocked',
  locate: 'located',
  return_to_base: 'returned to base',
  toggle: 'toggled',
}

function isCommandKey(key: string): boolean {
  return lastSegment(key).toLowerCase() === 'command'
}

function describeCommandVerb(key: string, token: string): string {
  const past = COMMAND_PAST[token.toLowerCase()]
  const prefix = key.includes('.') ? key.split('.')[0] : ''
  const subject = prefix === '' ? '' : deviceKindName(prefix)
  if (past === undefined) return `Sent ${formatEnumLabel(token).toLowerCase()} command`
  return subject === '' ? past.charAt(0).toUpperCase() + past.slice(1) : `${subject} ${past}`
}

function deviceKindName(prefix: string): string {
  const name = getCategoryName(prefix)
  return name === 'Unknown' ? formatEnumLabel(prefix) : name
}

function describeToggle(key: string, on: boolean, info: ReadonlyMap<string, CommandKeyInfo>): string {
  const state = on ? 'on' : 'off'
  const subject = lastSegment(key) === 'isOn' && !CHANNEL_TOGGLE_KEY.test(key) ? deviceKindName(key.split('.')[0]) : keyLabel(key, info)
  return `${subject} turned ${state}`
}

function describeText(label: string, text: string): string {
  const documentLike = /^\s*[[{]/.test(text) || text.length > MAX_INLINE_TEXT
  return documentLike ? `${label} updated` : `${label} set to ${text}`
}

function hex(channel: number): string {
  return Math.max(0, Math.min(255, Math.round(channel))).toString(16).padStart(2, '0').toUpperCase()
}

function areaName(key: string, token: string, info: ReadonlyMap<string, CommandKeyInfo>, labels?: AreaLabels): string {
  return areaTextFor(key, token, info.get(VACUUM_SELECTED_AREAS_KEY)?.tokens, labels)
}

type CommandInfo = ReadonlyMap<string, CommandKeyInfo>

function describeCanonicalToggle(value: DeviceCommandValue, label: string, info: CommandInfo): string {
  return value.boolValue === undefined ? `${label} changed` : describeToggle(value.key, value.boolValue, info)
}

function describeCanonicalNumber(value: DeviceCommandValue, label: string, info: CommandInfo): string {
  return value.numberValue === undefined
    ? `${label} changed`
    : `${label} set to ${formatNumber(value.numberValue, info.get(value.key)?.unit)}`
}

function describeCanonicalEnum(value: DeviceCommandValue, label: string): string {
  if (value.tokenValue === undefined) return `${label} changed`
  return isCommandKey(value.key) ? describeCommandVerb(value.key, value.tokenValue) : `${label} set to ${formatEnumLabel(value.tokenValue)}`
}

function describeCanonicalText(value: DeviceCommandValue, label: string, info: CommandInfo, labels?: AreaLabels): string {
  return value.textValue === undefined ? `${label} changed` : describeText(label, areaName(value.key, value.textValue, info, labels))
}

function describeCanonicalTokenSet(value: DeviceCommandValue, label: string, info: CommandInfo, labels?: AreaLabels): string {
  if (value.tokensValue === undefined) return `${label} changed`
  return `${label} set to ${value.tokensValue.length === 0 ? 'all' : value.tokensValue.map((token) => areaName(value.key, token, info, labels)).join(', ')}`
}

function describeCanonicalColor(value: DeviceCommandValue, label: string): string {
  const color = value.colorValue
  return color === undefined ? `${label} changed` : `${label} set to #${hex(color.red)}${hex(color.green)}${hex(color.blue)}`
}

function describeCanonicalValue(value: DeviceCommandValue, info: CommandInfo, labels?: AreaLabels): string {
  const label = keyLabel(value.key, info)
  switch (value.kind) {
    case CapabilityKind.Toggle:
      return describeCanonicalToggle(value, label, info)
    case CapabilityKind.Number:
      return describeCanonicalNumber(value, label, info)
    case CapabilityKind.Enum:
      return describeCanonicalEnum(value, label)
    case CapabilityKind.OpenEnum:
    case CapabilityKind.Text:
      return describeCanonicalText(value, label, info, labels)
    case CapabilityKind.TokenSet:
      return describeCanonicalTokenSet(value, label, info, labels)
    case CapabilityKind.Color:
      return describeCanonicalColor(value, label)
    default:
      return `${label} changed`
  }
}

function describeRawChannelToggle(key: string, on: boolean, info: ReadonlyMap<string, CommandKeyInfo>): string {
  const named = info.get(key)?.isChannel === true || genericChannelToken(lastSegment(key)) !== null
  return named || lastSegment(key) !== 'state' ? describeToggle(key, on, info) : `Turned ${on ? 'on' : 'off'}`
}

function describeRawProperty(key: string, value: unknown, info: ReadonlyMap<string, CommandKeyInfo>): string {
  const label = keyLabel(key, info)
  if (typeof value === 'boolean') return describeRawChannelToggle(key, value, info)
  if (typeof value === 'number') return `${label} set to ${formatNumber(value, info.get(key)?.unit)}`
  if (typeof value === 'string') {
    if (isCommandKey(key)) return describeCommandVerb(key, value)
    const state = value.toLowerCase()
    const channelKey = lastSegment(key) === 'state' || genericChannelToken(lastSegment(key)) !== null || info.get(key)?.isChannel === true
    if (channelKey && (state === 'on' || state === 'off')) return describeRawChannelToggle(key, state === 'on', info)
    return describeText(label, value)
  }
  return `${label} changed`
}

function describeEntries(payloadJson: string | null, info: ReadonlyMap<string, CommandKeyInfo>, labels?: AreaLabels): string[] {
  if (!payloadJson) return []
  let payload: unknown
  try {
    payload = JSON.parse(payloadJson)
  } catch {
    return []
  }
  if (Array.isArray(payload)) {
    return payload.flatMap((item) => {
      const present = item !== null && typeof item === 'object' ? Object.fromEntries(Object.entries(item).filter(([, v]) => v !== null)) : item
      const parsed = deviceCommandValueSchema.safeParse(present)
      return parsed.success ? [describeCanonicalValue(parsed.data, info, labels)] : []
    })
  }
  if (payload !== null && typeof payload === 'object') {
    return Object.entries(payload).map(([key, value]) => describeRawProperty(key, value, info))
  }
  return []
}

export function describeCommand(
  command: { commandName: string; payloadJson: string | null },
  info: ReadonlyMap<string, CommandKeyInfo> = new Map(),
  areaLabels?: AreaLabels,
): string {
  const entries = describeEntries(command.payloadJson, info, areaLabels)
  if (entries.length > 0) return entries.join(', ')
  if (command.commandName === 'composite') return 'Several settings changed'
  return `${keyLabel(command.commandName, info)} changed`
}
