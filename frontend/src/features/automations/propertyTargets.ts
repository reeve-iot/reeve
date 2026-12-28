import { formatPortTerm, parsePortTerm } from '@reeve-iot/workflow-core'
import { CapabilityKind, type CapabilityAvailability } from '../../contracts/capabilityAvailability'
import { canonicalCapabilityCatalog, canonicalChannelMembers } from '../../contracts/generated/canonicalDevices'
import { DeviceTypes, type DeviceType } from '../../contracts/deviceTypes'
import { canonicalCapabilityChoices, expandChannelCapabilities, isPairedCommandKey } from '../devices/controls/capabilityRendering'

export const PROPERTY_ARGUMENTS = ['Boolean', 'Number', 'String', 'Collection<String>'] as const
export type PropertyArgument = (typeof PROPERTY_ARGUMENTS)[number]

export interface ChannelAtom {
  name: string
  deviceType: DeviceType
  path: string
}

export const CHANNEL_ATOMS: readonly ChannelAtom[] = [
  { name: 'OutletChannel', deviceType: DeviceTypes.Outlet, path: 'outlet' },
  { name: 'SwitchChannel', deviceType: DeviceTypes.Switch, path: 'switch' },
]

export function channelAtomOfTerm(term: string): ChannelAtom | null {
  const name = term.endsWith('?') ? term.slice(0, -1) : term
  return CHANNEL_ATOMS.find((atom) => atom.name === name) ?? null
}

export const SET_PROPERTY_BLOCK_ID = 'SetProperty'
export const GET_PROPERTY_BLOCK_ID = 'GetProperty'
export const ADJUST_PROPERTY_BLOCK_ID = 'AdjustProperty'
export const WAIT_FOR_PROPERTY_BLOCK_ID = 'WaitForProperty'

const PROPERTY_BLOCK_IDS: ReadonlySet<string> = new Set([
  SET_PROPERTY_BLOCK_ID, GET_PROPERTY_BLOCK_ID, WAIT_FOR_PROPERTY_BLOCK_ID, ADJUST_PROPERTY_BLOCK_ID,
])

const WRITING_PROPERTY_BLOCK_IDS: ReadonlySet<string> = new Set([SET_PROPERTY_BLOCK_ID, ADJUST_PROPERTY_BLOCK_ID])

export function writesProperty(blockTypeId: string): boolean {
  return WRITING_PROPERTY_BLOCK_IDS.has(blockTypeId)
}

export function fixedPropertyArgumentOfBlock(blockTypeId: string): PropertyArgument | undefined {
  return blockTypeId === ADJUST_PROPERTY_BLOCK_ID ? 'Number' : undefined
}

export function isPropertyBlock(blockTypeId: string): boolean {
  return PROPERTY_BLOCK_IDS.has(blockTypeId)
}

export function propertyArgumentOfKind(kind: CapabilityKind): PropertyArgument | null {
  switch (kind) {
    case CapabilityKind.Toggle:
      return 'Boolean'
    case CapabilityKind.Number:
      return 'Number'
    case CapabilityKind.Enum:
    case CapabilityKind.Text:
    case CapabilityKind.OpenEnum:
      return 'String'
    case CapabilityKind.TokenSet:
      return 'Collection<String>'
    default:
      return null
  }
}

const ARGUMENT_IN_WORDS: Record<PropertyArgument, string> = {
  Boolean: 'an on/off value',
  Number: 'a number',
  String: 'a text',
  'Collection<String>': 'a list of texts',
}

export function argumentInWords(argument: string): string {
  return ARGUMENT_IN_WORDS[argument as PropertyArgument] ?? argument
}

export function propertyTerm(argument: PropertyArgument): string {
  return `Property<${argument}>`
}

export function propertyArgumentOfTerm(term: string): PropertyArgument | null {
  if (channelAtomOfTerm(term) !== null) return 'Boolean'
  const parsed = parsePortTerm(term)
  if (!parsed.ok || parsed.term.kind !== 'constructor' || parsed.term.name !== 'Property') return null
  const argument = formatPortTerm(parsed.term.argument)
  return PROPERTY_ARGUMENTS.find((candidate) => candidate === argument) ?? null
}

export type PropertyRef = {
  deviceId: string
  key: string
}

export function readPropertyRef(value: unknown): PropertyRef | null {
  if (value === null || typeof value !== 'object' || Array.isArray(value)) return null
  if (Object.keys(value).length !== 2) return null
  const { deviceId, key } = value as Record<string, unknown>
  return typeof deviceId === 'string' && typeof key === 'string' ? { deviceId, key } : null
}

export function isCompletePropertyRef(value: unknown): boolean {
  const ref = readPropertyRef(value)
  return ref !== null && ref.deviceId.trim() !== '' && ref.key.trim() !== ''
}

export interface PropertyChoice {
  key: string
  label: string
  argument: PropertyArgument
}

export interface PropertyKeyEntry {
  kind: CapabilityKind
  argument: PropertyArgument
}

const CATALOGUE: ReadonlyMap<string, { type: string; kind: CapabilityKind }> = new Map(
  Object.entries(canonicalCapabilityCatalog).flatMap(([type, entries]) =>
    entries.map((entry) => [entry.key, { type, kind: entry.kind as CapabilityKind }] as const)),
)

const CHANNEL_MEMBER = /^(.+)\.channels\[(0|[1-9]\d*)\]\.([A-Za-z]+)$/

export function resolvePropertyKey(key: string): PropertyKeyEntry | null {
  const listed = CATALOGUE.get(key)
  if (listed !== undefined) {
    const argument = propertyArgumentOfKind(listed.kind)
    return argument === null ? null : { kind: listed.kind, argument }
  }
  const member = CHANNEL_MEMBER.exec(key)
  const channels = member === null ? undefined : CATALOGUE.get(`${member[1]}.channels`)
  if (member === null || channels?.kind !== CapabilityKind.Channel || channels.type === 'SceneController') return null
  const members: readonly { key: string; kind: string }[] = canonicalChannelMembers[channels.type as keyof typeof canonicalChannelMembers] ?? []
  const declared = members.find((candidate) => candidate.key === `${member[1]}.channels[].${member[3]}`)
  const argument = declared === undefined ? null : propertyArgumentOfKind(declared.kind as CapabilityKind)
  return declared === undefined || argument === null ? null : { kind: declared.kind as CapabilityKind, argument }
}

export function propertyChoices(
  capabilities: readonly CapabilityAvailability[],
  { argument = null, controllableOnly = false, channelPath = null }:
    { argument?: string | null; controllableOnly?: boolean; channelPath?: string | null } = {},
): PropertyChoice[] {
  return capabilities.flatMap((capability) => {
    const labelled = canonicalCapabilityChoices([capability])
    return expandChannelCapabilities([capability]).flatMap((member, position) => {
      const given = resolvePropertyKey(member.key)?.argument ?? null
      if (given === null || (argument !== null && given !== argument) || (controllableOnly && (!member.controllable || isPairedCommandKey(member.key)))) return []
      if (channelPath !== null && CHANNEL_MEMBER.exec(member.key)?.[1] !== channelPath) return []
      return [{ key: member.key, label: labelled[position]?.label ?? member.label, argument: given }]
    })
  })
}
