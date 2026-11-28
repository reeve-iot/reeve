import { describe, expect, it } from 'vitest'

import { isResidentFacingDevice, isShownOnStart } from './basicDeviceVisibility'

describe('isResidentFacingDevice', () => {
  it.each(['Coordinator', 'coordinator', 'COORDINATOR'])(
    'hides the radio coordinator (%s) — it is the protocol wearing a device row',
    (deviceType) => {
      expect(isResidentFacingDevice(deviceType)).toBe(false)
    },
  )

  it.each(['Phone', 'Car', 'Wearable', 'GpsTracker', 'phone'])(
    'hides the presence device %s',
    (deviceType) => {
      expect(isResidentFacingDevice(deviceType)).toBe(false)
    },
  )

  it.each([
    'Light',
    'Switch',
    'Outlet',
    'Climate',
    'Sensor',
    'SceneController',
    'Lock',
    'Cover',
    'MediaPlayer',
  ])('keeps the household fixture %s', (deviceType) => {
    expect(isResidentFacingDevice(deviceType)).toBe(true)
  })

  it.each([
    ['Unknown', 'Unknown'],
    ['unknown, any casing', 'unknown'],
    ['a plugin type nobody has mapped', 'AcmeSuperSensor'],
    ['null', null],
    ['undefined', undefined],
    ['empty', ''],
  ])('hides %s', (_label, deviceType) => {
    expect(isResidentFacingDevice(deviceType)).toBe(false)
  })
})

describe('isShownOnStart', () => {
  const withVisibility = (visibility: 'auto' | 'shown' | 'hidden') => ({ basicTilePreferences: { visibility } })

  it('follows the category rule while the household has not chosen', () => {
    expect(isShownOnStart({ deviceType: 'Light' })).toBe(true)
    expect(isShownOnStart({ deviceType: 'Light', basicTilePreferences: null })).toBe(true)
    expect(isShownOnStart({ deviceType: 'Coordinator', ...withVisibility('auto') })).toBe(false)
  })

  it('hides a device of a shown category when the household hid it', () => {
    expect(isShownOnStart({ deviceType: 'Sensor', ...withVisibility('hidden') })).toBe(false)
  })

  it.each(['Unknown', 'Coordinator', 'Phone', 'AcmeSuperSensor'])(
    'brings back %s, which the category rule hides, when the household chose to show it',
    (deviceType) => {
      expect(isShownOnStart({ deviceType, ...withVisibility('shown') })).toBe(true)
    },
  )
})
