import { render, screen } from '@testing-library/react'
import { describe, it, expect } from 'vitest'
import { TemperatureSensorDisplay } from './TemperatureSensorDisplay'
import { SENSOR_TREATMENTS } from './sensorCapabilityTreatments'
import type { TypedSensorDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'

const mockDevice: TypedSensorDevice = {
  id: 'test-soil-probe',
  deviceType: 'Sensor',
  sourceId: 'src-soil',
  friendlyName: 'Czujnik wilgotnosci 1',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-08-22T18:00:00Z',
  lastSeenAtUtc: '2026-08-22T18:00:00Z',
  freshness: 'Fresh',
  isControllable: false,
  effectiveAccess: {
    deviceId: 'test-soil-probe',
    canView: true,
    canControl: false,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  unmappedProperties: [],
}

function cap(key: string, label: string, unit: string): CapabilityAvailability {
  return { key, kind: CapabilityKind.Number, controllable: false, label, unit }
}

const probeCaps: CapabilityAvailability[] = [
  cap('sensor.temperature', 'Temperature', 'celsius'),
  cap('sensor.humidity', 'Humidity', 'percent'),
  cap('sensor.illuminance', 'Illuminance', 'lux'),
  cap('sensor.batteryLevel', 'Battery level', 'percent'),
  cap('sensor.soilMoisture', 'Soil moisture', 'percent'),
]

function probe(soilPercent: number | null): TypedSensorDevice {
  return {
    ...mockDevice,
    availabilityDescriptor: { deviceType: 'Sensor', capabilities: probeCaps },
    canonicalState: {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 16.3 },
      'sensor.humidity': { kind: CapabilityKind.Number, number: 90 },
      'sensor.illuminance': { kind: CapabilityKind.Number, number: 0 },
      'sensor.batteryLevel': { kind: CapabilityKind.Number, number: 100 },
      'sensor.soilMoisture':
        soilPercent === null ? null : { kind: CapabilityKind.Number, number: soilPercent },
    } as Record<string, CanonicalCapabilityStateValue | null>,
  }
}

function toneOf(soilPercent: number | null) {
  const treatment = SENSOR_TREATMENTS['sensor.soilMoisture']
  const entry = {
    key: 'sensor.soilMoisture',
    label: 'Soil moisture',
    kind: CapabilityKind.Number,
    unit: 'percent',
    value: soilPercent === null ? null : { kind: CapabilityKind.Number, number: soilPercent },
  }
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  return treatment.tone!(entry as any)
}

describe('soil moisture — the watering scale', () => {
  it('is dry-red below 20%', () => {
    expect(toneOf(12).fg).toBe('error.main')
  })

  it('is amber between 20% and 40%', () => {
    expect(toneOf(34).fg).toBe('warning.main')
  })

  it('is green between 40% and 80%', () => {
    expect(toneOf(55).fg).toBe('success.main')
  })

  it('is a distinct wet tone above 80%, not the same green as "fine"', () => {
    expect(toneOf(100).fg).not.toBe('success.main')
    expect(toneOf(100).bg).toBe('info.50')
  })

  it('breaks bands at exactly 20, 40 and 80', () => {
    expect(toneOf(19.9).fg).toBe('error.main')
    expect(toneOf(20).fg).toBe('warning.main')
    expect(toneOf(39.9).fg).toBe('warning.main')
    expect(toneOf(40).fg).toBe('success.main')
    expect(toneOf(80).fg).toBe('success.main')
    expect(toneOf(80.1).bg).toBe('info.50')
  })

  it('claims no band for a declared-but-unreported reading', () => {
    expect(toneOf(null).fg).toBe('text.disabled')
  })
})

describe('soil moisture — position in the display', () => {
  it('renders at all, despite being declared last', () => {
    render(<TemperatureSensorDisplay device={probe(34)} />)
    expect(screen.getByTestId('sensor-soilMoisture')).toHaveTextContent('34')
  })

  it('leads the environment readings rather than trailing them', () => {
    render(<TemperatureSensorDisplay device={probe(34)} />)

    const tiles = screen.getAllByTestId(/^sensor-/)
    const keys = tiles.map((tile) => tile.getAttribute('data-testid'))

    expect(keys.indexOf('sensor-soilMoisture')).toBeLessThan(keys.indexOf('sensor-temperature'))
    expect(keys.indexOf('sensor-soilMoisture')).toBeLessThan(keys.indexOf('sensor-humidity'))
    expect(keys.indexOf('sensor-soilMoisture')).toBeLessThan(keys.indexOf('sensor-illuminance'))
  })

  it('leaves a sensor without soil moisture ordered as before', () => {
    const thermometer: TypedSensorDevice = {
      ...mockDevice,
      availabilityDescriptor: {
        deviceType: 'Sensor',
        capabilities: [cap('sensor.temperature', 'Temperature', 'celsius'), cap('sensor.humidity', 'Humidity', 'percent')],
      },
      canonicalState: {
        'sensor.temperature': { kind: CapabilityKind.Number, number: 21.4 },
        'sensor.humidity': { kind: CapabilityKind.Number, number: 48 },
      } as Record<string, CanonicalCapabilityStateValue | null>,
    }

    render(<TemperatureSensorDisplay device={thermometer} />)

    const keys = screen.getAllByTestId(/^sensor-/).map((tile) => tile.getAttribute('data-testid'))
    expect(keys.indexOf('sensor-temperature')).toBeLessThan(keys.indexOf('sensor-humidity'))
  })
})
