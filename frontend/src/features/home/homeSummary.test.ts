import { describe, expect, it } from 'vitest'

import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { NO_MAIN_METERS, type MainMeters } from '../energy/energyOverviewModel'
import { summariseHome } from './homeSummary'

type State = Record<string, { kind: string; toggle?: boolean; number?: number }>

function device(id: string, deviceType: string, canonicalState: State, roomName: string | null = null) {
  return { id, deviceType, friendlyName: `Device ${id}`, roomName, canonicalState } as unknown as TypedDeviceSummary
}

const none = new Set<string>()
const light = (id: string, on: boolean, room: string | null) =>
  device(id, 'Light', { 'light.isOn': { kind: 'Toggle', toggle: on } }, room)

describe('summariseHome', () => {
  it('counts lights that are on and names their rooms once', () => {
    const summary = summariseHome(
      [light('a', true, 'Salon'), light('b', true, 'Salon'), light('c', true, 'Bedroom'), light('d', false, 'Hall')],
      none,
    )
    expect(summary.lights).toEqual({ onCount: 3, rooms: ['Salon', 'Bedroom'] })
  })

  it('counts a switch the household shows as a light, on when any of its gangs is on', () => {
    const wallSwitch = (id: string, gangs: boolean[], presentsAs?: 'light', room: string | null = 'Hall') => ({
      ...device(
        id,
        'Switch',
        Object.fromEntries(gangs.map((on, index) => [`switch.channels[${index + 1}].isOn`, { kind: 'Toggle', toggle: on }])),
        room,
      ),
      basicTilePreferences: presentsAs === undefined ? null : { quickAction: 'auto', stateLine: 'auto', visibility: 'auto', presentsAs },
    }) as unknown as TypedDeviceSummary

    const summary = summariseHome(
      [wallSwitch('a', [false, true], 'light'), wallSwitch('b', [false], 'light', 'Kitchen'), wallSwitch('c', [true])],
      none,
    )

    expect(summary.lights).toEqual({ onCount: 1, rooms: ['Hall'] })
  })

  it('ignores an unavailable device', () => {
    const summary = summariseHome([light('a', true, 'Salon'), light('b', true, 'Hall')], new Set(['b']))
    expect(summary.lights?.onCount).toBe(1)
  })

  it('shows no lights card for a home without lights, or whose only lights are unavailable', () => {
    expect(summariseHome([], none).lights).toBeNull()
    expect(summariseHome([light('a', true, 'Salon')], new Set(['a'])).lights).toBeNull()
  })

  it('averages thermostats, and falls back to sensors only when there is no thermostat', () => {
    const thermostat = (id: string, celsius: number) =>
      device(id, 'Climate', { 'climate.currentTemperature': { kind: 'Number', number: celsius } })
    const sensor = device('s', 'Sensor', { 'sensor.temperature': { kind: 'Number', number: 10 } })

    expect(summariseHome([thermostat('a', 20), thermostat('b', 22), sensor], none).temperature).toEqual({
      celsius: 21,
      fromThermostats: true,
    })
    expect(summariseHome([sensor], none).temperature).toEqual({ celsius: 10, fromThermostats: false })
  })

  it('leaves a device the household excludes out of the average inside', () => {
    const thermostat = (id: string, celsius: number) =>
      device(id, 'Climate', { 'climate.currentTemperature': { kind: 'Number', number: celsius } })
    const excluded = <T extends TypedDeviceSummary>(entry: T): T => ({ ...entry, excludeFromAverageTemperature: true })
    const indoor = device('in', 'Sensor', { 'sensor.temperature': { kind: 'Number', number: 21 } })
    const outdoor = device('out', 'Sensor', { 'sensor.temperature': { kind: 'Number', number: 3 } })

    expect(summariseHome([indoor, outdoor], none).temperature).toEqual({ celsius: 12, fromThermostats: false })
    expect(summariseHome([indoor, excluded(outdoor)], none).temperature).toEqual({ celsius: 21, fromThermostats: false })
    expect(summariseHome([excluded(thermostat('a', 30)), indoor], none).temperature).toEqual({ celsius: 21, fromThermostats: false })
    expect(summariseHome([excluded(outdoor)], none).temperature).toBeNull()
  })

  it('counts every temperature reading behind the thermostats, a water heater included unless excluded', () => {
    const indoor = device('in', 'Sensor', { 'sensor.temperature': { kind: 'Number', number: 21 } })
    const tank = device('tank', 'WaterHeater', {
      'waterheater.currentTemperature': { kind: 'Number', number: 55 },
      'waterheater.targetTemperature': { kind: 'Number', number: 60 },
    })

    expect(summariseHome([indoor, tank], none).temperature).toEqual({ celsius: 38, fromThermostats: false })
    expect(
      summariseHome([indoor, { ...tank, excludeFromAverageTemperature: true }], none).temperature,
    ).toEqual({ celsius: 21, fromThermostats: false })
  })

  describe('a whole-home main meter', () => {
    const mains = device('mains', 'Sensor', { 'sensor.power': { kind: 'Number', number: 1446 } })
    const tv = device('tv', 'Outlet', { 'outlet.power.power': { kind: 'Number', number: 96 } })
    const coffee = device('coffee', 'Outlet', { 'outlet.power.power': { kind: 'Number', number: 3.2 } })
    const mainMeters: MainMeters = [{ deviceId: 'mains', sourceProperty: 'sensor.energy', subMeterDeviceIds: ['tv', 'coffee'] }]

    it('is the draw, and the plugs behind it are not added on top', () => {
      expect(summariseHome([mains, tv, coffee], none, mainMeters).powerWatts).toBe(1446)
    })

    it('also covers a powered device that has no meter of its own', () => {
      const fridge = device('fridge', 'Outlet', { 'outlet.power.power': { kind: 'Number', number: 80 } })
      expect(summariseHome([mains, tv, fridge], none, mainMeters).powerWatts).toBe(1446)
    })

    it('without one, every device is summed', () => {
      expect(summariseHome([mains, tv, coffee], none, NO_MAIN_METERS).powerWatts).toBeCloseTo(1545.2)
    })

    it('that is unavailable is replaced by the meters behind it', () => {
      const fridge = device('fridge', 'Outlet', { 'outlet.power.power': { kind: 'Number', number: 80 } })
      expect(summariseHome([mains, tv, coffee, fridge], new Set(['mains']), mainMeters).powerWatts).toBeCloseTo(99.2)
    })

    it('that is not reporting, beside one that is, is replaced by its own sub-meters only', () => {
      const garage = device('garage', 'Sensor', {})
      const charger = device('charger', 'Outlet', { 'outlet.power.power': { kind: 'Number', number: 2200 } })
      const twoMains: MainMeters = [
        ...mainMeters,
        { deviceId: 'garage', sourceProperty: 'sensor.energy', subMeterDeviceIds: ['charger'] },
      ]
      expect(summariseHome([mains, tv, coffee, garage, charger], none, twoMains).powerWatts).toBe(3646)
    })

    it('falls back to every device when nothing under the main meters reports', () => {
      const fridge = device('fridge', 'Outlet', { 'outlet.power.power': { kind: 'Number', number: 80 } })
      const lone: MainMeters = [{ deviceId: 'mains', sourceProperty: 'sensor.energy', subMeterDeviceIds: ['tv'] }]
      expect(summariseHome([mains, tv, fridge], new Set(['mains', 'tv']), lone).powerWatts).toBe(80)
    })

    it('that reads one power reading counts only that reading on its device', () => {
      const twoReadings = device('mains', 'Sensor', {
        'sensor.power': { kind: 'Number', number: 1446 },
        'outlet.power.power': { kind: 'Number', number: 500 },
      })
      const readsPower: MainMeters = [{ deviceId: 'mains', sourceProperty: 'sensor.power', subMeterDeviceIds: ['tv'] }]
      expect(summariseHome([twoReadings, tv], none, readsPower).powerWatts).toBe(1446)
      expect(summariseHome([twoReadings, tv], none, mainMeters).powerWatts).toBe(1946)
    })

    it('reports no draw while the main meters are still unknown', () => {
      expect(summariseHome([mains, tv, coffee], none, null).powerWatts).toBeNull()
    })
  })

  it('sums power and reports null when nothing measures it', () => {
    const outlet = (id: string, watts: number) =>
      device(id, 'Outlet', { 'outlet.power.power': { kind: 'Number', number: watts } })
    expect(summariseHome([outlet('a', 100), outlet('b', 23)], none).powerWatts).toBe(123)
    expect(summariseHome([light('a', true, null)], none).powerWatts).toBeNull()
  })

  it('lists the open contact sensors, and has no entry without a contact sensor', () => {
    const contact = (id: string, open: boolean) =>
      device(id, 'Sensor', { 'sensor.contactOpen': { kind: 'Toggle', toggle: open } })
    expect(summariseHome([contact('a', true), contact('b', false)], none).openings).toEqual({
      openNames: ['Device a'],
      openRooms: [null],
    })
    expect(summariseHome([light('a', true, null)], none).openings).toBeNull()
  })

  it('carries the room of each open contact beside its name', () => {
    const contact = (id: string, room: string | null) =>
      device(id, 'Sensor', { 'sensor.contactOpen': { kind: 'Toggle', toggle: true } }, room)
    expect(summariseHome([contact('a', 'Hall'), contact('b', ' '), contact('c', null)], none).openings).toEqual({
      openNames: ['Device a', 'Device b', 'Device c'],
      openRooms: ['Hall', null, null],
    })
  })
})
