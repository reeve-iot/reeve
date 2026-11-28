import { describe, expect, it } from 'vitest'
import { canonicalCapabilityCatalog } from './generated/canonicalDevices'
import { DeviceTypes, DEVICE_TYPE_VALUES, USER_FACING_DEVICE_TYPES } from './deviceTypes'

describe('deviceTypes mirrors the canonical device-type vocabulary', () => {
  const catalogTypes = Object.keys(canonicalCapabilityCatalog)

  it('declares every device type the generated canonical catalog knows about', () => {
    const missing = catalogTypes.filter((type) => !(type in DeviceTypes))
    expect(missing, 'canonical catalog types absent from DeviceTypes').toEqual([])
  })

  it('offers every canonical type except the infrastructure ones for permissions and filtering', () => {
    const expected = catalogTypes.filter((type) => type !== 'Coordinator').sort()
    const actual = [...USER_FACING_DEVICE_TYPES].sort()

    expect(actual).toEqual(expected)
    expect(USER_FACING_DEVICE_TYPES).toContain(DeviceTypes.Camera)
    expect(USER_FACING_DEVICE_TYPES).not.toContain(DeviceTypes.Unknown)
    expect(USER_FACING_DEVICE_TYPES).not.toContain(DeviceTypes.Coordinator)
  })

  it('carries the full canonical set — the catalog types plus the Unknown fallback', () => {
    expect(DEVICE_TYPE_VALUES).toHaveLength(catalogTypes.length + 1)
    expect(DEVICE_TYPE_VALUES).toContain(DeviceTypes.Unknown)
  })
})
