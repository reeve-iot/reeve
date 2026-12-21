import { describe, expect, it } from 'vitest'
import { CapabilityKind, type CapabilityAvailability } from '../../../contracts/capabilityAvailability'
import { buildChannelMemberViews, buildCapabilityModel, expandChannelCapabilities, getCapability } from './capabilityRendering'
import { channelMemberAvailability } from './channelMembers'

type ChannelCapability = Extract<CapabilityAvailability, { kind: typeof CapabilityKind.Channel }>

function channelsCap(key: string, channels: NonNullable<ChannelCapability['channels']>, controllable = true): ChannelCapability {
  return { key, kind: CapabilityKind.Channel, controllable, label: 'Channels', isCritical: false, channels }
}

describe('channel members', () => {
  it('gives a channel without a member list exactly its on/off member, controlled by the channel', () => {
    const cap = channelsCap('outlet.channels', [{ number: 2, label: 'Lamp', controllable: false }])

    const members = channelMemberAvailability(cap, cap.channels![0])

    expect(members.map((member) => member.key)).toEqual(['outlet.channels[2].isOn'])
    expect(members[0].controllable).toBe(false)
  })

  it('gives a channel with a member list those members only, each with its own control flag', () => {
    const cap = channelsCap('outlet.channels', [
      {
        number: 0,
        label: 'Lamp',
        controllable: true,
        members: [
          { member: 'isOn', controllable: true },
          { member: 'brightness', controllable: false },
        ],
      },
    ])

    const members = channelMemberAvailability(cap, cap.channels![0])

    expect(members.map((member) => [member.key, member.controllable])).toEqual([
      ['outlet.channels[0].isOn', true],
      ['outlet.channels[0].brightness', false],
    ])
  })

  it('narrows the catalogue range to the range the channel declares and never widens it', () => {
    const cap = channelsCap('outlet.channels', [
      { number: 0, label: 'A', controllable: true, members: [{ member: 'brightness', controllable: true, min: 10, max: 250, step: 5 }] },
    ])

    const [brightness] = channelMemberAvailability(cap, cap.channels![0])

    expect(brightness).toMatchObject({ kind: CapabilityKind.Number, min: 10, max: 100, step: 5, unit: 'percent' })
  })

  it('skips a member the catalogue does not know', () => {
    const cap = channelsCap('appliance.channels', [
      { number: 1, label: 'Zone', controllable: true, members: [{ member: 'mode', controllable: true }, { member: 'isOn', controllable: false }] },
    ])

    expect(channelMemberAvailability(cap, cap.channels![0]).map((member) => member.key)).toEqual(['appliance.channels[1].isOn'])
  })

  it('builds channel views from the declaration and the reported state, without assuming channel numbers start at zero', () => {
    const cap = channelsCap('appliance.channels', [
      {
        number: 3,
        label: 'Fridge',
        controllable: true,
        members: [
          { member: 'targetTemperature', controllable: true, min: 2, max: 8, step: 0.5 },
          { member: 'currentTemperature', controllable: false },
        ],
      },
    ])
    const model = buildCapabilityModel({
      availabilityDescriptor: { capabilities: [cap] },
      canonicalState: {
        'appliance.channels[3].currentTemperature': { kind: CapabilityKind.Number, number: 3.8 },
      },
    })

    const [view] = buildChannelMemberViews(getCapability(model, 'appliance.channels'), {
      'appliance.channels[3].currentTemperature': { kind: CapabilityKind.Number, number: 3.8 },
    })

    expect(view.number).toBe(3)
    expect(view.label).toBe('Fridge')
    expect([...view.members.keys()]).toEqual(['targetTemperature', 'currentTemperature'])
    expect(view.members.get('targetTemperature')).toMatchObject({ min: 2, max: 8, step: 0.5, controllable: true })
    expect(view.members.get('currentTemperature')?.value).toEqual({ kind: CapabilityKind.Number, number: 3.8 })
  })

  it('expands a channel list into one capability per declared member for pickers and tiles', () => {
    const cap = channelsCap('outlet.channels', [
      { number: 0, label: 'Lamp', controllable: true, members: [{ member: 'isOn', controllable: true }, { member: 'brightness', controllable: true }] },
      { number: 1, label: 'Fan', controllable: true },
    ])

    const expanded = expandChannelCapabilities([cap])

    expect(expanded.map((entry) => [entry.key, entry.label])).toEqual([
      ['outlet.channels[0].isOn', 'Lamp'],
      ['outlet.channels[0].brightness', 'Lamp · Brightness'],
      ['outlet.channels[1].isOn', 'Fan'],
    ])
  })
})
