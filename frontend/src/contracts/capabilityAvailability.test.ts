import { describe, it, expect } from 'vitest'
import {
  CapabilityKind,
  CanonicalDeviceType,
  capabilityAvailabilityDescriptorSchema,
  canonicalCapabilityStateValueSchema,
  canonicalStateMapSchema,
  canonicalColor,
  deviceCommandValueSchema,
} from './capabilityAvailability'
import { CanonicalColorModel } from './generated/devices'

describe('canonicalCapabilityStateValueSchema', () => {
  it('parses a Number value (canonical kelvin)', () => {
    const parsed = canonicalCapabilityStateValueSchema.parse({ kind: CapabilityKind.Number, number: 4000 })
    expect(parsed).toEqual({ kind: 'Number', number: 4000 })
  })

  it('parses a Toggle value', () => {
    expect(canonicalCapabilityStateValueSchema.parse({ kind: CapabilityKind.Toggle, toggle: true }))
      .toEqual({ kind: 'Toggle', toggle: true })
  })

  it('parses an Enum value as its canonical token', () => {
    expect(canonicalCapabilityStateValueSchema.parse({ kind: CapabilityKind.Enum, text: 'locked' }))
      .toEqual({ kind: 'Enum', text: 'locked' })
  })

  it('parses a Color value with the numeric ColorModel ordinal', () => {
    const parsed = canonicalCapabilityStateValueSchema.parse({
      kind: CapabilityKind.Color,
      color: { red: 10, green: 20, blue: 30, model: CanonicalColorModel.Rgb },
    })
    expect(parsed).toEqual({ kind: 'Color', color: { red: 10, green: 20, blue: 30, model: 0 } })
  })

  it('rejects a malformed payload: an unknown kind name', () => {
    expect(canonicalCapabilityStateValueSchema.safeParse({ kind: 'Bogus', number: 1 }).success).toBe(false)
    expect(canonicalCapabilityStateValueSchema.safeParse({ kind: CapabilityKind.Channel }).success).toBe(false)
  })

  it('rejects a malformed payload: a wrong-typed value field', () => {
    expect(canonicalCapabilityStateValueSchema.safeParse({ kind: CapabilityKind.Number, number: 'hot' }).success)
      .toBe(false)
    expect(
      canonicalCapabilityStateValueSchema.safeParse({ kind: CapabilityKind.Color, color: { red: 1, model: 0 } }).success,
    ).toBe(false)
  })

  it('rejects a numeric kind ordinal (the wire is enum-name strings, not ordinals)', () => {
    expect(canonicalCapabilityStateValueSchema.safeParse({ kind: 2, number: 4000 }).success).toBe(false)
  })
})

describe('canonicalStateMapSchema', () => {
  it('parses a representative map: a kelvin value + a present-but-null (off) value', () => {
    const map = {
      'light.colorTemperature': { kind: CapabilityKind.Number, number: 4000 },
      'light.brightness': null,
    }
    const parsed = canonicalStateMapSchema.parse(map)
    expect(parsed['light.colorTemperature']).toEqual({ kind: 'Number', number: 4000 })
    expect(parsed['light.brightness']).toBeNull()
  })

  it('rejects a map whose entry is malformed', () => {
    const bad = { 'light.colorTemperature': { kind: CapabilityKind.Number, number: 'nope' } }
    expect(canonicalStateMapSchema.safeParse(bad).success).toBe(false)
  })
})

