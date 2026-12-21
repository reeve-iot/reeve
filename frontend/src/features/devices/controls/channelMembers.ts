import { CapabilityKind, type CapabilityAvailability } from '../../../contracts/capabilityAvailability'
import { canonicalChannelMembers, type CanonicalCapabilityDescriptor } from '../../../contracts/generated/canonicalDevices'
import type { ChannelDeclaration, ChannelMemberDeclaration } from '../../../contracts/generated/devices'

export const IS_ON_MEMBER = 'isOn'

export const CHANNEL_MEMBER_LABEL_SEPARATOR = ' · '

export function channelLabelOfMember(label: string): string {
  const at = label.indexOf(CHANNEL_MEMBER_LABEL_SEPARATOR)
  return at < 0 ? label : label.slice(0, at)
}

type ChannelCapability = Extract<CapabilityAvailability, { kind: typeof CapabilityKind.Channel }>

const memberCatalogue = new Map<string, CanonicalCapabilityDescriptor>(
  Object.values(canonicalChannelMembers)
    .flat()
    .map((descriptor: CanonicalCapabilityDescriptor) => [descriptor.key, descriptor]),
)

export function channelMemberKey(root: string, number: number, member: string): string {
  return `${root}[${number}].${member}`
}

export function catalogueEntryForMember(root: string, member: string): CanonicalCapabilityDescriptor | undefined {
  return memberCatalogue.get(`${root}[].${member}`)
}

function narrowedMin(declared: number | null | undefined, catalogue: number | undefined): number | undefined {
  if (declared == null) return catalogue
  return catalogue === undefined ? declared : Math.max(declared, catalogue)
}

function narrowedMax(declared: number | null | undefined, catalogue: number | undefined): number | undefined {
  if (declared == null) return catalogue
  return catalogue === undefined ? declared : Math.min(declared, catalogue)
}

interface MemberSource {
  member: string
  controllable: boolean
  declaration: ChannelMemberDeclaration | undefined
}

function memberSources(channel: Pick<ChannelDeclaration, 'controllable' | 'members'>): MemberSource[] {
  if (channel.members == null) {
    return [{ member: IS_ON_MEMBER, controllable: channel.controllable, declaration: undefined }]
  }
  return channel.members.map((declaration) => ({
    member: declaration.member,
    controllable: declaration.controllable,
    declaration,
  }))
}

function availabilityFor(
  root: string,
  number: number,
  source: MemberSource,
  capabilityControllable: boolean,
): CapabilityAvailability | null {
  const catalogue = catalogueEntryForMember(root, source.member)
  if (catalogue === undefined) return null
  const base = {
    key: channelMemberKey(root, number, source.member),
    controllable: capabilityControllable && source.controllable,
    label: catalogue.label,
    isCritical: false,
  }
  switch (catalogue.kind) {
    case CapabilityKind.Toggle:
      return { ...base, kind: CapabilityKind.Toggle }
    case CapabilityKind.Number:
      return {
        ...base,
        kind: CapabilityKind.Number,
        unit: catalogue.unit,
        min: narrowedMin(source.declaration?.min, catalogue.min),
        max: narrowedMax(source.declaration?.max, catalogue.max),
        step: source.declaration?.step ?? undefined,
      }
    case CapabilityKind.Enum:
    case CapabilityKind.OpenEnum:
      return {
        ...base,
        kind: catalogue.kind,
        allowedTokens: source.declaration?.allowedTokens ?? (catalogue.allowedTokens === undefined ? undefined : [...catalogue.allowedTokens]),
      }
    case CapabilityKind.Text:
      return { ...base, kind: CapabilityKind.Text }
    default:
      return null
  }
}

export function channelMemberAvailability(
  capability: ChannelCapability,
  channel: Pick<ChannelDeclaration, 'number' | 'controllable' | 'members'>,
): CapabilityAvailability[] {
  return memberSources(channel)
    .map((source) => availabilityFor(capability.key, channel.number, source, capability.controllable))
    .filter((entry): entry is CapabilityAvailability => entry !== null)
}
