import { describe, expect, it } from 'vitest'
import { DEVICE_SUBTYPES, DEVICE_SUBTYPE_COLLECTIONS, devicesOfTerm, devicesOffered, deviceTypeOfSubtypeTerm, isDeviceTerm, isNullableTerm, isUnlistedDeviceId, unknownDeviceLabel } from './deviceSubtypes'

const SPEC_SUBTYPES = [
  'SwitchDevice', 'LightDevice', 'OutletDevice', 'SensorDevice', 'ClimateDevice', 'CoverDevice', 'LockDevice', 'FanDevice',
  'SmokeCoDetectorDevice', 'GasDetectorDevice', 'ValveDevice', 'CoordinatorDevice', 'SirenDevice', 'HumidifierDevice',
  'WaterHeaterDevice', 'VacuumDevice', 'SceneControllerDevice', 'MediaPlayerDevice', 'AlarmControlPanelDevice', 'CameraDevice', 'ChimeDevice',
]

const lamp = { id: 'lamp', deviceType: 'Light' }
const wall = { id: 'wall', deviceType: 'Switch' }
const fresh = { id: 'fresh', deviceType: 'Unknown' }

describe('device subtypes', () => {
  it('has one atom per concrete device type and none for Unknown', () => {
    expect([...DEVICE_SUBTYPES].sort()).toEqual([...SPEC_SUBTYPES].sort())
  })

  it.each([
    ['LightDevice', 'Light'],
    ['LightDevice?', 'Light'],
    ['SmokeCoDetectorDevice', 'SmokeCoDetector'],
    ['CameraDevice', 'Camera'],
  ])('reads %s as a demand for a %s device', (term, type) => {
    expect(deviceTypeOfSubtypeTerm(term)).toBe(type)
  })

  it.each(['Device', 'Device?', 'UnknownDevice', 'lightdevice', 'Collection<LightDevice>'])(
    'reads %s as no subtype',
    (term) => {
      expect(deviceTypeOfSubtypeTerm(term)).toBeNull()
    },
  )

  it.each([['Device', true], ['device', true], ['Device?', true], ['LightDevice', true], ['LightDevice?', true], ['UnknownDevice', false], ['Collection<Device>', false]])(
    'says %s is a device term: %s',
    (term, expected) => {
      expect(isDeviceTerm(term)).toBe(expected)
    },
  )

  it('lists the devices of the subtype only, and every device for a plain Device', () => {
    const all = [lamp, wall, fresh]

    expect(devicesOfTerm(all, 'LightDevice')).toEqual([lamp])
    expect(devicesOfTerm(all, 'SwitchDevice?')).toEqual([wall])
    expect(devicesOfTerm(all, 'Device')).toEqual(all)
    expect(devicesOfTerm(all, 'CameraDevice')).toEqual([])
  })

  it('keeps a stored device of another type in the offer, and a stored id naming no device out of it', () => {
    const all = [lamp, wall]

    expect(devicesOffered(all, 'LightDevice', 'wall')).toEqual([lamp, wall])
    expect(devicesOffered(all, 'LightDevice', 'lamp')).toEqual([lamp])
    expect(devicesOffered(all, 'LightDevice', 'gone')).toEqual([lamp])
    expect(devicesOffered(all, 'LightDevice', undefined)).toEqual([lamp])
  })

  it('has one Collection term per subtype atom of the spec', () => {
    expect([...DEVICE_SUBTYPE_COLLECTIONS].sort()).toEqual(SPEC_SUBTYPES.map((subtype) => `Collection<${subtype}>`).sort())
  })

  it('says which terms take null, and names an id no device carries', () => {
    expect(isNullableTerm('LightDevice?')).toBe(true)
    expect(isNullableTerm('Device?')).toBe(true)
    expect(isNullableTerm('LightDevice')).toBe(false)
    expect(isNullableTerm(undefined)).toBe(false)
    expect(isUnlistedDeviceId([lamp], 'gone')).toBe(true)
    expect(isUnlistedDeviceId([lamp], 'lamp')).toBe(false)
    expect(isUnlistedDeviceId([lamp], '')).toBe(false)
    expect(isUnlistedDeviceId([lamp], null)).toBe(false)
    expect(unknownDeviceLabel('gone')).toBe('Unknown device gone')
  })
})
