import { describe, expect, it } from 'vitest'
import {
  deviceSlotDeclaredName,
  deviceSlotKeys,
  expandDeviceSlots,
  parseDeviceSlots,
  parseDeviceSlotsForWorkload,
} from './workloadParameters'

const manifest = JSON.stringify({
  deployment: {
    workloads: [
      {
        id: 'frigate',
        privileges: {
          devices: [
            { parameter: 'acc', maxCount: 4, deviceKind: 'gpu-render', group: 'auto' },
            { parameter: 'stick' },
          ],
        },
      },
      {
        id: 'other',
        privileges: { devices: [{ parameter: 'zigbee', maxCount: 2, deviceKind: 'usb-serial' }] },
      },
    ],
  },
})

describe('parseDeviceSlots', () => {
  it('reads maxCount, deviceKind and group across every workload', () => {
    const slots = parseDeviceSlots(manifest)
    expect(slots.get('acc')).toEqual({
      parameter: 'acc',
      maxCount: 4,
      deviceKind: 'gpu-render',
      group: 'auto',
    })
    expect(slots.get('zigbee')).toEqual({
      parameter: 'zigbee',
      maxCount: 2,
      deviceKind: 'usb-serial',
      group: 'none',
    })
  })

  it('defaults an absent maxCount to 1, an absent group to none and an absent kind to null', () => {
    expect(parseDeviceSlots(manifest).get('stick')).toEqual({
      parameter: 'stick',
      maxCount: 1,
      deviceKind: null,
      group: 'none',
    })
  })

  it('clamps a maxCount outside the schema bounds rather than rendering a wild number of pickers', () => {
    const wild = JSON.stringify({
      deployment: {
        workloads: [
          {
            id: 'w',
            privileges: {
              devices: [
                { parameter: 'a', maxCount: 4000 },
                { parameter: 'b', maxCount: 0 },
                { parameter: 'c', maxCount: 'four' },
              ],
            },
          },
        ],
      },
    })
    const slots = parseDeviceSlots(wild)
    expect(slots.get('a')?.maxCount).toBe(8)
    expect(slots.get('b')?.maxCount).toBe(1)
    expect(slots.get('c')?.maxCount).toBe(1)
  })

  it('drops an unrecognised deviceKind rather than filtering the picker down to nothing', () => {
    const odd = JSON.stringify({
      deployment: {
        workloads: [
          { id: 'w', privileges: { devices: [{ parameter: 'a', deviceKind: 'quantum' }] } },
        ],
      },
    })
    expect(parseDeviceSlots(odd).get('a')?.deviceKind).toBeNull()
  })

  it('returns an empty map for malformed, absent or non-JSON input', () => {
    expect(parseDeviceSlots(null).size).toBe(0)
    expect(parseDeviceSlots('{').size).toBe(0)
    expect(parseDeviceSlots('{"deployment":{"workloads":"nope"}}').size).toBe(0)
  })

  it('scopes to one workload for the per-instance edit form', () => {
    const scoped = parseDeviceSlotsForWorkload(manifest, 'frigate')
    expect([...scoped.keys()]).toEqual(['acc', 'stick'])
    expect(parseDeviceSlotsForWorkload(manifest, 'missing').size).toBe(0)
  })
})

describe('deviceSlotKeys', () => {
  it('gives the declared key for a single-device slot', () => {
    expect(
      deviceSlotKeys({ parameter: 'acc', maxCount: 1, deviceKind: null, group: 'none' }),
    ).toEqual(['acc'])
  })

  it('gives ONLY the indexed keys for a multi-device slot — the declared key renders nothing', () => {
    expect(
      deviceSlotKeys({ parameter: 'acc', maxCount: 3, deviceKind: null, group: 'none' }),
    ).toEqual(['acc[0]', 'acc[1]', 'acc[2]'])
  })
})

describe('expandDeviceSlots', () => {
  const row = (name: string, required = false, defaultValue: string | null = null) => ({
    name,
    widget: 'devicePath' as const,
    displayName: 'Card',
    description: null,
    required,
    default: defaultValue,
    enumValues: [],
    hint: null,
    section: null,
    enumWidget: 'select' as const,
    enumLabels: new Map<string, string>(),
    reveals: new Map<string, readonly string[]>(),
  })

  it('leaves a single-device slot and an unslotted parameter alone', () => {
    const slots = parseDeviceSlots(manifest)
    expect(expandDeviceSlots([row('stick'), row('nope')], slots).map((p) => p.name)).toEqual([
      'stick',
      'nope',
    ])
  })

  it('expands a multi-device slot into indexed rows, requiring only the first', () => {
    const slots = parseDeviceSlots(manifest)
    const rows = expandDeviceSlots([row('acc', true)], slots)
    expect(rows.map((p) => p.name)).toEqual(['acc[0]', 'acc[1]', 'acc[2]', 'acc[3]'])
    expect(rows.map((p) => p.required)).toEqual([true, false, false, false])
    expect(rows[1].displayName).toBe('Card 2')
  })

  it('seeds the declared default on index 0 only — a repeated path renders a duplicate mount', () => {
    const rows = expandDeviceSlots(
      [row('acc', false, '/dev/dri/renderD128')],
      parseDeviceSlots(manifest),
    )
    expect(rows.map((p) => p.default)).toEqual(['/dev/dri/renderD128', null, null, null])
  })

  it('leaves the default alone on a single-device slot and on an unslotted parameter', () => {
    const rows = expandDeviceSlots(
      [row('stick', false, '/dev/ttyUSB0'), row('nope', false, '/dev/other')],
      parseDeviceSlots(manifest),
    )
    expect(rows.map((p) => p.default)).toEqual(['/dev/ttyUSB0', '/dev/other'])
  })
})

describe('deviceSlotDeclaredName', () => {
  it('strips exactly one trailing index and nothing else', () => {
    expect(deviceSlotDeclaredName('acc[2]')).toBe('acc')
    expect(deviceSlotDeclaredName('acc')).toBe('acc')
    expect(deviceSlotDeclaredName('a[1]b')).toBe('a[1]b')
  })
})
