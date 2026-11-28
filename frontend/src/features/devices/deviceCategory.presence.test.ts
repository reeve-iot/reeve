import { describe, expect, it } from 'vitest'
import { DeviceCategory, normalizeDeviceCategory } from './deviceCategory'

describe('presence device categories', () => {
  it.each(['Phone', 'Car', 'Wearable', 'GpsTracker'])(
    'maps the %s device type to the Presence category',
    (deviceType) => {
      expect(normalizeDeviceCategory(deviceType)).toBe(DeviceCategory.Presence)
    },
  )

  it('still maps the literal category name', () => {
    expect(normalizeDeviceCategory('Presence')).toBe(DeviceCategory.Presence)
  })

  it('does not swallow unrelated device types', () => {
    expect(normalizeDeviceCategory('Light')).toBe(DeviceCategory.Light)
    expect(normalizeDeviceCategory('Telephone')).toBeNull()
    expect(normalizeDeviceCategory('')).toBeNull()
  })
})
