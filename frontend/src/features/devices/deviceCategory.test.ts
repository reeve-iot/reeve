import { describe, expect, it } from 'vitest'
import { render } from '@testing-library/react'
import {
  DeviceCategory,
  getCategoryName,
  getCategoryIcon,
  normalizeDeviceCategory,
  presentedCategory,
  resolveCapabilityLabel,
} from './deviceCategory'
import type { DeviceCapabilityResponse } from '../../contracts/generated/devices'

describe('normalizeDeviceCategory', () => {
  it('returns the canonical key for any casing', () => {
    expect(normalizeDeviceCategory('Light')).toBe(DeviceCategory.Light)
    expect(normalizeDeviceCategory('light')).toBe(DeviceCategory.Light)
    expect(normalizeDeviceCategory('LIGHT')).toBe(DeviceCategory.Light)
    expect(normalizeDeviceCategory('smokecodetector')).toBe(DeviceCategory.SmokeCoDetector)
    expect(normalizeDeviceCategory('gasdetector')).toBe(DeviceCategory.GasDetector)
  })

  it('normalizes Camera to its own category', () => {
    expect(normalizeDeviceCategory('Camera')).toBe(DeviceCategory.Camera)
    expect(normalizeDeviceCategory('camera')).toBe(DeviceCategory.Camera)
  })

  it('returns null for empty / unknown values', () => {
    expect(normalizeDeviceCategory(null)).toBeNull()
    expect(normalizeDeviceCategory(undefined)).toBeNull()
    expect(normalizeDeviceCategory('')).toBeNull()
    expect(normalizeDeviceCategory('nonsense')).toBeNull()
  })
})

describe('getCategoryName', () => {
  it('expands camelCase device types into human titles', () => {
    expect(getCategoryName(DeviceCategory.MediaPlayer)).toBe('Media player')
    expect(getCategoryName(DeviceCategory.AlarmControlPanel)).toBe('Alarm panel')
    expect(getCategoryName(DeviceCategory.SmokeCoDetector)).toBe('Smoke/CO Detector')
    expect(getCategoryName(DeviceCategory.WaterHeater)).toBe('Water heater')
    expect(getCategoryName(DeviceCategory.SceneController)).toBe('Scene controller')
  })

  it('names a Camera rather than falling through to "Unknown"', () => {
    expect(getCategoryName(DeviceCategory.Camera)).toBe('Camera')
  })

  it('falls back to "Unknown" for null / unknown types (no raw token leaks)', () => {
    expect(getCategoryName(null)).toBe('Unknown')
    expect(getCategoryName('SomethingElse')).toBe('Unknown')
  })
})

describe('getCategoryIcon', () => {
  function iconTestId(key: string | null | undefined): string | null {
    const { container } = render(getCategoryIcon(key))
    return container.querySelector('svg')?.getAttribute('data-testid') ?? null
  }

  it('renders a distinct, semantically-mapped MUI icon per category', () => {
    expect(iconTestId(DeviceCategory.Light)).toBe('LightbulbOutlinedIcon')
    expect(iconTestId(DeviceCategory.Lock)).toBe('LockOutlinedIcon')
    expect(iconTestId(DeviceCategory.Climate)).toBe('ThermostatOutlinedIcon')
    expect(iconTestId(DeviceCategory.MediaPlayer)).toBe('SpeakerOutlinedIcon')
    expect(iconTestId(DeviceCategory.Sensor)).toBe('SensorsOutlinedIcon')
    expect(iconTestId(DeviceCategory.Camera)).toBe('VideocamOutlinedIcon')
  })

  it('maps Outlet and Switch to different icons', () => {
    expect(iconTestId(DeviceCategory.Outlet)).toBe('PowerOutlinedIcon')
    expect(iconTestId(DeviceCategory.Switch)).toBe('ToggleOnOutlinedIcon')
    expect(iconTestId(DeviceCategory.Outlet)).not.toBe(iconTestId(DeviceCategory.Switch))
  })

  it('gives two different categories two different icons', () => {
    expect(iconTestId(DeviceCategory.Fan)).not.toBe(iconTestId(DeviceCategory.Cover))
    expect(iconTestId(DeviceCategory.Siren)).not.toBe(iconTestId(DeviceCategory.GasDetector))
  })

  it('renders the unknown-device icon for null / undefined / unknown category', () => {
    expect(iconTestId(null)).toBe('DeviceUnknownOutlinedIcon')
    expect(iconTestId(undefined)).toBe('DeviceUnknownOutlinedIcon')
    expect(iconTestId('SomethingElse')).toBe('DeviceUnknownOutlinedIcon')
  })

  it('matches case-insensitively (defends against backend casing drift)', () => {
    expect(iconTestId('light')).toBe('LightbulbOutlinedIcon')
    expect(iconTestId('CLIMATE')).toBe('ThermostatOutlinedIcon')
  })

  it('forwards SvgIconProps (fontSize) to the rendered icon', () => {
    const { container } = render(getCategoryIcon(DeviceCategory.Light, { fontSize: 'large' }))
    expect(container.querySelector('svg')?.getAttribute('class')).toContain('fontSizeLarge')
  })
})

