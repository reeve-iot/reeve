import { describe, expect, it } from 'vitest'

import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../contracts/capabilityAvailability'
import type { HomeElectricityCount } from '../../contracts/generated/dashboards'
import { summariseCurrentDraw } from './energyOverviewModel'

const WATTS: Record<string, number> = { M: 10, W: 2, G: 5, F: 3, C: 4, S: 6, P: 2 }

function device(name: string, watts: number = WATTS[name] ?? 0): TypedDeviceSummary {
  return {
    id: name,
    friendlyName: name,
    canonicalState: { 'sensor.power': { kind: CapabilityKind.Number, number: watts } },
  } as unknown as TypedDeviceSummary
}

function draw(readings: string): HomeElectricityCount {
  return {
    basis: 'AllDevices',
    readings: [...readings].map((name) => ({ deviceId: name, deviceName: name, property: 'sensor.power' })),
    silentMains: [],
    loneMeters: [],
  }
}

describe('the draw of the home over the layouts the server answers for', () => {
  it.each([
    ['A garage', 'MWGF', 'M', '', 10],
    ['A2 silent main', 'MWGF', 'W', 'M', 2],
    ['B forgotten parent', 'MWGF', 'FGMW', '', 20],
    ['C only the washing machine', 'WFG', 'FGW', '', 10],
    ['D whole-home meter and loose plugs', 'MWF', 'FMW', '', 15],
    ['E garage with a sub-meter', 'MWGCF', 'GM', '', 15],
    ['E2 silent garage', 'MWGCF', 'CM', 'G', 14],
    ['H three levels', 'MSPF', 'M', '', 10],
    ['H2 silent main', 'MSPF', 'S', 'M', 6],
    ['H3 two silent levels', 'MSPF', 'FMPS', 'MS', 5],
    ['I excluded main', 'MWF', 'FMW', '', 15],
    ['J hidden main', 'WGF', 'FGW', '', 10],
    ['K no meters', 'WF', 'FW', '', 5],
  ])('%s', (_home, present, readings, unavailable, watts) => {
    const devices = [...present].map((name) => device(name))

    expect(summariseCurrentDraw(devices, new Set(unavailable), draw(readings)).totalWatts).toBe(watts)
  })

  it('leaves out a device whose draw is negative and a reading the device does not carry', () => {
    const counted = draw('MWF')
    const absent = { deviceId: 'M', deviceName: 'M', property: 'outlet.power.power' }

    const summary = summariseCurrentDraw(
      [device('M'), device('W', -4), device('F')],
      new Set(),
      { ...counted, readings: [...counted.readings, absent] },
    )

    expect(summary.totalWatts).toBe(13)
  })

  it('adds up the listed readings and not what the main meters would suggest', () => {
    const summary = summariseCurrentDraw([device('M'), device('W')], new Set(), draw('W'), [
      { deviceId: 'M', sourceProperty: 'sensor.energy', subMeterDeviceIds: [] },
    ])

    expect(summary.totalWatts).toBe(2)
  })

  it('has no draw without an answer from the server', () => {
    expect(summariseCurrentDraw([device('M')], new Set(), null).totalWatts).toBeNull()
  })
})
