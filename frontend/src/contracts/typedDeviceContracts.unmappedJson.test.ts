import { describe, it, expect } from 'vitest'
import { typedDeviceSummarySchema } from './typedDeviceContracts'

const jsonUnmappedDevice = {
  id: '6a0043be-3d8c-46e8-87a1-2dcf8e1d50eb',
  sourceId: '422621196119297:1',
  friendlyName: 'Matter Device',
  deviceType: 'Sensor',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-07-02T20:19:51.786751+00:00',
  lastSeenAtUtc: '2026-07-02T20:19:51.786751+00:00',
  freshness: 'fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: '6a0043be-3d8c-46e8-87a1-2dcf8e1d50eb',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  unmappedProperties: [
    {
      key: 'matter_cluster_0x0003',
      displayName: 'Matter Cluster 0x0003',
      valueType: 'Json',
      currentValue: '{"65533":5,"0":0}',
      allowedValues: null,
      minValue: null,
      maxValue: null,
      isReadOnly: true,
      unit: null,
      description: null,
    },
  ],
}

describe('typedDeviceSummarySchema — Json unmapped property (Matter)', () => {
  it('accepts a device whose unmapped property has valueType "Json"', () => {
    const result = typedDeviceSummarySchema.safeParse(jsonUnmappedDevice)
    expect(result.success).toBe(true)
  })
})
