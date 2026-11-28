import { describe, it, expect } from 'vitest'
import type { TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'
import { groupRoomDevices } from './roomDeviceGrouping'

const dev = (deviceType: string, friendlyName: string): TypedDeviceSummary =>
  ({ id: friendlyName, deviceType, friendlyName } as unknown as TypedDeviceSummary)

describe('groupRoomDevices', () => {
  it('returns only non-empty groups in the defined order', () => {
    const groups = groupRoomDevices([
      dev('Sensor', 'Air'),
      dev('Light', 'Lamp'),
      dev('Cover', 'Curtain'),
    ])
    expect(groups.map((g) => g.key)).toEqual(['lighting', 'covers', 'sensors'])
  })

  it('buckets climate-family devices together and sorts within a group by name', () => {
    const groups = groupRoomDevices([
      dev('Fan', 'Ceiling Fan'),
      dev('Valve', 'Radiator Valve'),
      dev('Climate', 'Thermostat'),
    ])
    const climate = groups.find((g) => g.key === 'climate')!
    expect(climate.label).toBe('Climate & comfort')
    expect(climate.devices.map((d) => d.friendlyName)).toEqual(['Ceiling Fan', 'Radiator Valve', 'Thermostat'])
  })

  it('returns groups in canonical order regardless of input device order', () => {
    const groups = groupRoomDevices([
      dev('Sensor', 'Motion'),
      dev('Cover', 'Curtain'),
      dev('Light', 'Lamp'),
    ])
    expect(groups.map((g) => g.key)).toEqual(['lighting', 'covers', 'sensors'])
  })

  it('groups a Camera with the security devices, not into "other"', () => {
    const groups = groupRoomDevices([dev('Camera', 'Front Door'), dev('AlarmControlPanel', 'Alarm')])
    expect(groups.map((g) => g.key)).toEqual(['safety'])
    expect(groups[0].devices.map((d) => d.friendlyName)).toEqual(['Alarm', 'Front Door'])
  })

  it('puts unknown/unmatched types into "other"', () => {
    const groups = groupRoomDevices([dev('Coordinator', 'Hub'), dev('Banana', 'Mystery')])
    expect(groups.map((g) => g.key)).toEqual(['other'])
    expect(groups[0].devices).toHaveLength(2)
  })

  it('groups a switch the household shows as a light under Lighting', () => {
    const shownAsLight = {
      ...dev('Switch', 'Lamp socket'),
      basicTilePreferences: { quickAction: 'auto', stateLine: 'auto', visibility: 'auto', presentsAs: 'light' },
    } as TypedDeviceSummary
    const groups = groupRoomDevices([shownAsLight, dev('Switch', 'Wall')])
    expect(groups.find((g) => g.key === 'lighting')?.devices.map((d) => d.friendlyName)).toEqual(['Lamp socket'])
    expect(groups.find((g) => g.key === 'plugs')?.devices.map((d) => d.friendlyName)).toEqual(['Wall'])
  })
})
