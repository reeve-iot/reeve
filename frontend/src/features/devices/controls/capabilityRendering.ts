import {
  CapabilityKind,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { type CanonicalColorValue, type ChannelDeclaration } from '../../../contracts/generated/devices'
import type { TypedLightDevice } from '../../../contracts/typedDeviceContracts'
import { canonicalCapabilityCatalog } from '../../../contracts/generated/canonicalDevices'
import { formatEnumLabel } from '../../../lib/enumLabel'
import { CHANNEL_FALLBACK_LABEL, isUnlabelledChannel } from '../../../lib/fallbackNames'
import { formatCanonicalUnit, formatNumber } from '../../../lib/formatNumber'
import { CHANNEL_MEMBER_LABEL_SEPARATOR, channelMemberAvailability } from './channelMembers'

const catalogNumberDomain = new Map<string, { min?: number; max?: number }>()
for (const descriptors of Object.values(canonicalCapabilityCatalog)) {
  for (const descriptor of descriptors) {
    const min = 'min' in descriptor ? descriptor.min : undefined
    const max = 'max' in descriptor ? descriptor.max : undefined
    if (min != null || max != null) catalogNumberDomain.set(descriptor.key, { min, max })
  }
}

function effectiveNumberDomain(
  key: string,
  min: number | null,
  max: number | null,
): { min: number | null; max: number | null } {
  const catalog = catalogNumberDomain.get(key)
  if (catalog === undefined) return { min, max }
  return {
    min: min != null && catalog.min != null ? Math.max(min, catalog.min) : (min ?? catalog.min ?? null),
    max: max != null && catalog.max != null ? Math.min(max, catalog.max) : (max ?? catalog.max ?? null),
  }
}

export interface CanonicalCapabilitySource {
  availabilityDescriptor?: {
    capabilities: CapabilityAvailability[]
  } | null
  canonicalState?: Record<string, CanonicalCapabilityStateValue | null> | null
}

export interface CapabilityModelEntry {
  key: string
  kind: CapabilityKind
  controllable: boolean
  label: string
  value: CanonicalCapabilityValue | null
  min?: number | null
  max?: number | null
  step?: number | null
  unit?: string | null
  allowedTokens?: string[] | null
  channels?: ChannelDeclaration[] | null
  channelLabels?: { index: number; label: string }[] | null
}

export type CanonicalCapabilityValue =
  | { kind: typeof CapabilityKind.Toggle; toggle: boolean | null }
  | { kind: typeof CapabilityKind.Number; number: number | null }
  | { kind: typeof CapabilityKind.Enum; text: string | null }
  | { kind: typeof CapabilityKind.OpenEnum; text: string | null }
  | { kind: typeof CapabilityKind.Text; text: string | null }
  | { kind: typeof CapabilityKind.TokenSet; tokens: string[] | null }
  | { kind: typeof CapabilityKind.Color; color: CanonicalColorValue | null }

export type CapabilityModel = Map<string, CapabilityModelEntry>

function extractValue(
  kind: CapabilityKind,
  state: CanonicalCapabilityStateValue | null | undefined,
): CanonicalCapabilityValue | null {
  if (state?.kind !== kind) return null
  switch (state.kind) {
    case CapabilityKind.Toggle:
      return { kind: CapabilityKind.Toggle, toggle: state.toggle ?? null }
    case CapabilityKind.Number:
      return { kind: CapabilityKind.Number, number: state.number ?? null }
    case CapabilityKind.Enum:
      return { kind: CapabilityKind.Enum, text: state.text ?? null }
    case CapabilityKind.OpenEnum:
      return { kind: CapabilityKind.OpenEnum, text: state.text ?? null }
    case CapabilityKind.Text:
      return { kind: CapabilityKind.Text, text: state.text ?? null }
    case CapabilityKind.TokenSet:
      return { kind: CapabilityKind.TokenSet, tokens: state.tokens ?? null }
    case CapabilityKind.Color:
      return { kind: CapabilityKind.Color, color: state.color ?? null }
    default:
      return null
  }
}

function zipEntry(
  cap: CapabilityAvailability,
  state: CanonicalCapabilityStateValue | null | undefined,
): CapabilityModelEntry {
  const base = {
    key: cap.key,
    kind: cap.kind,
    controllable: cap.controllable,
    label: cap.label,
    value: extractValue(cap.kind, state),
  }
  if (cap.kind === CapabilityKind.Number) {
    const domain = effectiveNumberDomain(cap.key, cap.min ?? null, cap.max ?? null)
    return { ...base, min: domain.min, max: domain.max, step: cap.step ?? null, unit: cap.unit ?? null }
  }
  if (
    cap.kind === CapabilityKind.Enum ||
    cap.kind === CapabilityKind.OpenEnum ||
    cap.kind === CapabilityKind.TokenSet
  ) {
    return { ...base, allowedTokens: cap.allowedTokens ?? null }
  }
  if (cap.kind === CapabilityKind.Channel) {
    return { ...base, channels: cap.channels ?? null, channelLabels: cap.channelLabels ?? null }
  }
  return base
}

export function buildCapabilityModel(device: CanonicalCapabilitySource): CapabilityModel | null {
  const canonicalState = device.canonicalState
  const capabilities = device.availabilityDescriptor?.capabilities ?? []
  if (capabilities.length === 0 && canonicalState == null) return null

  const model: CapabilityModel = new Map()
  for (const cap of capabilities) {
    model.set(cap.key, zipEntry(cap, canonicalState?.[cap.key]))
  }
  return model
}

export function getCapability(
  model: CapabilityModel | null,
  key: string,
): CapabilityModelEntry | undefined {
  return model?.get(key)
}

export interface CanonicalChannel {
  index: number
  label: string
  controllable: boolean
  isOn: boolean
}

export function getCanonicalChannels(
  entry: CapabilityModelEntry | undefined,
  canonicalState: Record<string, CanonicalCapabilityStateValue | null> | null | undefined,
): CanonicalChannel[] {
  if (entry === undefined) return []
  const root = entry.key

  const readIsOn = (index: number): boolean => {
    const v = canonicalState?.[`${root}[${index}].isOn`]
    return v?.kind === CapabilityKind.Toggle ? (v.toggle ?? false) : false
  }

  if (entry.kind === CapabilityKind.Channel) {
    const declarations = entry.channels?.length
      ? entry.channels.map((channel) => ({ number: channel.number, label: channel.label, controllable: channel.controllable }))
      : entry.channelLabels?.map(
          (channel) => ({ number: channel.index, label: channel.label, controllable: entry.controllable }),
        ) ?? []
    return declarations
      .map((channel) => ({ index: channel.number, label: channel.label, controllable: channel.controllable, isOn: readIsOn(channel.number) }))
  }
  return []
}

export function getDeclaredCanonicalChannels(
  capability: Extract<CapabilityAvailability, { kind: typeof CapabilityKind.Channel }>,
): CanonicalChannel[] {
  return getCanonicalChannels({
    key: capability.key,
    kind: capability.kind,
    controllable: capability.controllable,
    label: capability.label,
    value: null,
    channels: capability.channels ?? null,
    channelLabels: capability.channelLabels ?? null,
  }, null)
}

const PAIRED_COMMAND_KEYS: ReadonlySet<string> = new Set(['waterheater.boost', 'waterheater.boostDuration'])

export function isPairedCommandKey(key: string): boolean {
  return PAIRED_COMMAND_KEYS.has(key)
}

export function expandChannelCapabilities(
  capabilities: readonly CapabilityAvailability[],
): CapabilityAvailability[] {
  return capabilities.flatMap<CapabilityAvailability>((cap) => {
    if (cap.kind !== CapabilityKind.Channel) return [cap]
    if (cap.key === 'scenecontroller.channels') return []

    const declared = getDeclaredCanonicalChannels(cap)
    const labels = resolveChannelLabels(declared)

    return declared.flatMap((gang, position) =>
      channelMemberAvailability(cap, { number: gang.index, controllable: gang.controllable, members: membersDeclaredFor(cap, gang.index) }).map(
        (member) => ({
          ...member,
          label: member.key.endsWith('.isOn') ? labels[position] : `${labels[position]}${CHANNEL_MEMBER_LABEL_SEPARATOR}${member.label}`,
          isCritical: cap.isCritical,
        }),
      ),
    )
  })
}

function membersDeclaredFor(
  capability: Extract<CapabilityAvailability, { kind: typeof CapabilityKind.Channel }>,
  number: number,
): ChannelDeclaration['members'] {
  return capability.channels?.find((channel) => channel.number === number)?.members
}

export interface ChannelMemberView {
  number: number
  label: string
  isFallback: boolean
  members: Map<string, CapabilityModelEntry>
}

export function buildChannelMemberViews(
  entry: CapabilityModelEntry | undefined,
  canonicalState: Record<string, CanonicalCapabilityStateValue | null> | null | undefined,
): ChannelMemberView[] {
  if (entry === undefined || entry.kind !== CapabilityKind.Channel) return []
  const capability: Extract<CapabilityAvailability, { kind: typeof CapabilityKind.Channel }> = {
    key: entry.key,
    kind: CapabilityKind.Channel,
    controllable: entry.controllable,
    label: entry.label,
    isCritical: false,
    channels: entry.channels ?? null,
    channelLabels: entry.channelLabels ?? null,
  }
  const gangs = getDeclaredCanonicalChannels(capability)
  const labels = describeChannelLabels(gangs)
  return gangs.map((gang, position) => ({
    number: gang.index,
    label: labels[position].label,
    isFallback: labels[position].isFallback,
    members: new Map(
      channelMemberAvailability(capability, {
        number: gang.index,
        controllable: gang.controllable,
        members: membersDeclaredFor(capability, gang.index),
      }).map((availability) => [
        availability.key.slice(availability.key.lastIndexOf('.') + 1),
        zipEntry(availability, canonicalState?.[availability.key]),
      ]),
    ),
  }))
}

export interface CanonicalCapabilityChoice {
  key: string
  label: string
}

export function canonicalCapabilityChoices(
  capabilities: readonly CapabilityAvailability[],
  kinds?: readonly CapabilityKind[],
): CanonicalCapabilityChoice[] {
  return capabilities.flatMap((capability) => {
    const isGroup = capability.kind === CapabilityKind.Channel
    return expandChannelCapabilities([capability])
      .filter((c) => kinds === undefined || kinds.includes(c.kind))
      .map((c) => ({ key: c.key, label: isGroup && !/^channel\b/i.test(c.label) ? `Channel: ${c.label}` : c.label }))
  })
}

export const UNLISTED_CAPABILITY_NOTE = "Not one of this device's current capabilities. Pick one to replace it."

export function isUnlistedCapabilityKey(
  saved: string,
  choices: readonly CanonicalCapabilityChoice[] | readonly { key: string }[],
  descriptorCapabilities: readonly CapabilityAvailability[] = [],
): boolean {
  return saved !== '' && !choices.some((c) => c.key === saved) && !descriptorCapabilities.some((c) => c.key === saved)
}

export interface ResolvedChannelLabel {
  label: string
  isFallback: boolean
}

export function describeChannelLabels(gangs: readonly { label: string }[]): ResolvedChannelLabel[] {
  const labelCounts = new Map<string, number>()
  for (const gang of gangs) labelCounts.set(gang.label, (labelCounts.get(gang.label) ?? 0) + 1)

  return gangs.map((gang, position) => {
    const isFallback = isUnlabelledChannel(gang.label)
    const needsOrdinal = isFallback || (labelCounts.get(gang.label) ?? 0) > 1
    const base = isFallback ? CHANNEL_FALLBACK_LABEL : gang.label
    return { label: needsOrdinal ? `${base} ${position + 1}` : base, isFallback }
  })
}

export function resolveChannelLabels(gangs: readonly { label: string }[]): string[] {
  return describeChannelLabels(gangs).map((resolved) => resolved.label)
}

export { formatCanonicalUnit, isMappedCanonicalUnit, formatNumber as formatCanonicalNumber } from '../../../lib/formatNumber'

export const formatCanonicalToken = formatEnumLabel

export const LightCapabilityKeys = {
  isOn: 'light.isOn',
  brightness: 'light.brightness',
  colorTemperature: 'light.colorTemperature',
  color: 'light.color',
  effect: 'light.effect',
  transition: 'light.transition',
  colorMode: 'light.colorMode',
  effectSpeed: 'light.effectSpeed',
  musicMode: 'light.musicMode',
  musicEffect: 'light.musicEffect',
} as const

export function textValue(entry: CapabilityModelEntry | undefined): string | null {
  if (entry?.value?.kind === CapabilityKind.Text || entry?.value?.kind === CapabilityKind.OpenEnum) return entry.value.text
  return null
}

export function numberValue(entry: CapabilityModelEntry | undefined): number | null {
  if (entry?.value?.kind === CapabilityKind.Number) return entry.value.number
  return null
}

export function toggleValue(entry: CapabilityModelEntry | undefined): boolean | null {
  if (entry?.value?.kind === CapabilityKind.Toggle) return entry.value.toggle
  return null
}

export function colorValue(entry: CapabilityModelEntry | undefined): CanonicalColorValue | null {
  if (entry?.value?.kind === CapabilityKind.Color) return entry.value.color
  return null
}

export function hasNumberBounds(entry: CapabilityModelEntry | undefined): boolean {
  return entry?.min != null && entry?.max != null && entry.max > entry.min
}

function formatToggleCapability(toggle: boolean | null, trueLabel: string, falseLabel: string): string {
  if (toggle == null) return '—'
  return toggle ? trueLabel : falseLabel
}

function formatTextCapability(text: string | null, format: (text: string) => string): string {
  return text == null || text === '' ? '—' : format(text)
}

function formatTokenSetCapability(tokens: string[] | null): string {
  if (tokens == null) return '—'
  return tokens.length === 0 ? 'All' : tokens.join(', ')
}

export function formatCapabilityValue(
  entry: CapabilityModelEntry,
  trueLabel = 'On',
  falseLabel = 'Off',
): string {
  const value = entry.value
  if (value == null) return '—'
  switch (value.kind) {
    case CapabilityKind.Toggle:
      return formatToggleCapability(value.toggle, trueLabel, falseLabel)
    case CapabilityKind.Number:
      return value.number == null ? '—' : formatNumber(value.number, entry.unit)
    case CapabilityKind.Enum:
      return formatTextCapability(value.text, formatCanonicalToken)
    case CapabilityKind.OpenEnum:
    case CapabilityKind.Text:
      return formatTextCapability(value.text, (text) => text)
    case CapabilityKind.TokenSet:
      return formatTokenSetCapability(value.tokens)
    default:
      return '—'
  }
}

export function isControllable(canControl: boolean, entry: CapabilityModelEntry | undefined): boolean {
  return canControl && (entry?.controllable ?? true)
}

export interface NumberSetting {
  value: number | null
  min: number
  max: number
  step: number | undefined
  unit: string
  can: boolean
}

export function numberSetting(
  entry: CapabilityModelEntry | undefined,
  canControl: boolean,
  defaults: { min: number; max: number; step?: number; unit: string },
): NumberSetting {
  return {
    value: numberValue(entry),
    min: entry?.min ?? defaults.min,
    max: entry?.max ?? defaults.max,
    step: entry?.step ?? defaults.step,
    unit: formatCanonicalUnit(entry?.unit) || defaults.unit,
    can: isControllable(canControl, entry),
  }
}

export function buildLightCapabilityModel(device: TypedLightDevice): CapabilityModel | null {
  return buildCapabilityModel(device)
}

const ENERGY_UNITS: ReadonlySet<string> = new Set(['watt_hour', 'kilowatt_hour'])

export function isEnergyCounter(entry: CapabilityModelEntry): boolean {
  return entry.kind === CapabilityKind.Number && entry.unit != null && ENERGY_UNITS.has(entry.unit)
}
