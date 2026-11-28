import { describe, it, expect } from 'vitest'
import {
  CapabilityKind,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { CanonicalColorModel } from '../../../contracts/generated/devices'
import {
  buildCapabilityModel,
  canonicalCapabilityChoices,
  describeChannelLabels,
  expandChannelCapabilities,
  getCapability,
  numberValue,
  toggleValue,
  colorValue,
  formatCanonicalUnit,
  formatCanonicalToken,
  type CanonicalCapabilitySource,
} from './capabilityRendering'

function source(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null> | null | undefined,
): CanonicalCapabilitySource {
  return {
    availabilityDescriptor: { capabilities },
    canonicalState,
  }
}

const brightnessCap: CapabilityAvailability = {
  key: 'light.brightness',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Brightness',
  unit: 'percent',
  min: 0,
  max: 100,
  step: 1,
}

const colorTempCap: CapabilityAvailability = {
  key: 'light.colorTemperature',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Color Temperature',
  unit: 'kelvin',
  min: 2200,
  max: 6500,
  step: 100,
}

const isOnCap: CapabilityAvailability = {
  key: 'light.isOn',
  kind: CapabilityKind.Toggle,
  controllable: true,
  label: 'On',
}

describe('buildCapabilityModel (zip semantics)', () => {
  it('zips descriptor domain (min/max/step/unit) with the canonical value looked up by key', () => {
    const model = buildCapabilityModel(
      source([colorTempCap], { 'light.colorTemperature': { kind: CapabilityKind.Number, number: 4000 } }),
    )
    const entry = getCapability(model, 'light.colorTemperature')
    expect(entry).toBeDefined()
    expect(entry?.min).toBe(2200)
    expect(entry?.max).toBe(6500)
    expect(entry?.step).toBe(100)
    expect(entry?.unit).toBe('kelvin')
    expect(entry?.controllable).toBe(true)
    expect(entry?.label).toBe('Color Temperature')
    expect(numberValue(entry)).toBe(4000)
  })

  it('marks a capability PRESENT even when its canonical value is null (off) — the null-presence fix', () => {
    const model = buildCapabilityModel(source([brightnessCap], { 'light.brightness': null }))
    const entry = getCapability(model, 'light.brightness')
    expect(entry).toBeDefined()
    expect(entry?.value).toBeNull()
    expect(numberValue(entry)).toBeNull()
  })

  it('marks a capability PRESENT even when the key is missing from the canonical-state map', () => {
    const model = buildCapabilityModel(source([brightnessCap], {}))
    const entry = getCapability(model, 'light.brightness')
    expect(entry).toBeDefined()
    expect(entry?.value).toBeNull()
  })

  it('returns undefined from getCapability for a key NOT in the descriptor (absence = render nothing)', () => {
    const model = buildCapabilityModel(
      source([isOnCap], { 'light.isOn': { kind: CapabilityKind.Toggle, toggle: true } }),
    )
    expect(getCapability(model, 'light.colorTemperature')).toBeUndefined()
  })

  it('extracts the toggle value for a Toggle capability', () => {
    const model = buildCapabilityModel(
      source([isOnCap], { 'light.isOn': { kind: CapabilityKind.Toggle, toggle: true } }),
    )
    expect(toggleValue(getCapability(model, 'light.isOn'))).toBe(true)
  })

  it('extracts the color value for a Color capability', () => {
    const colorCap: CapabilityAvailability = {
      key: 'light.color',
      kind: CapabilityKind.Color,
      controllable: true,
      label: 'Color',
    }
    const model = buildCapabilityModel(
      source([colorCap], {
        'light.color': {
          kind: CapabilityKind.Color,
          color: { red: 10, green: 20, blue: 30, model: CanonicalColorModel.Rgb },
        },
      }),
    )
    expect(colorValue(getCapability(model, 'light.color'))).toEqual({
      red: 10,
      green: 20,
      blue: 30,
      model: CanonicalColorModel.Rgb,
    })
  })

  it('does NOT cross-read a value whose kind disagrees with the descriptor (defensive → null)', () => {
    const model = buildCapabilityModel(
      source([brightnessCap], {
        'light.brightness': { kind: CapabilityKind.Toggle, toggle: true } as CanonicalCapabilityStateValue,
      }),
    )
    expect(getCapability(model, 'light.brightness')?.value).toBeNull()
  })
})

describe('buildCapabilityModel (presence from the descriptor)', () => {
  it('builds the model from the descriptor when canonicalState is null (values null, not a null model)', () => {
    const model = buildCapabilityModel(source([brightnessCap], null))
    expect(model).not.toBeNull()
    const entry = getCapability(model, 'light.brightness')
    expect(entry).toBeDefined()
    expect(entry?.value).toBeNull()
  })

  it('builds the model from the descriptor when canonicalState is absent (undefined)', () => {
    const model = buildCapabilityModel({ availabilityDescriptor: { capabilities: [brightnessCap] } })
    expect(model).not.toBeNull()
    expect(getCapability(model, 'light.brightness')).toBeDefined()
  })

  it('returns an EMPTY map (not null) when canonical state is present but the descriptor is empty', () => {
    const model = buildCapabilityModel(source([], {}))
    expect(model).not.toBeNull()
    expect(model?.size).toBe(0)
  })

  it('returns null ONLY when there is neither a descriptor capability nor any canonical state', () => {
    expect(buildCapabilityModel(source([], null))).toBeNull()
    expect(buildCapabilityModel({})).toBeNull()
  })

  it('getCapability on a null model returns undefined (no crash on the fallback path)', () => {
    expect(getCapability(null, 'light.brightness')).toBeUndefined()
  })
})

describe('formatCanonicalUnit', () => {
  it('maps the fixed canonical units to their display symbols', () => {
    expect(formatCanonicalUnit('kelvin')).toBe('K')
    expect(formatCanonicalUnit('percent')).toBe('%')
    expect(formatCanonicalUnit('celsius')).toBe('°C')
    expect(formatCanonicalUnit('watt_hour')).toBe('Wh')
    expect(formatCanonicalUnit('volt')).toBe('V')
    expect(formatCanonicalUnit('ampere')).toBe('A')
    expect(formatCanonicalUnit('watt')).toBe('W')
    expect(formatCanonicalUnit('lux')).toBe('lx')
  })

  it('maps the air-quality / environment sensor units to compact symbols (no raw snake_case overflow)', () => {
    expect(formatCanonicalUnit('microgram_per_cubic_meter')).toBe('µg/m³')
    expect(formatCanonicalUnit('decibel')).toBe('dB')
    expect(formatCanonicalUnit('ppm')).toBe('ppm')
    expect(formatCanonicalUnit('parts_per_million')).toBe('ppm')
  })

  it('renders AQI / UV indices unitless (index → empty symbol → the number alone)', () => {
    expect(formatCanonicalUnit('index')).toBe('')
    expect(formatCanonicalUnit('lqi')).toBe('')
    expect(formatCanonicalUnit('count')).toBe('')
  })

  it('falls back to the raw token for an unknown unit', () => {
    expect(formatCanonicalUnit('furlong')).toBe('furlong')
  })

  it('returns empty string for null/empty', () => {
    expect(formatCanonicalUnit(null)).toBe('')
    expect(formatCanonicalUnit(undefined)).toBe('')
    expect(formatCanonicalUnit('')).toBe('')
  })

  it('never returns the literal "mired" for the colour-temperature unit', () => {
    expect(formatCanonicalUnit('kelvin')).not.toContain('mired')
  })
})

describe('formatCanonicalToken', () => {
  it('uses bespoke labels for well-known multi-word tokens', () => {
    expect(formatCanonicalToken('system_off')).toBe('Off')
    expect(formatCanonicalToken('fan_only')).toBe('Fan only')
  })

  it('title-cases a snake_case fallback (first word capitalised, rest lower)', () => {
    expect(formatCanonicalToken('heat')).toBe('Heat')
    expect(formatCanonicalToken('cool_down')).toBe('Cool down')
  })

  it('humanises the cryptic TRV weekly-schedule tokens (climate.week)', () => {
    expect(formatCanonicalToken('weekdays_weekend')).toBe('Weekdays & weekend')
    expect(formatCanonicalToken('six_one')).toBe('6 + 1 day')
    expect(formatCanonicalToken('every_day')).toBe('Every day')
    expect(formatCanonicalToken('per_day')).toBe('Per day')
  })

  it('humanises the colour-temperature colour-mode token (en-US)', () => {
    expect(formatCanonicalToken('color_temp')).toBe('Color temperature')
  })

  it('returns empty string for null/empty', () => {
    expect(formatCanonicalToken(null)).toBe('')
    expect(formatCanonicalToken('')).toBe('')
  })
})

describe('canonicalCapabilityChoices', () => {
  const capabilities: CapabilityAvailability[] = [
    { key: 'outlet.power.power', kind: CapabilityKind.Number, controllable: false, label: 'Power' },
    {
      key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels',
      channels: [{ number: 1, sourceId: 'one', label: 'Left', controllable: true }],
    },
  ]

  it('offers the per-gang member key in place of the channel group', () => {
    expect(canonicalCapabilityChoices(capabilities)).toEqual([
      { key: 'outlet.power.power', label: 'Power' },
      { key: 'outlet.channels[1].isOn', label: 'Channel: Left' },
    ])
  })

  it('narrows to the kind the consumer needs, gangs included', () => {
    expect(canonicalCapabilityChoices(capabilities, [CapabilityKind.Toggle]).map((c) => c.key)).toEqual(['outlet.channels[1].isOn'])
    expect(canonicalCapabilityChoices(capabilities, [CapabilityKind.Number]).map((c) => c.key)).toEqual(['outlet.power.power'])
  })

  it('offers every kind in the set, in descriptor order', () => {
    expect(canonicalCapabilityChoices(capabilities, [CapabilityKind.Toggle, CapabilityKind.Number]).map((c) => c.key))
      .toEqual(['outlet.power.power', 'outlet.channels[1].isOn'])
  })
})

describe('expandChannelCapabilities (DDM #71)', () => {
  it('passes non-Channel capabilities through untouched', () => {
    const caps: CapabilityAvailability[] = [
      { key: 'light.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'On' },
    ]
    expect(expandChannelCapabilities(caps)).toEqual(caps)
  })

  it('expands a 1-BASED 2-gang outlet into per-gang Toggle keys and drops the group entry', () => {
    const out = expandChannelCapabilities(
      [{
        key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels',
        channels: [{ number: 1, sourceId: 'one', label: 'State', controllable: true }, { number: 2, sourceId: 'two', label: 'State', controllable: true }],
      }],
    )
    expect(out.map((c) => c.key)).toEqual(['outlet.channels[1].isOn', 'outlet.channels[2].isOn'])
    expect(out.every((c) => c.kind === CapabilityKind.Toggle)).toBe(true)
    expect(out.some((c) => c.key === 'outlet.channels')).toBe(false)
  })

  it('suffixes a POSITION ordinal when gangs share a label (the real 2-gang outlet)', () => {
    const out = expandChannelCapabilities(
      [{
        key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels',
        channels: [{ number: 1, sourceId: 'one', label: 'State', controllable: true }, { number: 2, sourceId: 'two', label: 'State', controllable: true }],
      }],
    )
    expect(out.map((c) => c.label)).toEqual(['Channel 1', 'Channel 2'])
  })

  it('leaves distinct gang labels untouched', () => {
    const out = expandChannelCapabilities(
      [{
        key: 'switch.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels',
        channels: [{ number: 0, sourceId: 'spots', label: 'Spotlights', controllable: true }, { number: 1, sourceId: 'counter', label: 'Counter', controllable: true }],
      }],
    )
    expect(out.map((c) => c.label)).toEqual(['Spotlights', 'Counter'])
  })

  it('expands non-controllable channel labels for read pickers', () => {
    const out = expandChannelCapabilities(
      [{
        key: 'switch.channels', kind: CapabilityKind.Channel, controllable: false, label: 'Channels',
        channels: [{ number: 0, sourceId: 'a', label: 'A', controllable: false }, { number: 1, sourceId: 'b', label: 'B', controllable: false }],
      }],
    )
    expect(out.map((capability) => capability.key)).toEqual([
      'switch.channels[0].isOn',
      'switch.channels[1].isOn',
    ])
    expect(out.map((capability) => capability.controllable)).toEqual([false, false])
    expect(out.filter((capability) => capability.controllable)).toEqual([])
  })

  it('does not expand channels when the descriptor has no declarations', () => {
    const out = expandChannelCapabilities(
      [{ key: 'switch.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels' }],
    )
    expect(out).toEqual([])
  })

  it('uses channelLabels when channels is absent or empty', () => {
    const labels = [{ index: 3, label: 'Labelled' }]
    for (const channels of [undefined, []] as const) {
      const out = expandChannelCapabilities([{
        key: 'switch.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels', channels, channelLabels: labels,
      }])
      expect(out.map((capability) => [capability.key, capability.label])).toEqual([['switch.channels[3].isOn', 'Labelled']])
    }
  })

  it('uses channel declarations instead of channel labels when both are present', () => {
    const out = expandChannelCapabilities([{
      key: 'switch.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels',
      channels: [{ number: 2, label: 'Declared', controllable: true }],
      channelLabels: [{ index: 8, label: 'Stale' }],
    }])
    expect(out.map((capability) => [capability.key, capability.label])).toEqual([['switch.channels[2].isOn', 'Declared']])
  })

  it('expands declared channels when their state has not arrived', () => {
    const out = expandChannelCapabilities(
      [{
        key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Outlets',
        channels: [{ number: 0, sourceId: 'button1', label: 'Button 1', controllable: true }, { number: 1, sourceId: 'button2', label: 'Button 2', controllable: true }],
      }],
    )
    expect(out.map((capability) => capability.key)).toEqual([
      'outlet.channels[0].isOn',
      'outlet.channels[1].isOn',
    ])
  })

  it('renders descriptor declarations before canonical state exists', () => {
    const out = expandChannelCapabilities(
      [{
        key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels',
        channels: [{ number: 1, sourceId: 'one', label: 'State', controllable: true }],
      }],
    )
    expect(out.map((capability) => capability.key)).toEqual(['outlet.channels[1].isOn'])
  })

  it('keeps descriptor channel membership when one state key is absent', () => {
    const out = expandChannelCapabilities(
      [{
        key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels',
        channels: [{ number: 1, sourceId: 'one', label: 'State', controllable: true }, { number: 2, sourceId: 'two', label: 'State', controllable: true }],
      }],
    )
    expect(out.map((c) => c.key)).toEqual(['outlet.channels[1].isOn', 'outlet.channels[2].isOn'])
    expect(out.map((c) => c.label)).toEqual(['Channel 1', 'Channel 2'])
  })

  it('expands every declared channel and preserves per-channel controllability for picker filtering', () => {
    const out = expandChannelCapabilities(
      [{
        key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Outlets',
        channels: [
          { number: 9, sourceId: 'north', label: 'North', controllable: true },
          { number: 3, sourceId: 'south', label: 'South', controllable: false },
        ],
      }],
    )
    expect(out.map((c) => c.key)).toEqual(['outlet.channels[9].isOn', 'outlet.channels[3].isOn'])
    expect(out.map((c) => c.label)).toEqual(['North', 'South'])
    expect(out.map((c) => c.controllable)).toEqual([true, false])
  })

  it('does not offer stateless scene-controller buttons as on/off picker entries', () => {
    const out = expandChannelCapabilities(
      [{
        key: 'scenecontroller.channels', kind: CapabilityKind.Channel, controllable: false, label: 'Buttons',
        channels: [
          { number: 4, sourceId: 'top', label: 'Top', controllable: false },
          { number: 8, sourceId: 'bottom', label: 'Bottom', controllable: false },
        ],
      }],
    )
    expect(out).toEqual([])
  })

  it('keeps distinct labels and disambiguates repeated labels', () => {
    const distinct = expandChannelCapabilities(
      [{
        key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Outlets',
        channels: [{ number: 0, sourceId: 'living', label: 'Living room', controllable: true }, { number: 1, sourceId: 'kitchen', label: 'Kitchen', controllable: true }],
      }],
    )
    expect(distinct.map((c) => c.label)).toEqual(['Living room', 'Kitchen'])

    const shared = expandChannelCapabilities(
      [{
        key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Outlets',
        channels: [{ number: 0, sourceId: 'one', label: 'State', controllable: true }, { number: 1, sourceId: 'two', label: 'State', controllable: true }],
      }],
    )
    expect(shared.map((c) => c.label)).toEqual(['Channel 1', 'Channel 2'])
  })
})

describe('describeChannelLabels', () => {
  it('names a blank or generic label as the fallback and keeps a device-supplied name', () => {
    expect(describeChannelLabels([{ label: 'Lampki balkon' }, { label: '' }, { label: 'State' }])).toEqual([
      { label: 'Lampki balkon', isFallback: false },
      { label: 'Channel 2', isFallback: true },
      { label: 'Channel 3', isFallback: true },
    ])
  })

  it('reads a generic label with a position token as unlabelled and numbers by position, not by the token', () => {
    const labels = describeChannelLabels([{ label: 'state_l2' }, { label: 'State L1' }, { label: 'State' }, { label: 'Espresso' }])

    expect(labels.map((l) => l.label)).toEqual(['Channel 1', 'Channel 2', 'Channel 3', 'Espresso'])
    expect(labels.map((l) => l.isFallback)).toEqual([true, true, true, false])
  })

  it('keeps a name a person plausibly typed, even one shaped like a generic channel', () => {
    expect(describeChannelLabels([{ label: 'Switch 3' }, { label: 'Channel 7' }, { label: 'Gang 2 hallway' }]).map((l) => l.label)).toEqual([
      'Switch 3', 'Channel 7', 'Gang 2 hallway',
    ])
  })

  it('numbers by position and leaves repeated real names as the device gave them, qualified', () => {
    expect(describeChannelLabels([{ label: 'Lamp' }, { label: 'Lamp' }]).map((l) => l.label)).toEqual(['Lamp 1', 'Lamp 2'])
  })
})
