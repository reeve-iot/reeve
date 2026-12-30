import { render, screen, waitFor, within } from '@testing-library/react'
import { describe, it, expect, vi } from 'vitest'
import { render as renderWithProviders } from '../../../test/render'
import { apiClient } from '../../../lib/api'
import { TemperatureSensorDisplay } from './TemperatureSensorDisplay'
import { DrawerPresentationContext } from './drawerPresentation'
import type { TypedSensorDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'

const mockDevice: TypedSensorDevice = {
  id: 'test-sensor',
  deviceType: 'Sensor',
  sourceId: 'src-1',
  friendlyName: 'Living Room Sensor',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-06-01T18:00:00Z',
  lastSeenAtUtc: '2026-06-01T18:00:00Z',
  freshness: 'Fresh',
  isControllable: false,
  effectiveAccess: {
    deviceId: 'test-sensor',
    canView: true,
    canControl: false,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  unmappedProperties: [],
}

describe('TemperatureSensorDisplay (canonical readings + defensive empty state)', () => {
  it('renders the temperature/humidity readings from the canonical surface', () => {
    const device = canonicalSensor([tempCap, humidityCap], {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 21.5 },
      'sensor.humidity': { kind: CapabilityKind.Number, number: 48 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    expect(screen.getByTestId('sensor-temperature')).toHaveTextContent('21.5 °C')
    expect(screen.getByTestId('sensor-humidity')).toHaveTextContent('48 %')
  })

  it('shows the "no readings" message when the device has no canonical state (defensive)', () => {
    render(<TemperatureSensorDisplay device={mockDevice} />)
    expect(screen.getByText(/No sensor readings available yet/i)).toBeInTheDocument()
  })
})

const tempCap: CapabilityAvailability = { key: 'sensor.temperature', kind: CapabilityKind.Number, controllable: false, label: 'Temperature', unit: 'celsius' }
const humidityCap: CapabilityAvailability = { key: 'sensor.humidity', kind: CapabilityKind.Number, controllable: false, label: 'Humidity', unit: 'percent', min: 0, max: 100 }
const illuminanceCap: CapabilityAvailability = { key: 'sensor.illuminance', kind: CapabilityKind.Number, controllable: false, label: 'Illuminance', unit: 'lux' }
const contactOpenCap: CapabilityAvailability = { key: 'sensor.contactOpen', kind: CapabilityKind.Toggle, controllable: false, label: 'Contact' }

function canonicalSensor(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedSensorDevice {
  return { ...mockDevice, availabilityDescriptor: { deviceType: 'Sensor', capabilities }, canonicalState }
}

describe('TemperatureSensorDisplay (sensor.contactOpen tile)', () => {
  it('descriptor with sensor.contactOpen + state true ⇒ renders "Open" tile', () => {
    const device = canonicalSensor([contactOpenCap], {
      'sensor.contactOpen': { kind: CapabilityKind.Toggle, toggle: true },
    })
    render(<TemperatureSensorDisplay device={device} />)
    const tile = screen.getByTestId('sensor-contactOpen')
    expect(tile).toBeInTheDocument()
    expect(tile).toHaveTextContent('Open')
  })

  it('descriptor with sensor.contactOpen + state false ⇒ renders "Closed" tile', () => {
    const device = canonicalSensor([contactOpenCap], {
      'sensor.contactOpen': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<TemperatureSensorDisplay device={device} />)
    const tile = screen.getByTestId('sensor-contactOpen')
    expect(tile).toBeInTheDocument()
    expect(tile).toHaveTextContent('Closed')
  })

  it('sensor.contactOpen absent from descriptor ⇒ no contact tile rendered', () => {
    const device = canonicalSensor([tempCap], {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 22 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    expect(screen.queryByTestId('sensor-contactOpen')).toBeNull()
  })

  it('sensor.contactOpen in descriptor but null canonical value ⇒ tile rendered (present-but-unset), no "no readings" message', () => {
    const device = canonicalSensor([contactOpenCap], {
      'sensor.contactOpen': null,
    })
    render(<TemperatureSensorDisplay device={device} />)
    expect(screen.getByTestId('sensor-contactOpen')).toBeInTheDocument()
    expect(screen.queryByText(/No sensor readings available yet/i)).toBeNull()
  })

  it('sensor.contactOpen tile does NOT appear without a descriptor (no null-inference)', () => {
    render(<TemperatureSensorDisplay device={mockDevice} />)
    expect(screen.queryByTestId('sensor-contactOpen')).toBeNull()
  })
})

describe('TemperatureSensorDisplay (canonical descriptor rendering)', () => {
  it('renders temperature with the canonical "°C" unit from the canonical value', () => {
    const device = canonicalSensor([tempCap], {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 24 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    expect(screen.getByTestId('sensor-temperature')).toHaveTextContent('24 °C')
  })

  it('renders illuminance with the canonical "lx" unit', () => {
    const device = canonicalSensor([illuminanceCap], {
      'sensor.illuminance': { kind: CapabilityKind.Number, number: 320 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    const card = screen.getByTestId('sensor-illuminance')
    expect(card).toHaveTextContent('320')
    expect(card).toHaveTextContent('lx')
  })

  it('absence: a reading NOT in the descriptor is not rendered (humidity omitted → no humidity card)', () => {
    const device = canonicalSensor([tempCap], {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 24 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    expect(screen.getByTestId('sensor-temperature')).toBeInTheDocument()
    expect(screen.queryByTestId('sensor-humidity')).toBeNull()
  })

  it('present-but-null: a declared reading with a null canonical value still renders a tile (shows "—") and suppresses the "no readings" message', () => {
    const device = canonicalSensor([tempCap, humidityCap], {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 24 },
      'sensor.humidity': null,
    })
    render(<TemperatureSensorDisplay device={device} />)
    expect(screen.getByTestId('sensor-humidity')).toBeInTheDocument()
    expect(screen.queryByText(/No sensor readings available yet/i)).toBeNull()
  })
})

const energyCap: CapabilityAvailability = { key: 'sensor.energy', kind: CapabilityKind.Number, controllable: false, label: 'Energy', unit: 'watt_hour' }
const batteryLevelCap: CapabilityAvailability = { key: 'sensor.batteryLevel', kind: CapabilityKind.Number, controllable: false, label: 'Battery', unit: 'percent', min: 0, max: 100 }
const batteryLowCap: CapabilityAvailability = { key: 'sensor.batteryLow', kind: CapabilityKind.Toggle, controllable: false, label: 'Battery Low' }
const linkQualityCap: CapabilityAvailability = { key: 'sensor.linkQuality', kind: CapabilityKind.Number, controllable: false, label: 'Signal', unit: 'lqi' }

const EMOJI_RE = /[\u{1F000}-\u{1FAFF}\u{2600}-\u{27BF}\u{2190}-\u{21FF}]/u

describe('TemperatureSensorDisplay (number formatting via formatCanonicalNumber)', () => {
  it('energy renders in kWh with a thousands separator (284500 Wh → "284.5 kWh"), never raw Wh', () => {
    const device = canonicalSensor([energyCap], {
      'sensor.energy': { kind: CapabilityKind.Number, number: 284500 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    const tile = screen.getByTestId('sensor-energy')
    expect(tile).toHaveTextContent('284.5 kWh')
    expect(tile.textContent).not.toMatch(/284500/)
    expect(tile.textContent).not.toMatch(/284500\s*Wh/)
  })

  it('illuminance renders with a space before "lx" and a thousands separator (no "52859lx")', () => {
    const device = canonicalSensor([illuminanceCap], {
      'sensor.illuminance': { kind: CapabilityKind.Number, number: 52859.2 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    const tile = screen.getByTestId('sensor-illuminance')
    expect(tile).toHaveTextContent('52,859 lx')
    expect(tile.textContent).not.toMatch(/52859lx/)
  })
})

describe('TemperatureSensorDisplay (MUI icon language, no emoji)', () => {
  it('renders no colour-emoji character in any tile across a representative multi-metric sensor', () => {
    const device = canonicalSensor(
      [tempCap, humidityCap, illuminanceCap, energyCap, contactOpenCap, batteryLevelCap],
      {
        'sensor.temperature': { kind: CapabilityKind.Number, number: 21 },
        'sensor.humidity': { kind: CapabilityKind.Number, number: 48 },
        'sensor.illuminance': { kind: CapabilityKind.Number, number: 320 },
        'sensor.energy': { kind: CapabilityKind.Number, number: 1500 },
        'sensor.contactOpen': { kind: CapabilityKind.Toggle, toggle: false },
        'sensor.batteryLevel': { kind: CapabilityKind.Number, number: 80 },
      },
    )
    const { container } = render(<TemperatureSensorDisplay device={device} />)
    expect(container.textContent ?? '').not.toMatch(EMOJI_RE)
  })

  it('each tile renders an SVG icon (the MUI glyph) rather than an emoji text node', () => {
    const device = canonicalSensor([tempCap], {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 21 },
    })
    render(<TemperatureSensorDisplay device={device} />)
    const tile = screen.getByTestId('sensor-temperature')
    expect(tile.querySelector('svg')).not.toBeNull()
  })

  it('contact tile shows an SVG icon for both open and closed states (no emoji)', () => {
    const closed = canonicalSensor([contactOpenCap], { 'sensor.contactOpen': { kind: CapabilityKind.Toggle, toggle: false } })
    const { rerender } = render(<TemperatureSensorDisplay device={closed} />)
    expect(screen.getByTestId('sensor-contactOpen').querySelector('svg')).not.toBeNull()
    expect(screen.getByTestId('sensor-contactOpen').textContent ?? '').not.toMatch(EMOJI_RE)

    const open = canonicalSensor([contactOpenCap], { 'sensor.contactOpen': { kind: CapabilityKind.Toggle, toggle: true } })
    rerender(<TemperatureSensorDisplay device={open} />)
    expect(screen.getByTestId('sensor-contactOpen').querySelector('svg')).not.toBeNull()
    expect(screen.getByTestId('sensor-contactOpen').textContent ?? '').not.toMatch(EMOJI_RE)
  })
})

describe('TemperatureSensorDisplay (redundant battery raw LQI)', () => {
  it('suppresses the "Battery Low" tile when sensor.batteryLevel is present (avoids the contradictory OK tile next to the % bar)', () => {
    const device = canonicalSensor([batteryLevelCap, batteryLowCap], {
      'sensor.batteryLevel': { kind: CapabilityKind.Number, number: 93 },
      'sensor.batteryLow': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<TemperatureSensorDisplay device={device} showExtraInfo />)
    expect(screen.queryByTestId('sensor-batteryLow')).toBeNull()
    expect(screen.getByText('93 %')).toBeInTheDocument()
    expect(getComputedStyle(screen.getByText('93 %').previousElementSibling!.firstElementChild!).width).toBe('93%')
  })

  it('still renders the Battery Low tile when there is NO battery level (the only battery signal)', () => {
    const device = canonicalSensor([batteryLowCap], {
      'sensor.batteryLow': { kind: CapabilityKind.Toggle, toggle: true },
    })
    render(<TemperatureSensorDisplay device={device} />)
    const tile = screen.getByTestId('sensor-batteryLow')
    expect(tile).toBeInTheDocument()
    expect(tile).toHaveTextContent('Low')
  })

  it('shows link quality as a percentage of 255, never the raw LQI integer ("Signal 142" → "56%")', () => {
    const device = canonicalSensor([linkQualityCap], {
      'sensor.linkQuality': { kind: CapabilityKind.Number, number: 142 },
    })
    const { container } = render(<TemperatureSensorDisplay device={device} showExtraInfo />)
    expect(container.textContent ?? '').toContain('56\u00a0%')
    expect(container.textContent ?? '').not.toMatch(/\b142\b/)
  })
})

describe('TemperatureSensorDisplay (lone-tile width is constrained)', () => {
  it('a single-metric group does not stretch each tile to a full-width 1fr column', () => {
    const device = canonicalSensor([tempCap], {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 21 },
    })
    const { container } = render(<TemperatureSensorDisplay device={device} />)
    const grid = container.querySelector('[data-testid="sensor-temperature"]')?.parentElement
    expect(grid).not.toBeNull()
    const cols = grid ? getComputedStyle(grid).gridTemplateColumns : ''
    expect(cols).not.toMatch(/1fr/)
  })
})

describe('TemperatureSensorDisplay inside the Basic drawer', () => {
  function renderInDrawer(device: ReturnType<typeof canonicalSensor>) {
    return renderWithProviders(
      <DrawerPresentationContext.Provider value={{ settingsTarget: null }}>
        <TemperatureSensorDisplay device={device} showExtraInfo={false} />
      </DrawerPresentationContext.Provider>,
    )
  }
  const voltageCap: CapabilityAvailability = { key: 'sensor.voltage', kind: CapabilityKind.Number, controllable: false, label: 'Voltage', unit: 'volt' }
  const batteryCap: CapabilityAvailability = { key: 'sensor.batteryLevel', kind: CapabilityKind.Number, controllable: false, label: 'Battery', unit: 'percent' }
  const pressureCap: CapabilityAvailability = { key: 'sensor.pressure', kind: CapabilityKind.Number, controllable: false, label: 'Pressure', unit: 'hectopascal' }
  const state: Record<string, CanonicalCapabilityStateValue | null> = {
    'sensor.temperature': { kind: CapabilityKind.Number, number: 21.5 },
    'sensor.humidity': { kind: CapabilityKind.Number, number: 48 },
    'sensor.illuminance': { kind: CapabilityKind.Number, number: 120 },
    'sensor.pressure': { kind: CapabilityKind.Number, number: 1013 },
    'sensor.voltage': { kind: CapabilityKind.Number, number: 2.97 },
    'sensor.batteryLevel': { kind: CapabilityKind.Number, number: 87 },
  }

  it('shows three readings as tiles and moves the rest, battery and voltage into one meta line', () => {
    const device = canonicalSensor([tempCap, humidityCap, illuminanceCap, pressureCap, voltageCap, batteryCap, linkQualityCap], {
      ...state,
      'sensor.linkQuality': { kind: CapabilityKind.Number, number: 98 },
    })
    renderInDrawer(device)

    expect(screen.getAllByTestId(/^sensor-(temperature|humidity|illuminance|pressure|voltage)$/)).toHaveLength(3)
    const meta = screen.getByTestId('sensor-meta')
    expect(meta).toHaveTextContent(/Illuminance 120/)
    expect(meta).toHaveTextContent(/Battery 87/)
    expect(meta).toHaveTextContent(/Voltage 2\.97/)
  })

  it('never shows radio link quality, which is a diagnostic', () => {
    const device = canonicalSensor([tempCap, batteryCap, linkQualityCap], {
      'sensor.temperature': state['sensor.temperature'],
      'sensor.batteryLevel': state['sensor.batteryLevel'],
      'sensor.linkQuality': { kind: CapabilityKind.Number, number: 98 },
    })
    const { container } = renderInDrawer(device)

    expect(container.textContent ?? '').not.toMatch(/Signal|Link quality|38\s*%/)
    expect(screen.getByTestId('sensor-meta')).toHaveTextContent(/Battery 87/)
  })

  it('reads a sensor that reports only a low-battery flag as "Battery low" or "Battery OK"', () => {
    const device = canonicalSensor([tempCap, batteryLowCap], {
      'sensor.temperature': state['sensor.temperature'],
      'sensor.batteryLow': { kind: CapabilityKind.Toggle, toggle: false },
    })
    renderInDrawer(device)

    expect(screen.getByTestId('sensor-meta')).toHaveTextContent('Battery OK')
  })

  it('reads "Battery low" when the level is unreported and the low flag is set', () => {
    const device = canonicalSensor([tempCap, batteryCap, batteryLowCap], {
      'sensor.temperature': state['sensor.temperature'],
      'sensor.batteryLevel': null,
      'sensor.batteryLow': { kind: CapabilityKind.Toggle, toggle: true },
    })
    renderInDrawer(device)

    expect(screen.getByTestId('sensor-meta')).toHaveTextContent('Battery low')
  })

  function stubEnergyToday(useWattHours: number | null) {
    vi.spyOn(apiClient.analytics, 'getNumericProperties').mockResolvedValue([
      { deviceId: 'test-sensor', deviceFriendlyName: 'Living Room Sensor', metricName: 'sensor.energy', displayName: 'Energy', unit: 'watt_hour' },
    ])
    return vi.spyOn(apiClient.analytics, 'getStatistics').mockResolvedValue({
      fromUtc: '2026-06-01T00:00:00Z',
      toUtc: '2026-06-01T18:00:00Z',
      metrics: ['use'],
      rows: [{ deviceId: 'test-sensor', metricName: 'sensor.energy', use: useWattHours }],
    } as never)
  }
  const meteredState = {
    'sensor.temperature': state['sensor.temperature'],
    'sensor.energy': { kind: CapabilityKind.Number, number: 1_376_760 },
  } as const

  it('puts the energy used today where the lifetime counter would be', async () => {
    stubEnergyToday(1250)
    renderInDrawer(canonicalSensor([tempCap, energyCap], meteredState))

    const tile = await screen.findByTestId('sensor-energy')
    expect(tile).toHaveTextContent('1.25 kWh')
    expect(tile).toHaveTextContent('Today')
    expect(screen.queryByText(/1,376|1 376/)).toBeNull()
  })

  it('shows no energy at all when today cannot be read', async () => {
    const statistics = stubEnergyToday(null)
    const { container } = renderInDrawer(canonicalSensor([tempCap, energyCap], meteredState))

    await waitFor(() => expect(statistics).toHaveBeenCalled())
    expect(screen.queryByTestId('sensor-energy')).toBeNull()
    expect(container.textContent ?? '').not.toMatch(/Energy|kWh/)
  })

  it('keeps an unset reading out of the tiles while a reported one is available', () => {
    const device = canonicalSensor([tempCap, humidityCap, illuminanceCap, pressureCap], {
      'sensor.temperature': null,
      'sensor.humidity': state['sensor.humidity'],
      'sensor.illuminance': state['sensor.illuminance'],
      'sensor.pressure': state['sensor.pressure'],
    })
    renderInDrawer(device)

    expect(screen.queryByTestId('sensor-temperature')).not.toBeInTheDocument()
    expect(screen.getAllByTestId(/^sensor-(humidity|illuminance|pressure)$/)).toHaveLength(3)
  })
})

describe('TemperatureSensorDisplay keeps Diagnostic-role readings with the device', () => {
  const sensorVoltageCap: CapabilityAvailability = { key: 'sensor.voltage', kind: CapabilityKind.Number, controllable: false, label: 'Voltage', unit: 'volt' }
  const device = canonicalSensor([tempCap, sensorVoltageCap], {
    'sensor.temperature': { kind: CapabilityKind.Number, number: 21.5 },
    'sensor.voltage': { kind: CapabilityKind.Number, number: 2.5 },
  })

  it('files a sensor voltage under Device, never as a Power reading', () => {
    render(<TemperatureSensorDisplay device={device} />)

    expect(screen.queryByText('Power')).toBeNull()
    const deviceGroup = screen.getByText('Device').parentElement!
    expect(within(deviceGroup).getByTestId('sensor-voltage')).toHaveTextContent('2.5')
  })

  it('leaves a sensor voltage out of the compact row of readings', () => {
    render(<TemperatureSensorDisplay device={device} compact />)

    expect(screen.getByTestId('sensor-temperature')).toBeInTheDocument()
    expect(screen.queryByTestId('sensor-voltage')).toBeNull()
  })
})

describe('TemperatureSensorDisplay without a trustworthy detection', () => {
  const HAZARDS = [
    { key: 'sensor.leakDetected', clear: 'Dry', detected: 'Wet' },
    { key: 'sensor.gasDetected', clear: 'Clear', detected: 'Gas' },
    { key: 'sensor.freezeDetected', clear: 'Clear', detected: 'Freezing' },
    { key: 'sensor.tamperDetected', clear: 'OK', detected: 'Tamper' },
    { key: 'sensor.contactOpen', clear: 'Closed', detected: 'Open' },
    { key: 'sensor.motionDetected', clear: 'Clear', detected: 'Motion' },
  ]
  const testIdOf = (key: string) => key.replace('sensor.', 'sensor-')

  function detector(key: string, toggle: boolean | null, overrides: Partial<TypedSensorDevice> = {}): TypedSensorDevice {
    const capability: CapabilityAvailability = { key, kind: CapabilityKind.Toggle, controllable: false, label: key }
    return { ...canonicalSensor([capability], { [key]: toggle === null ? null : { kind: CapabilityKind.Toggle, toggle } }), ...overrides }
  }

  const UNTRUSTED: { name: string; toggle: boolean | null; overrides: Partial<TypedSensorDevice> }[] = [
    { name: 'offline', toggle: false, overrides: { availability: 'Offline' } },
    { name: 'silent', toggle: false, overrides: { silent: true } },
    { name: 'never reported', toggle: null, overrides: { canonicalState: null } },
    { name: 'answering without a value', toggle: null, overrides: {} },
  ]
  const CASES = HAZARDS.flatMap((hazard) => UNTRUSTED.flatMap((state) => [false, true].map((compact) => ({ ...hazard, ...state, compact }))))

  it.each(CASES)('$key says Unknown when $name (compact: $compact)', ({ key, clear, toggle, overrides, compact }) => {
    render(<TemperatureSensorDisplay device={detector(key, toggle, overrides)} compact={compact} />)

    const reading = within(screen.getByTestId(testIdOf(key)))
    expect(reading.getByText('Unknown')).toBeInTheDocument()
    expect(reading.queryByText(clear)).not.toBeInTheDocument()
  })

  it.each(HAZARDS)('$key is clear while the sensor answers and stays detected when it stops', ({ key, clear, detected }) => {
    for (const compact of [false, true]) {
      const { rerender, unmount } = render(<TemperatureSensorDisplay device={detector(key, false)} compact={compact} />)
      expect(within(screen.getByTestId(testIdOf(key))).getByText(clear)).toBeInTheDocument()

      for (const overrides of [{ availability: 'Offline' }, { silent: true }]) {
        rerender(<TemperatureSensorDisplay device={detector(key, true, overrides)} compact={compact} />)
        expect(screen.getByTestId(testIdOf(key))).toHaveTextContent(new RegExp(`^${detected}`))
      }
      unmount()
    }
  })

  it.each([false, true])('paints an unknown detection like no clear one (compact: %s)', (compact) => {
    const colourOf = (text: string) => getComputedStyle(screen.getByText(text)).color
    const { rerender } = renderWithProviders(<TemperatureSensorDisplay device={detector('sensor.leakDetected', false)} compact={compact} />)
    const clearColour = colourOf('Dry')

    rerender(<TemperatureSensorDisplay device={detector('sensor.leakDetected', false, { silent: true })} compact={compact} />)
    expect(colourOf('Unknown')).not.toBe(clearColour)
  })

  it('keeps the last measurement of a silent sensor next to its unknown detection', () => {
    const leakCap: CapabilityAvailability = { key: 'sensor.leakDetected', kind: CapabilityKind.Toggle, controllable: false, label: 'Leak' }
    const device = canonicalSensor([tempCap, leakCap], {
      'sensor.temperature': { kind: CapabilityKind.Number, number: 21.5 },
      'sensor.leakDetected': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<TemperatureSensorDisplay device={{ ...device, silent: true }} />)

    expect(screen.getByTestId('sensor-temperature')).toHaveTextContent('21.5 °C')
    expect(screen.getByTestId('sensor-leakDetected')).toHaveTextContent('Unknown')
  })
})
