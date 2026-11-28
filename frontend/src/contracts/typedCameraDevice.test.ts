import { describe, expect, expectTypeOf, it } from 'vitest'
import {
  typedCameraDeviceDetailSchema,
  typedCameraDeviceSchema,
  typedDeviceSummarySchema,
  type TypedCameraDevice,
  type TypedDeviceSummary,
} from './typedDeviceContracts'
import { CapabilityKind } from './capabilityAvailability'

describe('typed camera device', () => {
  const base = {
    id: '11111111-2222-3333-4444-555555555555',
    sourceId: 'camera-11111111-2222-3333-4444-555555555555',
    friendlyName: 'C922 desk',
    deviceType: 'Camera',
    availability: 'Online',
    roomId: null,
    roomName: null,
    capturedAtUtc: '2026-08-14T00:00:00Z',
    lastSeenAtUtc: '2026-08-14T00:00:00Z',
    freshness: 'Fresh',
    isControllable: false,
    effectiveAccess: {
      deviceId: '11111111-2222-3333-4444-555555555555',
      canView: true,
      canControl: false,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    unmappedProperties: [],
    canonicalState: {
      'camera.streamState': { kind: CapabilityKind.Enum, text: 'streaming' },
      'camera.motion': { kind: CapabilityKind.Toggle, toggle: false },
    },
  }

  it('accepts a camera summary', () => {
    const parsed = typedCameraDeviceSchema.parse(base)

    expect(parsed.deviceType).toBe('Camera')
  })

  it('accepts a camera detail', () => {
    const parsed = typedCameraDeviceDetailSchema.parse({
      ...base,
      state: {},
      capabilities: [],
      recentCommands: [],
    })

    expect(parsed.deviceType).toBe('Camera')
  })

  it('keeps the canonical camera state a preview reads', () => {
    const parsed = typedDeviceSummarySchema.parse(base)

    expect(parsed.canonicalState).toMatchObject({
      'camera.streamState': { text: 'streaming' },
      'camera.motion': { toggle: false },
    })
  })

  it('accepts the availabilityDescriptor the backend actually sends', () => {
    const parsed = typedCameraDeviceDetailSchema.parse({
      ...base,
      state: null,
      capabilities: [],
      recentCommands: [],
      availabilityDescriptor: {
        deviceType: 'Camera',
        capabilities: [
          {
            key: 'camera.streamState',
            kind: CapabilityKind.Enum,
            controllable: false,
            label: 'Stream state',
            allowedTokens: ['idle', 'streaming', 'unavailable'],
          },
        ],
      },
    })

    expect(parsed.availabilityDescriptor?.deviceType).toBe('Camera')
  })

  it('is a member of the summary union, so narrowing on deviceType yields a camera', () => {
    expectTypeOf<TypedCameraDevice>().toMatchTypeOf<TypedDeviceSummary>()
    expectTypeOf<Extract<TypedDeviceSummary, { deviceType: 'Camera' }>>().not.toBeNever()
  })
})
