import { cleanup, renderHook } from '@testing-library/react'
import { afterEach, describe, expect, it } from 'vitest'

import { typedDeviceSummarySchema, type TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import { useBasicUnavailable, useBasicUnavailableSet } from './basicAvailability'

afterEach(() => {
  cleanup()
})

const DEVICE_ID = '3f2504e0-4f89-11d3-9a0c-0305e82c3301'

function buildDevice(overrides: Record<string, unknown> = {}): TypedDeviceSummary {
  const nowIso = new Date().toISOString()
  return typedDeviceSummarySchema.parse({
    id: DEVICE_ID,
    deviceType: 'Sensor',
    sourceId: '0x00124b0022aa55bb',
    friendlyName: 'Hallway sensor',
    roomId: null,
    roomName: 'Hallway',
    availability: 'Online',
    capturedAtUtc: nowIso,
    lastSeenAtUtc: nowIso,
    freshness: 'stale',
    isControllable: false,
    effectiveAccess: {
      deviceId: DEVICE_ID,
      canView: true,
      canControl: false,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    unmappedProperties: [],
    availabilityDescriptor: {
      deviceType: 'Sensor',
      capabilities: [
        {
          key: 'sensor.power',
          label: 'Power',
          kind: CapabilityKind.Number,
          present: true,
          controllable: false,
          unit: 'watt',
        },
      ],
    },
    canonicalState: { 'sensor.power': { kind: CapabilityKind.Number, number: 42 } },
    ...overrides,
  })
}

function hoursAgo(hours: number): string {
  return new Date(Date.now() - hours * 60 * 60 * 1000).toISOString()
}

describe('basicAvailability', () => {
  const VERDICT_INPUTS: readonly {
    name: string
    overrides: Record<string, unknown>
    expected: boolean
  }[] = [
    { name: 'a healthy, freshly reported device (control)', overrides: {}, expected: false },
    {
      name: 'an inert descriptor — nothing is declared, so there is no canonical surface to read',
      overrides: { availabilityDescriptor: null },
      expected: true,
    },
    {
      name: 'a null canonicalState — declared, but carrying no current value',
      overrides: { canonicalState: null },
      expected: true,
    },
    { name: 'availability Offline', overrides: { availability: 'Offline' }, expected: true },
    {
      name: 'availability Orphaned — the source binding is gone',
      overrides: { availability: 'Orphaned' },
      expected: true,
    },
    {
      name: 'availability Unknown with a state to show',
      overrides: { availability: 'Unknown' },
      expected: false,
    },
    {
      name: 'a sensor the server calls silent while its source still says Online',
      overrides: { silent: true },
      expected: true,
    },
    {
      name: 'a sensor the server does not call silent',
      overrides: { silent: false, capturedAtUtc: hoursAgo(72), lastSeenAtUtc: hoursAgo(72) },
      expected: false,
    },
    {
      name: 'a switch whose last report is days old while Online',
      overrides: { deviceType: 'Switch', capturedAtUtc: hoursAgo(72), lastSeenAtUtc: hoursAgo(72) },
      expected: false,
    },
    {
      name: 'a device with no timestamp at all but a state and an Online source',
      overrides: { capturedAtUtc: null, lastSeenAtUtc: null },
      expected: false,
    },
    {
      name: 'an outlet the driver says is Offline right after it reported',
      overrides: { deviceType: 'Outlet', availability: 'Offline', capturedAtUtc: hoursAgo(1), lastSeenAtUtc: hoursAgo(1) },
      expected: true,
    },
  ]

  it('the list-shaped verdict agrees with the per-device hook', () => {
    expect(VERDICT_INPUTS.length).toBeGreaterThan(0)

    for (const input of VERDICT_INPUTS) {
      const device = buildDevice(input.overrides)
      const devices = [device]

      const { result, unmount } = renderHook(() => ({
        perDevice: useBasicUnavailable(device),
        listShaped: useBasicUnavailableSet(devices),
      }))

      expect(result.current.perDevice, `per-device verdict for ${input.name}`).toBe(input.expected)
      expect(result.current.listShaped.has(DEVICE_ID), `list-shaped verdict for ${input.name}`).toBe(
        input.expected,
      )

      unmount()
    }
  })

  describe('a camera, which is a picture and may declare nothing', () => {
    const BARE_CAMERA = { deviceType: 'Camera', availabilityDescriptor: null, canonicalState: null }

    const CAMERA_INPUTS: readonly { name: string; overrides: Record<string, unknown>; expected: boolean }[] = [
      { name: 'an Online camera declaring no capabilities and no state', overrides: {}, expected: false },
      { name: 'an Offline camera', overrides: { availability: 'Offline' }, expected: true },
      { name: 'an Orphaned camera', overrides: { availability: 'Orphaned' }, expected: true },
      {
        name: 'an Online camera that has not reported for days',
        overrides: { capturedAtUtc: hoursAgo(72), lastSeenAtUtc: hoursAgo(72) },
        expected: false,
      },
    ]

    it.each(CAMERA_INPUTS)('reaches the same verdict on both APIs for $name', ({ overrides, expected }) => {
      const device = buildDevice({ ...BARE_CAMERA, ...overrides })
      const devices = [device]
      const { result } = renderHook(() => ({
        perDevice: useBasicUnavailable(device),
        listShaped: useBasicUnavailableSet(devices),
      }))

      expect(result.current.perDevice).toBe(expected)
      expect(result.current.listShaped.has(DEVICE_ID)).toBe(expected)
    })

    it('still holds a non-camera with no declared capabilities unavailable', () => {
      const device = buildDevice({ availabilityDescriptor: null, canonicalState: null })
      const { result } = renderHook(() => useBasicUnavailable(device))

      expect(result.current).toBe(true)
    })
  })

  describe('a scene controller, which only emits button presses and may hold no state', () => {
    const BARE_REMOTE = { deviceType: 'SceneController', availabilityDescriptor: null, canonicalState: null }

    const REMOTE_INPUTS: readonly { name: string; overrides: Record<string, unknown>; expected: boolean }[] = [
      { name: 'an Online remote declaring no capabilities and no state', overrides: {}, expected: false },
      {
        name: 'an Online remote declaring capabilities but no current state',
        overrides: { availabilityDescriptor: { deviceType: 'SceneController', capabilities: [] }, canonicalState: null },
        expected: false,
      },
      { name: 'an Offline remote', overrides: { availability: 'Offline' }, expected: true },
      { name: 'an Orphaned remote', overrides: { availability: 'Orphaned' }, expected: true },
      { name: 'a remote the server calls silent', overrides: { silent: true }, expected: true },
    ]

    it.each(REMOTE_INPUTS)('reaches the same verdict on both APIs for $name', ({ overrides, expected }) => {
      const device = buildDevice({ ...BARE_REMOTE, ...overrides })
      const devices = [device]
      const { result } = renderHook(() => ({
        perDevice: useBasicUnavailable(device),
        listShaped: useBasicUnavailableSet(devices),
      }))

      expect(result.current.perDevice).toBe(expected)
      expect(result.current.listShaped.has(DEVICE_ID)).toBe(expected)
    })
  })
})
