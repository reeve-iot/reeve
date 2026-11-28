import { describe, it, expect } from 'vitest'
import { sceneResponseSchema } from './generated/automations'
import { typedDeviceDetailSchema, typedDeviceSummarySchema } from './typedDeviceContracts'

const leanListItem = {
  id: '6a0043be-3d8c-46e8-87a1-2dcf8e1d50eb',
  sourceId: 'lamp-1',
  friendlyName: 'Bedside Lamp',
  deviceType: 'Light',
  availability: 'Online',
  freshness: 'fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: '6a0043be-3d8c-46e8-87a1-2dcf8e1d50eb',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    isTimeRestricted: false,
    isWithinAllowedWindow: true,
  },
  unmappedProperties: [],
  availabilityDescriptor: {
    deviceType: 'Light',
    capabilities: [
      { key: 'light.isOn', kind: 'Toggle', controllable: true, label: 'Is on', isCritical: false },
      { key: 'light.brightness', kind: 'Number', controllable: true, label: 'Brightness', unit: 'percent', min: 0, max: 100, step: 1, isCritical: false },
    ],
  },
  canonicalState: {
    'light.isOn': { kind: 'Toggle', toggle: true },
    'light.brightness': null,
  },
  pluginTypeId: 'virtual-devices',
  pluginDisplayName: 'Virtual devices',
}

describe('typedDeviceSummarySchema — lean list item', () => {
  it('parses an item without null members and reads the absent nullable ones as null', () => {
    const parsed = typedDeviceSummarySchema.parse(leanListItem)

    expect(parsed.roomId).toBeNull()
    expect(parsed.roomName).toBeNull()
    expect(parsed.capturedAtUtc).toBeNull()
    expect(parsed.lastSeenAtUtc).toBeNull()
    expect(parsed.effectiveAccess.overrideMode).toBeNull()
    expect(parsed.capabilities).toBeUndefined()
    expect(parsed.canonicalState?.['light.brightness']).toBeNull()
  })

  it('parses a location subject without a reporter label as an unlabelled one', () => {
    const parsed = typedDeviceSummarySchema.parse({
      ...leanListItem,
      locationSubject: { userId: '11111111-1111-1111-1111-111111111111', deviceKind: 'Phone' },
    })

    expect(parsed.locationSubject?.reporterLabel).toBeNull()
  })

  it('parses retirement details on a typed device', () => {
    const parsed = typedDeviceSummarySchema.parse({
      ...leanListItem,
      retiredAtUtc: '2026-10-06T10:00:00Z',
      replacedByDeviceId: '11111111-1111-4111-8111-111111111111',
      replacedByFriendlyName: 'Hall Switch',
    })
    expect(parsed.replacedByFriendlyName).toBe('Hall Switch')
  })
})

describe('sceneResponseSchema model finding mirror', () => {
  it('preserves the model finding count and defaults it for older responses', () => {
    const scene = {
      id: '6a0043be-3d8c-46e8-87a1-2dcf8e1d50eb',
      name: 'Evening', description: null, icon: null, color: null,
      isEnabled: true, lastActivatedAtUtc: '2026-10-06T10:00:00Z', actions: [],
      createdAtUtc: '2026-10-01T10:00:00Z', updatedAtUtc: '2026-10-01T10:00:00Z',
      modelFindingCount: 3,
    }
    expect(sceneResponseSchema.parse(scene).modelFindingCount).toBe(3)
    expect(sceneResponseSchema.parse({ ...scene, modelFindingCount: undefined }).modelFindingCount).toBe(0)
  })
})

describe('typedDeviceDetailSchema — the detail carries the capability rows', () => {
  it('rejects a detail without capabilities', () => {
    const result = typedDeviceDetailSchema.safeParse({ ...leanListItem, state: null, recentCommands: [] })

    expect(result.success).toBe(false)
  })
})