describe('resolveCapabilityLabel', () => {
  const capabilities: DeviceCapabilityResponse[] = [
    { capabilityKey: 'state', displayName: 'Power', friendlyName: null, isControllable: true, unit: null, allowedValues: null },
    { capabilityKey: 'brightness', displayName: 'Brightness', friendlyName: null, isControllable: true, unit: '%', allowedValues: null },
  ]

  it('returns the display name for a known capability', () => {
    expect(resolveCapabilityLabel(capabilities, 'state')).toBe('Power')
    expect(resolveCapabilityLabel(capabilities, 'brightness')).toBe('Brightness')
  })

  it('returns the capabilityKey when not found', () => {
    expect(resolveCapabilityLabel(capabilities, 'unknown_key')).toBe('unknown_key')
  })

  it('appends capabilityKey when multiple capabilities share the same displayName', () => {
    const duplicateCaps: DeviceCapabilityResponse[] = [
      { capabilityKey: 'temp1', displayName: 'Temperature', friendlyName: null, isControllable: false, unit: '°C', allowedValues: null },
      { capabilityKey: 'temp2', displayName: 'Temperature', friendlyName: null, isControllable: false, unit: '°F', allowedValues: null },
    ]
    expect(resolveCapabilityLabel(duplicateCaps, 'temp1')).toBe('Temperature (temp1)')
    expect(resolveCapabilityLabel(duplicateCaps, 'temp2')).toBe('Temperature (temp2)')
  })
})

describe('presentedCategory', () => {
  const asLight = { quickAction: 'auto', stateLine: 'auto', visibility: 'auto', presentsAs: 'light' } as const

  it('shows a switch or an outlet as a light only when the household said so', () => {
    expect(presentedCategory({ deviceType: 'Switch', basicTilePreferences: asLight })).toBe(DeviceCategory.Light)
    expect(presentedCategory({ deviceType: 'outlet', basicTilePreferences: asLight })).toBe(DeviceCategory.Light)
    expect(presentedCategory({ deviceType: 'Switch', basicTilePreferences: { ...asLight, presentsAs: 'auto' } })).toBe(DeviceCategory.Switch)
  })

  it('shows a switch as an outlet when the household said so, and never anything else', () => {
    const asOutlet = { ...asLight, presentsAs: 'outlet' } as const
    expect(presentedCategory({ deviceType: 'Switch', basicTilePreferences: asOutlet })).toBe(DeviceCategory.Outlet)
    expect(presentedCategory({ deviceType: 'Outlet', basicTilePreferences: asOutlet })).toBe(DeviceCategory.Outlet)
    expect(presentedCategory({ deviceType: 'Light', basicTilePreferences: asOutlet })).toBe(DeviceCategory.Light)
    expect(presentedCategory({ deviceType: 'Climate', basicTilePreferences: asOutlet })).toBe(DeviceCategory.Climate)
  })

  it('reads an old preference row without the field as automatic', () => {
    const old = { quickAction: 'auto', stateLine: 'auto', visibility: 'shown' } as const
    expect(presentedCategory({ deviceType: 'Outlet', basicTilePreferences: old })).toBe(DeviceCategory.Outlet)
    expect(presentedCategory({ deviceType: 'Outlet', basicTilePreferences: null })).toBe(DeviceCategory.Outlet)
  })

  it('leaves every other device alone, whatever the preference says', () => {
    expect(presentedCategory({ deviceType: 'Climate', basicTilePreferences: asLight })).toBe(DeviceCategory.Climate)
    expect(presentedCategory({ deviceType: 'nonsense', basicTilePreferences: asLight })).toBeNull()
  })
})
