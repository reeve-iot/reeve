import { render, screen } from '@testing-library/react'
import { describe, it, expect } from 'vitest'
import { TemperatureSensorDisplay } from './TemperatureSensorDisplay'
import type { TypedSensorDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'

const mockDevice: TypedSensorDevice = {
  id: 'test-sensor-hap-d1',
  deviceType: 'Sensor',
  sourceId: 'src-hap-d1',
  friendlyName: 'Test Sensor',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-06-08T12:00:00Z',
  lastSeenAtUtc: '2026-06-08T12:00:00Z',
  freshness: 'Fresh',
  isControllable: false,
  effectiveAccess: {
    deviceId: 'test-sensor-hap-d1',
    canView: true,
    canControl: false,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  unmappedProperties: [],
}

const tempCap: CapabilityAvailability = {
  key: 'sensor.temperature',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'Temperature',
  unit: 'celsius',
}

const co2Cap: CapabilityAvailability = {
  key: 'sensor.co2',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'CO₂',
  unit: 'ppm',
}

const pm25Cap: CapabilityAvailability = {
  key: 'sensor.pm25',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'PM2.5',
  unit: 'ug/m3',
}

const leakDetectedCap: CapabilityAvailability = {
  key: 'sensor.leakDetected',
  kind: CapabilityKind.Toggle,
  controllable: false,
  label: 'Leak',
}

const occupancyDetectedCap: CapabilityAvailability = {
  key: 'sensor.occupancyDetected',
  kind: CapabilityKind.Toggle,
  controllable: false,
  label: 'Occupancy',
}

const humidityCap: CapabilityAvailability = {
  key: 'sensor.humidity',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'Humidity',
  unit: 'percent',
  min: 0,
  max: 100,
}

const futureCap: CapabilityAvailability = {
  key: 'sensor.future',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'Future',
  unit: 'xyz',
}

function canonicalSensor(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedSensorDevice {
  return {
    ...mockDevice,
    availabilityDescriptor: { deviceType: 'Sensor', capabilities },
    canonicalState,
  }
}

describe('TemperatureSensorDisplay — airQuality + security capabilities render', () => {
  it('co2 renders with its value under the airQuality group', () => {
    const device = canonicalSensor([co2Cap], {
      'sensor.co2': { kind: CapabilityKind.Number, number: 750 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    const tile = screen.getByTestId('sensor-co2')
    expect(tile).toBeInTheDocument()
    expect(tile).toHaveTextContent('750')
  })

  it('pm25 renders with its value under the airQuality group', () => {
    const device = canonicalSensor([pm25Cap], {
      'sensor.pm25': { kind: CapabilityKind.Number, number: 18 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    const tile = screen.getByTestId('sensor-pm25')
    expect(tile).toBeInTheDocument()
    expect(tile).toHaveTextContent('18')
  })

  it('leakDetected=true renders "Wet" tile under security group', () => {
    const device = canonicalSensor([leakDetectedCap], {
      'sensor.leakDetected': { kind: CapabilityKind.Toggle, toggle: true },
    })
    render(<TemperatureSensorDisplay device={device} />)
    const tile = screen.getByTestId('sensor-leakDetected')
    expect(tile).toBeInTheDocument()
    expect(tile).toHaveTextContent('Wet')
  })

  it('leakDetected=false renders "Dry" tile under security group', () => {
    const device = canonicalSensor([leakDetectedCap], {
      'sensor.leakDetected': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<TemperatureSensorDisplay device={device} />)
    const tile = screen.getByTestId('sensor-leakDetected')
    expect(tile).toBeInTheDocument()
    expect(tile).toHaveTextContent('Dry')
  })

  it('occupancyDetected=true renders "Occupied" tile', () => {
    const device = canonicalSensor([occupancyDetectedCap], {
      'sensor.occupancyDetected': { kind: CapabilityKind.Toggle, toggle: true },
    })
    render(<TemperatureSensorDisplay device={device} />)
    const tile = screen.getByTestId('sensor-occupancyDetected')
    expect(tile).toBeInTheDocument()
    expect(tile).toHaveTextContent('Occupied')
  })

  it('occupancyDetected=false renders "Clear" tile', () => {
    const device = canonicalSensor([occupancyDetectedCap], {
      'sensor.occupancyDetected': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<TemperatureSensorDisplay device={device} />)
    const tile = screen.getByTestId('sensor-occupancyDetected')
    expect(tile).toBeInTheDocument()
    expect(tile).toHaveTextContent('Clear')
  })

  it('all four capabilities (co2, pm25, leakDetected, occupancyDetected) render together', () => {
    const device = canonicalSensor(
      [co2Cap, pm25Cap, leakDetectedCap, occupancyDetectedCap],
      {
        'sensor.co2': { kind: CapabilityKind.Number, number: 900 },
        'sensor.pm25': { kind: CapabilityKind.Number, number: 25 },
        'sensor.leakDetected': { kind: CapabilityKind.Toggle, toggle: false },
        'sensor.occupancyDetected': { kind: CapabilityKind.Toggle, toggle: true },
      },
    )
    render(<TemperatureSensorDisplay device={device} />)

    expect(screen.getByTestId('sensor-co2')).toHaveTextContent('900')
    expect(screen.getByTestId('sensor-pm25')).toHaveTextContent('25')

    expect(screen.getByTestId('sensor-leakDetected')).toHaveTextContent('Dry')
    expect(screen.getByTestId('sensor-occupancyDetected')).toHaveTextContent('Occupied')
  })
})

describe('TemperatureSensorDisplay — temp-only descriptor', () => {
  it('only temperature tile renders when descriptor lists only sensor.temperature', () => {
    const device = canonicalSensor([tempCap], {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 22.0 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    expect(screen.getByTestId('sensor-temperature')).toBeInTheDocument()
  })

  it('no co2 tile when sensor.co2 is not in the descriptor', () => {
    const device = canonicalSensor([tempCap], {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 22.0 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    expect(screen.queryByTestId('sensor-co2')).toBeNull()
  })

  it('no leak tile when sensor.leakDetected is not in the descriptor', () => {
    const device = canonicalSensor([tempCap], {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 22.0 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    expect(screen.queryByTestId('sensor-leakDetected')).toBeNull()
  })

  it('no occupancy tile when sensor.occupancyDetected is not in the descriptor', () => {
    const device = canonicalSensor([tempCap], {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 22.0 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    expect(screen.queryByTestId('sensor-occupancyDetected')).toBeNull()
  })

  it('no humidity tile when sensor.humidity is not in the descriptor (stray state value is ignored)', () => {
    const device = canonicalSensor([tempCap], {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 22.0 },
      'sensor.humidity': { kind: CapabilityKind.Number, number: 55 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    expect(screen.queryByTestId('sensor-humidity')).toBeNull()
  })
})

describe('TemperatureSensorDisplay — unknown key uses generic fallback', () => {
  it('sensor.future (Number) renders via generic fallback — value appears, not dropped', () => {
    const device = canonicalSensor([futureCap], {
      'sensor.future': { kind: CapabilityKind.Number, number: 42 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    const tile = screen.getByTestId('sensor-future')
    expect(tile).toBeInTheDocument()
    expect(tile).toHaveTextContent('42')
  })

  it('sensor.future tile renders even when value is unknown — descriptor presence is enough', () => {
    const device = canonicalSensor([futureCap], {
      'sensor.future': null,
    })
    render(<TemperatureSensorDisplay device={device} />)
    expect(screen.getByTestId('sensor-future')).toBeInTheDocument()
  })

  it('the "no readings" message is suppressed when sensor.future is in the descriptor', () => {
    const device = canonicalSensor([futureCap], {
      'sensor.future': { kind: CapabilityKind.Number, number: 99 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    expect(screen.queryByText(/No sensor readings available yet/i)).toBeNull()
  })
})

describe('TemperatureSensorDisplay — descriptor-driven presence', () => {
  it('null value with key present in descriptor ⇒ tile renders (shows "—" placeholder)', () => {
    const device = canonicalSensor([co2Cap], {
      'sensor.co2': null,
    })
    render(<TemperatureSensorDisplay device={device} />)
    const tile = screen.getByTestId('sensor-co2')
    expect(tile).toBeInTheDocument()
    expect(tile).toHaveTextContent('—')
  })

  it('null value on security binary with key present ⇒ tile renders (shows "—")', () => {
    const device = canonicalSensor([leakDetectedCap], {
      'sensor.leakDetected': null,
    })
    render(<TemperatureSensorDisplay device={device} />)
    const tile = screen.getByTestId('sensor-leakDetected')
    expect(tile).toBeInTheDocument()
    expect(tile).toHaveTextContent('—')
  })

  it('key absent from descriptor never shows even if state has a stray value', () => {
    const device = canonicalSensor([tempCap], {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 20 },
      'sensor.co2': { kind: CapabilityKind.Number, number: 900 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    expect(screen.queryByTestId('sensor-co2')).toBeNull()
  })

  it('humidity with null value and key in descriptor ⇒ shows tile (not "no readings")', () => {
    const device = canonicalSensor([tempCap, humidityCap], {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 21 },
      'sensor.humidity': null,
    })
    render(<TemperatureSensorDisplay device={device} />)
    expect(screen.getByTestId('sensor-humidity')).toBeInTheDocument()
    expect(screen.queryByText(/No sensor readings available yet/i)).toBeNull()
  })
})
