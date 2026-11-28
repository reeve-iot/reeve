import { describe, it, expect } from 'vitest'
import { resolveCapabilityLabel } from './deviceCategory'
import type { DeviceCapabilityResponse } from '../../contracts/generated/devices'

describe('resolveCapabilityLabel', () => {
  const capabilities: DeviceCapabilityResponse[] = [
    {
      capabilityKey: 'state_l1',
      displayName: 'State',
      friendlyName: null,
      isControllable: true,
      unit: null,
      allowedValues: null,
    },
    {
      capabilityKey: 'state_l2',
      displayName: 'State',
      friendlyName: null,
      isControllable: true,
      unit: null,
      allowedValues: null,
    },
    {
      capabilityKey: 'brightness',
      displayName: 'Brightness',
      friendlyName: null,
      isControllable: true,
      unit: '%',
      allowedValues: null,
    },
  ]

  it('should disambiguate when multiple capabilities have the same display name', () => {
    expect(resolveCapabilityLabel(capabilities, 'state_l1')).toBe('State (state_l1)')
    expect(resolveCapabilityLabel(capabilities, 'state_l2')).toBe('State (state_l2)')
  })

  it('should not disambiguate when display name is unique', () => {
    expect(resolveCapabilityLabel(capabilities, 'brightness')).toBe('Brightness')
  })

  it('should respect custom names (already merged into displayName by backend)', () => {
    const customCapabilities: DeviceCapabilityResponse[] = [
      {
        capabilityKey: 'state_l1',
        displayName: 'Main Light',
        friendlyName: 'Main Light',
        isControllable: true,
        unit: null,
        allowedValues: null,
      },
      {
        capabilityKey: 'state_l2',
        displayName: 'State',
        friendlyName: null,
        isControllable: true,
        unit: null,
        allowedValues: null,
      },
    ]

    expect(resolveCapabilityLabel(customCapabilities, 'state_l1')).toBe('Main Light')
    expect(resolveCapabilityLabel(customCapabilities, 'state_l2')).toBe('State')
  })

  it('should disambiguate if custom names happen to be the same', () => {
    const duplicateCustom: DeviceCapabilityResponse[] = [
      {
        capabilityKey: 'state_l1',
        displayName: 'Main Light',
        friendlyName: 'Main Light',
        isControllable: true,
        unit: null,
        allowedValues: null,
      },
      {
        capabilityKey: 'state_l2',
        displayName: 'Main Light',
        friendlyName: 'Main Light',
        isControllable: true,
        unit: null,
        allowedValues: null,
      },
    ]

    expect(resolveCapabilityLabel(duplicateCustom, 'state_l1')).toBe('Main Light (state_l1)')
    expect(resolveCapabilityLabel(duplicateCustom, 'state_l2')).toBe('Main Light (state_l2)')
  })
})
