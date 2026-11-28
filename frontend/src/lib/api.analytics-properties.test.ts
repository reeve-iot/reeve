import { describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { apiClient } from './api'
import { selectResidentSeries } from '../features/devices/components/residentHistorySeries'
import { deviceStateChangedEventSchema } from '../contracts/deviceContracts'
import { typedDevicesFixture } from '../test/fixtures'
import { server } from '../test/server'

const DEVICE_ID = '3f2504e0-4f89-41d3-9a0c-0305e82c3301'

const wire = [
  { deviceId: DEVICE_ID, deviceFriendlyName: 'Plug', metricName: 'sensor.temperature', displayName: 'Temperature', unit: 'celsius', role: 'Reading' },
  { deviceId: DEVICE_ID, deviceFriendlyName: 'Plug', metricName: 'linkquality', displayName: 'Link quality', unit: 'lqi', role: null },
  { deviceId: DEVICE_ID, deviceFriendlyName: 'Plug', metricName: 'voltage', displayName: 'Voltage', unit: 'volt', role: null },
]

describe('GET /api/analytics/properties', () => {
  it('accepts a null role for a raw property and keeps it out of the resident series', async () => {
    server.use(http.get('/api/analytics/properties', () => HttpResponse.json(wire)))

    const properties = await apiClient.analytics.getNumericProperties()

    expect(properties).toHaveLength(3)
    expect(selectResidentSeries(properties).map((property) => property.metricName)).toEqual(['sensor.temperature'])
  })
})

describe('the other nullable members of this release', () => {
  it('accepts a device list row whose last press names no button', async () => {
    const row = {
      ...typedDevicesFixture[0],
      silent: true,
      lastEvent: { occurredAtUtc: '2026-06-01T10:00:00Z', buttonIndex: null },
      basicTilePreferences: { quickAction: 'auto', stateLine: 'auto', visibility: 'auto', presentsAs: 'auto' },
    }
    server.use(http.get('/api/devices', () => HttpResponse.json([row])))

    const [device] = await apiClient.devices.getTypedDevices()

    expect(device.silent).toBe(true)
    expect(device.lastEvent?.buttonIndex).toBeNull()
  })

  it('accepts a state frame that does not say whether the device is silent', () => {
    const frame = {
      deviceId: '3f2504e0-4f89-41d3-9a0c-0305e82c3301',
      state: null,
      capturedAtUtc: '2026-06-01T10:00:00Z',
      lastSeenAtUtc: '2026-06-01T10:00:00Z',
      freshness: 'fresh',
      silent: null,
    }

    expect(deviceStateChangedEventSchema.safeParse(frame).success).toBe(true)
  })
})