describe('capabilityAvailabilityDescriptorSchema (descriptor enrichment)', () => {
  it('parses a Channel entry carrying per-channel labels', () => {
    const descriptor = {
      deviceType: CanonicalDeviceType.Switch,
      capabilities: [
        {
          key: 'switch.channels',
          kind: CapabilityKind.Channel,
          controllable: true,
          label: 'Channels',
          channelLabels: [
            { index: 0, label: 'Left' },
            { index: 1, label: 'Right' },
          ],
        },
      ],
    }

    const parsed = capabilityAvailabilityDescriptorSchema.parse(descriptor)
    const channels = parsed.capabilities[0]
    expect(channels.kind).toBe(CapabilityKind.Channel)
    if (channels.kind === CapabilityKind.Channel) {
      expect(channels.channelLabels).toEqual([
        { index: 0, label: 'Left' },
        { index: 1, label: 'Right' },
      ])
    }
  })

  it('parses an OpenEnum (light.effect) entry carrying its device effect strings as allowedTokens', () => {
    const descriptor = {
      deviceType: CanonicalDeviceType.Light,
      capabilities: [
        { key: 'light.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Is on' },
        {
          key: 'light.effect',
          kind: CapabilityKind.OpenEnum,
          controllable: true,
          label: 'Effect',
          allowedTokens: ['rainbow', 'pulse'],
        },
      ],
    }

    const parsed = capabilityAvailabilityDescriptorSchema.parse(descriptor)
    const effect = parsed.capabilities[1]
    expect(effect.kind).toBe(CapabilityKind.OpenEnum)
    if (effect.kind === CapabilityKind.OpenEnum) {
      expect(effect.allowedTokens).toEqual(['rainbow', 'pulse'])
    }
  })

  it('parses Channel/Text entries with the enrichment fields ABSENT (WhenWritingNull omits them)', () => {
    const descriptor = {
      deviceType: CanonicalDeviceType.Switch,
      capabilities: [
        { key: 'switch.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels' },
        { key: 'climate.workdaysSchedule', kind: CapabilityKind.Text, controllable: true, label: 'Schedule' },
      ],
    }

    expect(capabilityAvailabilityDescriptorSchema.safeParse(descriptor).success).toBe(true)
  })

  it('rejects a malformed channelLabels entry (label must be a string)', () => {
    const bad = {
      deviceType: CanonicalDeviceType.Switch,
      capabilities: [
        {
          key: 'switch.channels',
          kind: CapabilityKind.Channel,
          controllable: true,
          label: 'Channels',
          channelLabels: [{ index: 0, label: 42 }],
        },
      ],
    }

    expect(capabilityAvailabilityDescriptorSchema.safeParse(bad).success).toBe(false)
  })

  it('carries isCritical:true verbatim on a flagged capability', () => {
    const descriptor = {
      deviceType: CanonicalDeviceType.Outlet,
      capabilities: [
        { key: 'outlet.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Power', isCritical: true },
      ],
    }

    const parsed = capabilityAvailabilityDescriptorSchema.parse(descriptor)
    expect(parsed.capabilities[0].isCritical).toBe(true)
  })

  it('defaults isCritical to false when the field is absent (nothing critical until an admin flags it)', () => {
    const descriptor = {
      deviceType: CanonicalDeviceType.Light,
      capabilities: [
        { key: 'light.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Is on' },
      ],
    }

    const parsed = capabilityAvailabilityDescriptorSchema.parse(descriptor)
    expect(parsed.capabilities[0].isCritical).toBe(false)
  })
})

describe('canonicalColor (colour-space intent)', () => {
  const rgb = { red: 128, green: 255, blue: 255 }

  it('defaults to the sRGB baseline, carrying NO space components', () => {
    const value = canonicalColor('light.color', rgb)

    expect(value.kind).toBe(CapabilityKind.Color)
    expect(value.colorValue).toEqual({ red: 128, green: 255, blue: 255, model: CanonicalColorModel.Rgb })
    expect(Object.keys(value.colorValue!).sort()).toEqual(['blue', 'green', 'model', 'red'])
  })

  it('carries hue and saturation for a HueSaturation intent, alongside the mandatory sRGB channels', () => {
    const value = canonicalColor('light.color', rgb, {
      model: CanonicalColorModel.HueSaturation,
      hue: 180,
      saturation: 50,
    })

    expect(value.colorValue).toEqual({
      red: 128, green: 255, blue: 255,
      model: CanonicalColorModel.HueSaturation,
      hue: 180,
      saturation: 50,
    })
  })

  it('carries x and y for an Xy intent, and no hue/saturation', () => {
    const value = canonicalColor('light.color', rgb, { model: CanonicalColorModel.Xy, x: 0.64, y: 0.33 })

    expect(value.colorValue).toEqual({
      red: 128, green: 255, blue: 255,
      model: CanonicalColorModel.Xy,
      x: 0.64,
      y: 0.33,
    })
    expect(Object.keys(value.colorValue!)).not.toContain('hue')
  })

  it('emits a wire-legal command value for every space', () => {
    const spaces = [
      { model: CanonicalColorModel.Rgb },
      { model: CanonicalColorModel.HueSaturation, hue: 12, saturation: 34 },
      { model: CanonicalColorModel.Xy, x: 0.1, y: 0.2 },
    ] as const

    for (const space of spaces) {
      const parsed = deviceCommandValueSchema.safeParse(canonicalColor('light.color', rgb, space))
      expect(parsed.success, `space model ${space.model} must validate`).toBe(true)
    }
  })

  it('keeps the ColorModel ordinals pinned — they are the persisted scene-action format', () => {
    expect(canonicalColor('light.color', rgb).colorValue!.model).toBe(0)
    expect(canonicalColor('light.color', rgb, { model: CanonicalColorModel.HueSaturation, hue: 1, saturation: 2 })
      .colorValue!.model).toBe(1)
    expect(canonicalColor('light.color', rgb, { model: CanonicalColorModel.Xy, x: 0.1, y: 0.2 })
      .colorValue!.model).toBe(2)
  })
})
