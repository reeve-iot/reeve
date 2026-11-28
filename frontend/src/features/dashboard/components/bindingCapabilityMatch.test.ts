import { describe, it, expect } from 'vitest'
import { capabilityKeysMatching, filterDevicesByCapability } from './bindingCapabilityMatch'

const device = (friendlyName: string, ...keys: string[]) => ({
  id: friendlyName,
  friendlyName,
  availabilityDescriptor: { capabilities: keys.map((key) => ({ key })) },
})

describe('capabilityKeysMatching', () => {
  it('expands a watt capability to every watt descriptor in the catalog', () => {
    const keys = capabilityKeysMatching('sensor.power')

    expect(keys.has('sensor.power')).toBe(true)
    expect(keys.has('outlet.power.power')).toBe(true)
  })

  it('expands symmetrically — a binding written as outlet.power.power accepts sensor.power', () => {
    const keys = capabilityKeysMatching('outlet.power.power')

    expect(keys.has('outlet.power.power')).toBe(true)
    expect(keys.has('sensor.power')).toBe(true)
  })

  it('does not conflate neighbouring electrical units', () => {
    const keys = capabilityKeysMatching('sensor.power')

    expect(keys.has('outlet.power.voltage')).toBe(false)
    expect(keys.has('outlet.power.current')).toBe(false)
    expect(keys.has('outlet.power.energy')).toBe(false)
    expect(keys.has('sensor.energy')).toBe(false)
  })

  it('falls back to exact match for a key the catalog does not declare', () => {
    const keys = capabilityKeysMatching('vendor.madeUpKey')

    expect([...keys]).toEqual(['vendor.madeUpKey'])
  })

  it('does not widen a capability the catalog declares without a unit', () => {
    const keys = capabilityKeysMatching('sensor.contactOpen')

    expect([...keys]).toEqual(['sensor.contactOpen'])
  })
})

describe('filterDevicesByCapability', () => {
  const outlet = device('Gniazdko Pralka', 'outlet.power.power', 'outlet.power.voltage', 'outlet.power.energy')
  const powerSensor = device('Clamp Meter', 'sensor.power')
  const thermostat = device('Termostat Salon', 'climate.currentTemperature', 'climate.targetTemperature')
  const button = device('Przycisk Balkon', 'scenecontroller.channels')

  it('offers an outlet.power.power device for a sensor.power binding', () => {
    const result = filterDevicesByCapability([outlet, thermostat, button], 'sensor.power')

    expect(result.map((d) => d.friendlyName)).toEqual(['Gniazdko Pralka'])
  })

  it('still offers a device publishing the exact requested key', () => {
    const result = filterDevicesByCapability([powerSensor, thermostat], 'sensor.power')

    expect(result.map((d) => d.friendlyName)).toEqual(['Clamp Meter'])
  })

  it('excludes devices that measure nothing in the requested unit', () => {
    const result = filterDevicesByCapability([thermostat, button], 'sensor.power')

    expect(result).toEqual([])
  })

  it('returns every device when the binding names no capability', () => {
    const all = [outlet, thermostat, button]

    expect(filterDevicesByCapability(all, undefined)).toEqual(all)
  })

  it('ignores capability rows, which the device list does not carry', () => {
    const rowsOnly = { id: 'y', friendlyName: 'Old Meter', capabilities: [{ capabilityKey: 'sensor.power' }] }

    expect(filterDevicesByCapability([rowsOnly], 'sensor.power')).toEqual([])
  })

  it('tolerates a device that reports no capabilities at all', () => {
    const capabilityless = { id: 'x', friendlyName: 'Coordinator' }

    expect(filterDevicesByCapability([capabilityless], 'sensor.power')).toEqual([])
  })
})
