import { describe, it, expect } from 'vitest'
import type { TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'
import { computeRoomStatus } from './roomAggregates'

interface Cap { key: string; kind: string; controllable?: boolean; label?: string }
function dev(p: {
  id?: string
  deviceType: string
  freshness?: string
  availability?: string
  silent?: boolean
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
    availability: p.availability ?? 'Online',
    silent: p.silent ?? false,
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
    expect(occupied.presence).toEqual({ hasCapability: true, occupied: true, unavailable: 0 })

    const none = computeRoomStatus([sensor({ 'sensor.temperature': { kind: 'Number', number: 20 } }, [{ key: 'sensor.temperature', kind: 'Number' }])])
    expect(none.presence).toEqual({ hasCapability: false, occupied: false, unavailable: 0 })
  })

  it('raises alarm when any safety capability is detected (suffix match across device types)', () => {
    const alarm = computeRoomStatus([
      sensor({ 'sensor.leakDetected': { kind: 'Toggle', toggle: true } }, [{ key: 'sensor.leakDetected', kind: 'Toggle' }]),
      dev({ deviceType: 'SmokeCoDetector', caps: [{ key: 'smokecodetector.smokeDetected', kind: 'Toggle' }], state: { 'smokecodetector.smokeDetected': { kind: 'Toggle', toggle: false } } }),
    ])
    expect(alarm.safety).toEqual({ hasCapability: true, alarm: true, unavailable: 0 })
  })

  it('raises the safety alarm for a freeze but not for rain', () => {
    const detected = (key: string) =>
      sensor({ [key]: { kind: 'Toggle', toggle: true } }, [{ key, kind: 'Toggle' }])

    expect(computeRoomStatus([detected('sensor.freezeDetected')]).safety).toEqual({ hasCapability: true, alarm: true, unavailable: 0 })
    expect(computeRoomStatus([detected('sensor.rainDetected')]).safety).toEqual({ hasCapability: false, alarm: false, unavailable: 0 })
  })

  it.each([
    { alarm: 'critical', raised: true },
    { alarm: 'normal', raised: false },
    { alarm: 'warning', raised: false },
  ])('takes a $alarm detector alarm state into the safety alarm', ({ alarm, raised }) => {
    const detector = dev({
      deviceType: 'SmokeCoDetector',
      caps: [
        { key: 'smokecodetector.coDetected', kind: 'Toggle' },
        { key: 'smokecodetector.alarmState', kind: 'Enum' },
      ],
      state: {
        'smokecodetector.coDetected': { kind: 'Toggle', toggle: false },
        'smokecodetector.alarmState': { kind: 'Enum', text: alarm },
      },
    })

    expect(computeRoomStatus([detector]).safety.alarm).toBe(raised)
  })

  it('counts lights on/total, battery-low and unavailable devices', () => {
    const devices = [
      dev({ deviceType: 'Light', caps: [{ key: 'light.isOn', kind: 'Toggle' }], state: { 'light.isOn': { kind: 'Toggle', toggle: true } } }),
      dev({ deviceType: 'Light', caps: [{ key: 'light.isOn', kind: 'Toggle' }], state: { 'light.isOn': { kind: 'Toggle', toggle: false } } }),
      dev({ deviceType: 'Valve', freshness: 'stale', caps: [{ key: 'valve.batteryLow', kind: 'Toggle' }], state: { 'valve.batteryLow': { kind: 'Toggle', toggle: true } } }),
      dev({ deviceType: 'Sensor', freshness: 'offline', availability: 'Offline', caps: [{ key: 'sensor.temperature', kind: 'Number' }], state: { 'sensor.temperature': { kind: 'Number', number: 19 } } }),
    ]
    const status = computeRoomStatus(devices)
    expect(status.lights).toEqual({ on: 1, total: 2 })
    expect(status.health).toEqual({ unavailable: 1, batteryLow: 1, total: 4 })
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

  it('counts a presence sensor that declares presence but never reported as unavailable, not as an empty room', () => {
    const result = computeRoomStatus([
      sensor({}, [{ key: 'sensor.presenceDetected', kind: 'Toggle' }]),
    ])
    expect(result.presence).toEqual({ hasCapability: true, occupied: false, unavailable: 1 })
  })

  it('does not call a room occupied from the last motion of a sensor that no longer answers', () => {
    const motion = (id: string, on: boolean, overrides: Partial<Parameters<typeof dev>[0]> = {}) =>
      dev({ id, deviceType: 'Sensor', caps: [{ key: 'sensor.motionDetected', kind: 'Toggle' }], state: { 'sensor.motionDetected': { kind: 'Toggle', toggle: on } }, ...overrides })

    expect(computeRoomStatus([motion('dead', true, { silent: true })]).presence).toEqual({ hasCapability: true, occupied: false, unavailable: 1 })
    expect(computeRoomStatus([motion('dead', false, { silent: true }), motion('live', true)]).presence).toEqual({ hasCapability: true, occupied: true, unavailable: 1 })
  })

  it('leaves devices that do not answer out of the temperature and the humidity', () => {
    const climate = (id: string, celsius: number, humidity: number, overrides: Partial<Parameters<typeof dev>[0]> = {}) =>
      dev({
        id,
        deviceType: 'Sensor',
        caps: [{ key: 'sensor.temperature', kind: 'Number' }, { key: 'sensor.humidity', kind: 'Number' }],
        state: { 'sensor.temperature': { kind: 'Number', number: celsius }, 'sensor.humidity': { kind: 'Number', number: humidity } },
        ...overrides,
      })

    const status = computeRoomStatus([climate('live', 21, 40), climate('silent', 5, 90, { silent: true }), climate('offline', 35, 10, { availability: 'Offline' })])

    expect(status.temperature).toEqual({ avg: 21, min: 21, max: 21, count: 1 })
    expect(status.humidity).toEqual({ avg: 40, count: 1 })
  })

  describe('safety of a sensor that does not answer', () => {
    const leakCap = { key: 'sensor.leakDetected', kind: 'Toggle' }
    const tamperCap = { key: 'sensor.tamperDetected', kind: 'Toggle' }
    const toggle = (value: boolean) => ({ kind: 'Toggle', toggle: value })
    const leak = (overrides: Partial<Parameters<typeof dev>[0]> = {}) =>
      dev({ deviceType: 'Sensor', caps: [leakCap], state: { 'sensor.leakDetected': toggle(false) }, ...overrides })

    it.each([
      { name: 'offline with its last value still on the page', device: leak({ availability: 'Offline' }) },
      { name: 'orphaned', device: leak({ availability: 'Orphaned' }) },
      { name: 'silent', device: leak({ silent: true }) },
      { name: 'online but never reported', device: leak({ state: undefined }) },
      { name: 'online with a state that lacks the safety value', device: leak({ state: {} }) },
    ])('counts it as unavailable: $name', ({ device }) => {
      expect(computeRoomStatus([device]).safety).toEqual({ hasCapability: true, alarm: false, unavailable: 1 })
    })

    describe('once the list was read again and carries no state for it', () => {
      const offline = (deviceType: string, caps?: Cap[], id = deviceType) => dev({ id, deviceType, availability: 'Offline', caps })
      const numberCap = { key: 'sensor.temperature', kind: 'Number' }
      const motionCap = { key: 'sensor.motionDetected', kind: 'Toggle' }

      it('counts a sensor whose definition names a hazard', () => {
        expect(computeRoomStatus([offline('Sensor', [leakCap], 'leak')]).safety).toEqual({ hasCapability: true, alarm: false, unavailable: 1 })
      })

      it('counts a presence sensor for presence and a thermometer for neither', () => {
        const status = computeRoomStatus([offline('Sensor', [motionCap], 'motion'), offline('Sensor', [numberCap], 'thermometer')])
        expect(status.presence).toEqual({ hasCapability: true, occupied: false, unavailable: 1 })
        expect(status.safety).toEqual({ hasCapability: false, alarm: false, unavailable: 0 })
        expect(status.health.unavailable).toBe(2)
      })

      it('knows a smoke or gas detector that never declared anything by its type', () => {
        expect(computeRoomStatus([offline('SmokeCoDetector'), offline('GasDetector')]).safety).toEqual({ hasCapability: true, alarm: false, unavailable: 2 })
      })

      it('keeps a detector that declares no hazard reading out of "clear"', () => {
        const smoke = offline('SmokeCoDetector', [{ key: 'smokecodetector.coPpm', kind: 'Number' }])
        const gas = offline('GasDetector', [{ key: 'gasdetector.batteryLow', kind: 'Toggle' }])

        expect(computeRoomStatus([leak(), smoke, gas]).safety).toEqual({ hasCapability: true, alarm: false, unavailable: 2 })
        expect(computeRoomStatus([{ ...smoke, retiredAtUtc: '2026-03-31T18:00:00Z' }]).safety.hasCapability).toBe(false)
      })

      it('expects nothing of a detector that was retired', () => {
        const retired = { ...offline('SmokeCoDetector'), retiredAtUtc: '2026-03-31T18:00:00Z' }
        expect(computeRoomStatus([retired]).safety).toEqual({ hasCapability: false, alarm: false, unavailable: 0 })
      })

      it('does not call the room clear while it is not known what a sensor watches', () => {
        const status = computeRoomStatus([leak(), offline('Sensor', undefined, 'undeclared')])
        expect(status.safety).toEqual({ hasCapability: true, alarm: false, unavailable: 1 })
      })
    })

    it('keeps the alarm of a sensor that stopped answering during it', () => {
      const device = leak({ availability: 'Offline', state: { 'sensor.leakDetected': toggle(true) } })
      expect(computeRoomStatus([device]).safety.alarm).toBe(true)
    })

    it('counts sensors, not capabilities', () => {
      const detector = dev({
        deviceType: 'SmokeCoDetector',
        availability: 'Offline',
        caps: [{ key: 'smokecodetector.smokeDetected', kind: 'Toggle' }, { key: 'smokecodetector.coDetected', kind: 'Toggle' }],
      })
      expect(computeRoomStatus([detector]).safety.unavailable).toBe(1)
    })

    it('needs every hazard a sensor watches to have a value', () => {
      const detector = dev({
        deviceType: 'SmokeCoDetector',
        caps: [{ key: 'smokecodetector.smokeDetected', kind: 'Toggle' }, { key: 'smokecodetector.coDetected', kind: 'Toggle' }],
        state: { 'smokecodetector.smokeDetected': toggle(false) },
      })
      expect(computeRoomStatus([detector]).safety.unavailable).toBe(1)
    })

    it('does not call a working leak sensor unavailable because its tamper switch never reported', () => {
      expect(computeRoomStatus([leak({ caps: [leakCap, tamperCap] })]).safety).toEqual({ hasCapability: true, alarm: false, unavailable: 0 })
      expect(computeRoomStatus([leak({ caps: [tamperCap], state: {} })]).safety.unavailable).toBe(1)
    })
  })

  it('returns empty rollups for an empty room', () => {
    const status = computeRoomStatus([])
    expect(status.temperature).toEqual({ avg: null, min: null, max: null, count: 0 })
    expect(status.humidity).toEqual({ avg: null, count: 0 })
    expect(status.lights).toEqual({ on: 0, total: 0 })
  })
})
