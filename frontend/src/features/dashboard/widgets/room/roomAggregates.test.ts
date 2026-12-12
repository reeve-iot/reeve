import { describe, it, expect } from 'vitest'
import type { TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'
import { computeRoomStatus } from './roomAggregates'

interface Cap { key: string; kind: string; controllable?: boolean; label?: string }
function dev(p: {
  id?: string
  deviceType: string
  freshness?: string
  canControl?: boolean
  caps?: Cap[]
  state?: Record<string, unknown>
}): TypedDeviceSummary {
  return {
    id: p.id ?? p.deviceType,
    deviceType: p.deviceType,
    friendlyName: p.id ?? p.deviceType,
    roomId: 'room-1',
    freshness: p.freshness ?? 'fresh',
    effectiveAccess: { canControl: p.canControl ?? true, canView: true },
    availabilityDescriptor: p.caps
      ? { capabilities: p.caps.map((c) => ({ controllable: true, label: c.key, ...c })) }
      : null,
    canonicalState: p.state ?? null,
  } as unknown as TypedDeviceSummary
}

const sensor = (state: Record<string, unknown>, caps: Cap[]) =>
  dev({ deviceType: 'Sensor', caps, state })

describe('computeRoomStatus', () => {
  it('averages temperature across sensor and climate devices and ignores targets', () => {
    const devices = [
      sensor({ 'sensor.temperature': { kind: 'Number', number: 20 } }, [{ key: 'sensor.temperature', kind: 'Number' }]),
      dev({
        deviceType: 'Climate',
        caps: [
          { key: 'climate.currentTemperature', kind: 'Number' },
          { key: 'climate.targetTemperature', kind: 'Number' },
        ],
        state: {
          'climate.currentTemperature': { kind: 'Number', number: 24 },
          'climate.targetTemperature': { kind: 'Number', number: 30 },
        },
      }),
    ]
    const status = computeRoomStatus(devices)
    expect(status.temperature).toEqual({ avg: 22, min: 20, max: 24, count: 2 })
  })

  it('leaves a device the household excludes out of the temperature, and only out of the temperature', () => {
    const bathroom = {
      ...sensor(
        { 'sensor.temperature': { kind: 'Number', number: 21.5 }, 'sensor.humidity': { kind: 'Number', number: 60 } },
        [{ key: 'sensor.temperature', kind: 'Number' }, { key: 'sensor.humidity', kind: 'Number' }],
      ),
      id: 'bathroom',
    }
    const tank = dev({
      id: 'tank',
      deviceType: 'WaterHeater',
      caps: [{ key: 'waterheater.currentTemperature', kind: 'Number' }],
      state: { 'waterheater.currentTemperature': { kind: 'Number', number: 52.5 } },
    })

    expect(computeRoomStatus([bathroom, tank]).temperature.avg).toBe(37)
    const status = computeRoomStatus([bathroom, { ...tank, excludeFromAverageTemperature: true }])
    expect(status.temperature).toEqual({ avg: 21.5, min: 21.5, max: 21.5, count: 1 })
    expect(status.humidity).toEqual({ avg: 60, count: 1 })
    expect(status.health.total).toBe(2)
  })

  it('reports no temperature when every reading in the room is excluded', () => {
    const tank = {
      ...dev({
        deviceType: 'WaterHeater',
        caps: [{ key: 'waterheater.currentTemperature', kind: 'Number' }],
        state: { 'waterheater.currentTemperature': { kind: 'Number', number: 52.5 } },
      }),
      excludeFromAverageTemperature: true,
    }
    expect(computeRoomStatus([tank]).temperature).toEqual({ avg: null, min: null, max: null, count: 0 })
  })

  it('averages humidity from current/sensor humidity and ignores targetHumidity', () => {
    const devices = [
      sensor({ 'sensor.humidity': { kind: 'Number', number: 40 } }, [{ key: 'sensor.humidity', kind: 'Number' }]),
      dev({
        deviceType: 'Humidifier',
        caps: [{ key: 'humidifier.targetHumidity', kind: 'Number' }],
        state: { 'humidifier.targetHumidity': { kind: 'Number', number: 80 } },
      }),
    ]
    const status = computeRoomStatus(devices)
    expect(status.humidity).toEqual({ avg: 40, count: 1 })
  })

  it('reports presence capability and occupied flag', () => {
    const occupied = computeRoomStatus([
      sensor({ 'sensor.presenceDetected': { kind: 'Toggle', toggle: true } }, [{ key: 'sensor.presenceDetected', kind: 'Toggle' }]),
    ])
    expect(occupied.presence).toEqual({ hasCapability: true, occupied: true })

    const none = computeRoomStatus([sensor({ 'sensor.temperature': { kind: 'Number', number: 20 } }, [{ key: 'sensor.temperature', kind: 'Number' }])])
    expect(none.presence).toEqual({ hasCapability: false, occupied: false })
  })

  it('raises alarm when any safety capability is detected (suffix match across device types)', () => {
    const alarm = computeRoomStatus([
      sensor({ 'sensor.leakDetected': { kind: 'Toggle', toggle: true } }, [{ key: 'sensor.leakDetected', kind: 'Toggle' }]),
      dev({ deviceType: 'SmokeCoDetector', caps: [{ key: 'smokecodetector.smokeDetected', kind: 'Toggle' }], state: { 'smokecodetector.smokeDetected': { kind: 'Toggle', toggle: false } } }),
    ])
    expect(alarm.safety).toEqual({ hasCapability: true, alarm: true })
  })

  it('raises the safety alarm for a freeze but not for rain', () => {
    const detected = (key: string) =>
      sensor({ [key]: { kind: 'Toggle', toggle: true } }, [{ key, kind: 'Toggle' }])

    expect(computeRoomStatus([detected('sensor.freezeDetected')]).safety).toEqual({ hasCapability: true, alarm: true })
    expect(computeRoomStatus([detected('sensor.rainDetected')]).safety).toEqual({ hasCapability: false, alarm: false })
  })

  it('counts lights on/total and battery-low and freshness health', () => {
    const devices = [
      dev({ deviceType: 'Light', caps: [{ key: 'light.isOn', kind: 'Toggle' }], state: { 'light.isOn': { kind: 'Toggle', toggle: true } } }),
      dev({ deviceType: 'Light', caps: [{ key: 'light.isOn', kind: 'Toggle' }], state: { 'light.isOn': { kind: 'Toggle', toggle: false } } }),
      dev({ deviceType: 'Valve', freshness: 'stale', caps: [{ key: 'valve.batteryLow', kind: 'Toggle' }], state: { 'valve.batteryLow': { kind: 'Toggle', toggle: true } } }),
      dev({ deviceType: 'Sensor', freshness: 'offline', caps: [{ key: 'sensor.temperature', kind: 'Number' }], state: { 'sensor.temperature': { kind: 'Number', number: 19 } } }),
    ]
    const status = computeRoomStatus(devices)
    expect(status.lights).toEqual({ on: 1, total: 2 })
    expect(status.health).toEqual({ offline: 1, stale: 1, batteryLow: 1, total: 4 })
  })

  it('counts a switch the household shows as a light, on when a gang is on', () => {
    const shownAsLight = { quickAction: 'auto', stateLine: 'auto', visibility: 'auto', presentsAs: 'light' }
    const wallSwitch = (on: boolean, prefs: unknown) => ({
      ...dev({ deviceType: 'Switch', state: { 'switch.channels[1].isOn': { kind: 'Toggle', toggle: on } } }),
      basicTilePreferences: prefs,
    }) as unknown as TypedDeviceSummary

    const status = computeRoomStatus([wallSwitch(true, shownAsLight), wallSwitch(false, shownAsLight), wallSwitch(true, null)])

    expect(status.lights).toEqual({ on: 1, total: 2 })
  })

  it('registers presence capability even when state is empty (declared but no value yet)', () => {
    const result = computeRoomStatus([
      sensor({}, [{ key: 'sensor.presenceDetected', kind: 'Toggle' }]),
    ])
    expect(result.presence).toEqual({ hasCapability: true, occupied: false })
  })

  it('returns empty rollups for an empty room', () => {
    const status = computeRoomStatus([])
    expect(status.temperature).toEqual({ avg: null, min: null, max: null, count: 0 })
    expect(status.humidity).toEqual({ avg: null, count: 0 })
    expect(status.lights).toEqual({ on: 0, total: 0 })
  })
})
