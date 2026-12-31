import { screen } from '@testing-library/react'
import { render } from '../../../test/render'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect } from 'vitest'
import { SmokeCoDetectorDisplay } from './SmokeCoDetectorDisplay'
import type { TypedSmokeCoDetectorDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'

function createWrapper() {
  const qc = new QueryClient({ defaultOptions: { mutations: { retry: false } } })
  return function Wrapper({ children }: { children: React.ReactNode }) {
    return <QueryClientProvider client={qc}>{children}</QueryClientProvider>
  }
}

const smokeCap: CapabilityAvailability = { key: 'smokecodetector.smokeDetected', kind: CapabilityKind.Toggle, controllable: false, label: 'Smoke detected' }
const coCap: CapabilityAvailability = { key: 'smokecodetector.coDetected', kind: CapabilityKind.Toggle, controllable: false, label: 'Co detected' }
const ppmCap: CapabilityAvailability = { key: 'smokecodetector.coPpm', kind: CapabilityKind.Number, controllable: false, label: 'Co ppm', unit: 'ppm' }
const testModeCap: CapabilityAvailability = { key: 'smokecodetector.testMode', kind: CapabilityKind.Toggle, controllable: false, label: 'Test mode' }
const batteryCap: CapabilityAvailability = { key: 'smokecodetector.batteryLevel', kind: CapabilityKind.Number, controllable: false, label: 'Battery level', unit: 'percent', min: 0, max: 100 }
const sensitivityCap: CapabilityAvailability = { key: 'smokecodetector.sensitivity', kind: CapabilityKind.Enum, controllable: false, label: 'Sensitivity', allowedTokens: ['low', 'standard', 'high'] }
const alarmStateCap: CapabilityAvailability = { key: 'smokecodetector.alarmState', kind: CapabilityKind.Enum, controllable: false, label: 'Alarm state', allowedTokens: ['normal', 'warning', 'critical'] }
const endOfLifeCap: CapabilityAvailability = { key: 'smokecodetector.endOfLife', kind: CapabilityKind.Toggle, controllable: false, label: 'End of life' }
const faultCap: CapabilityAvailability = { key: 'smokecodetector.faultDetected', kind: CapabilityKind.Toggle, controllable: false, label: 'Fault detected' }
const mutedCap: CapabilityAvailability = { key: 'smokecodetector.muted', kind: CapabilityKind.Toggle, controllable: false, label: 'Muted' }
const batteryLowCap: CapabilityAvailability = { key: 'smokecodetector.batteryLow', kind: CapabilityKind.Toggle, controllable: false, label: 'Battery low' }

const baseDevice: Omit<TypedSmokeCoDetectorDevice, 'availabilityDescriptor' | 'canonicalState'> = {
  id: 'test-detector',
  deviceType: 'SmokeCoDetector',
  sourceId: 'src-1',
  friendlyName: 'Kitchen Smoke/CO Detector',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-06-09T18:00:00Z',
  lastSeenAtUtc: '2026-06-09T18:00:00Z',
  freshness: 'Fresh',
  isControllable: false,
  effectiveAccess: {
    deviceId: 'test-detector',
    canView: true,
    canControl: false,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  unmappedProperties: [],
}

function detector(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedSmokeCoDetectorDevice {
  return {
    ...baseDevice,
    availabilityDescriptor: { deviceType: 'SmokeCoDetector', capabilities },
    canonicalState,
  }
}

describe('SmokeCoDetectorDisplay (smoke-only device)', () => {
  it('renders the safe state with a "Smoke clear" chip (MUI CheckCircle icon, no emoji)', () => {
    const device = detector([smokeCap, batteryCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.batteryLevel': { kind: CapabilityKind.Number, number: 85 },
    })
    const { container } = render(<SmokeCoDetectorDisplay device={device} />, { wrapper: createWrapper() })
    expect(screen.getByText('Safe')).toBeInTheDocument()
    expect(container.textContent).not.toMatch(/✅/)
    expect(container.textContent).not.toMatch(/🚨/)
    expect(screen.getByText('Smoke clear')).toBeInTheDocument()
    expect(screen.queryByText('ALARM')).not.toBeInTheDocument()
    expect(screen.queryByText('CO clear')).toBeNull()
  })

  it('drives the alarm state from the canonical smoke-detected toggle (MUI WarningAmber icon, no emoji)', () => {
    const device = detector([smokeCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: true },
    })
    const { container } = render(<SmokeCoDetectorDisplay device={device} />, { wrapper: createWrapper() })
    expect(screen.getByText('ALARM')).toBeInTheDocument()
    expect(container.textContent).not.toMatch(/🚨/)
    expect(container.textContent).not.toMatch(/✅/)
    expect(screen.getByText('Smoke')).toBeInTheDocument()
    expect(screen.queryByText('Safe')).not.toBeInTheDocument()
  })

  it('renders the test-mode chip from the canonical test-mode toggle', () => {
    const device = detector([smokeCap, testModeCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.testMode': { kind: CapabilityKind.Toggle, toggle: true },
    })
    render(<SmokeCoDetectorDisplay device={device} />, { wrapper: createWrapper() })
    expect(screen.getByText('Test mode')).toBeInTheDocument()
  })

  it('surfaces the Test button affordance when testMode capability is declared', () => {
    const device = detector([smokeCap, testModeCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.testMode': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<SmokeCoDetectorDisplay device={device} />, { wrapper: createWrapper() })
    expect(screen.getByTestId('smoke-test-button')).toBeInTheDocument()
  })

  it('renders the battery bar from the canonical battery-level value when declared', () => {
    const device = detector([smokeCap, batteryCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.batteryLevel': { kind: CapabilityKind.Number, number: 33 },
    })
    render(<SmokeCoDetectorDisplay device={device} />, { wrapper: createWrapper() })
    expect(screen.getByText('Battery')).toBeInTheDocument()
    expect(screen.getByText('33 %')).toBeInTheDocument()
    expect(getComputedStyle(screen.getByText('33 %').previousElementSibling!.firstElementChild!).width).toBe('33%')
  })

  it('absence: the battery bar is NOT in the DOM when the descriptor omits batteryLevel', () => {
    const device = detector([smokeCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<SmokeCoDetectorDisplay device={device} />, { wrapper: createWrapper() })
    expect(screen.queryByText('Battery')).toBeNull()
  })

  it('renders the compact safe + alarm views (MUI icons, no emoji)', () => {
    const safe = detector([smokeCap, batteryCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.batteryLevel': { kind: CapabilityKind.Number, number: 85 },
    })
    const { unmount, container: safeContainer } = render(<SmokeCoDetectorDisplay device={safe} compact />, { wrapper: createWrapper() })
    expect(screen.getByText('Safe')).toBeInTheDocument()
    expect(safeContainer.textContent).not.toMatch(/✅/)
    expect(screen.queryByText('Battery')).not.toBeInTheDocument()
    unmount()

    const alarm = detector([smokeCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: true },
    })
    const { container: alarmContainer } = render(<SmokeCoDetectorDisplay device={alarm} compact />, { wrapper: createWrapper() })
    expect(screen.getByText('Smoke ALARM')).toBeInTheDocument()
    expect(alarmContainer.textContent).not.toMatch(/🚨/)
  })
})

describe('SmokeCoDetectorDisplay (CO-only device)', () => {
  it('renders the ppm concentration card with the canonical "ppm" unit when declared', () => {
    const device = detector([coCap, ppmCap], {
      'smokecodetector.coDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.coPpm': { kind: CapabilityKind.Number, number: 45 },
    })
    render(<SmokeCoDetectorDisplay device={device} />, { wrapper: createWrapper() })
    const card = screen.getByTestId('co-ppm')
    expect(card).toHaveTextContent('45 ppm')
    expect(screen.getByText('CO Concentration')).toBeInTheDocument()
  })

  it('absence: the ppm card is NOT in the DOM when the descriptor omits coPpm', () => {
    const device = detector([coCap], {
      'smokecodetector.coDetected': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<SmokeCoDetectorDisplay device={device} />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('co-ppm')).toBeNull()
  })

  it('drives the alarm state from the canonical co-detected toggle', () => {
    const device = detector([coCap], {
      'smokecodetector.coDetected': { kind: CapabilityKind.Toggle, toggle: true },
    })
    render(<SmokeCoDetectorDisplay device={device} />, { wrapper: createWrapper() })
    expect(screen.getByText('ALARM')).toBeInTheDocument()
    expect(screen.getByText('CO')).toBeInTheDocument()
    expect(screen.queryByText('Smoke clear')).toBeNull()
  })

  it('renders the compact alarm view with the ppm suffix', () => {
    const device = detector([coCap, ppmCap], {
      'smokecodetector.coDetected': { kind: CapabilityKind.Toggle, toggle: true },
      'smokecodetector.coPpm': { kind: CapabilityKind.Number, number: 150 },
    })
    render(<SmokeCoDetectorDisplay device={device} compact />, { wrapper: createWrapper() })
    expect(screen.getByText(/CO ALARM \(150 ppm\)/)).toBeInTheDocument()
  })
})

describe('SmokeCoDetectorDisplay (read-only enrichment status — sensitivity/alarmState/eol/fault/muted/batteryLow)', () => {
  it('renders the sensitivity chip with its canonical token when advertised', () => {
    const device = detector([smokeCap, sensitivityCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.sensitivity': { kind: CapabilityKind.Enum, text: 'high' },
    })
    render(<SmokeCoDetectorDisplay device={device} />, { wrapper: createWrapper() })
    expect(screen.getByTestId('sensitivity')).toHaveTextContent('High')
  })

  it('absence: the sensitivity chip is NOT in the DOM when the descriptor omits sensitivity', () => {
    const device = detector([smokeCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<SmokeCoDetectorDisplay device={device} />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('sensitivity')).toBeNull()
  })

  it('renders the alarm-state chip with the canonical token when advertised', () => {
    const device = detector([smokeCap, alarmStateCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: true },
      'smokecodetector.alarmState': { kind: CapabilityKind.Enum, text: 'critical' },
    })
    render(<SmokeCoDetectorDisplay device={device} />, { wrapper: createWrapper() })
    expect(screen.getByTestId('alarm-state')).toHaveTextContent('Critical')
  })

  it('renders the fault / end-of-life / muted / battery-low chips ONLY when declared AND active', () => {
    const active = detector([smokeCap, faultCap, endOfLifeCap, mutedCap, batteryLowCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.faultDetected': { kind: CapabilityKind.Toggle, toggle: true },
      'smokecodetector.endOfLife': { kind: CapabilityKind.Toggle, toggle: true },
      'smokecodetector.muted': { kind: CapabilityKind.Toggle, toggle: true },
      'smokecodetector.batteryLow': { kind: CapabilityKind.Toggle, toggle: true },
    })
    const { unmount } = render(<SmokeCoDetectorDisplay device={active} />, { wrapper: createWrapper() })
    expect(screen.getByText('Fault')).toBeInTheDocument()
    expect(screen.getByText('End of life')).toBeInTheDocument()
    expect(screen.getByText('Muted')).toBeInTheDocument()
    expect(screen.getByText('Low battery')).toBeInTheDocument()
    unmount()

    const inactive = detector([smokeCap, faultCap, endOfLifeCap, mutedCap, batteryLowCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.faultDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.endOfLife': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.muted': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.batteryLow': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<SmokeCoDetectorDisplay device={inactive} />, { wrapper: createWrapper() })
    expect(screen.queryByText('Fault')).toBeNull()
    expect(screen.queryByText('End of life')).toBeNull()
    expect(screen.queryByText('Muted')).toBeNull()
    expect(screen.queryByText('Low battery')).toBeNull()
  })
})

describe('SmokeCoDetectorDisplay (combined smoke + CO device)', () => {
  it('renders both detection chips and goes to ALARM if either hazard is active', () => {
    const device = detector([smokeCap, coCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.coDetected': { kind: CapabilityKind.Toggle, toggle: true },
    })
    render(<SmokeCoDetectorDisplay device={device} />, { wrapper: createWrapper() })
    expect(screen.getByText('ALARM')).toBeInTheDocument()
    expect(screen.getByText('Smoke clear')).toBeInTheDocument()
    expect(screen.getByText('CO')).toBeInTheDocument()
  })

  it('compact view names both active hazards', () => {
    const device = detector([smokeCap, coCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: true },
      'smokecodetector.coDetected': { kind: CapabilityKind.Toggle, toggle: true },
    })
    render(<SmokeCoDetectorDisplay device={device} compact />, { wrapper: createWrapper() })
    expect(screen.getByText('Smoke+CO ALARM')).toBeInTheDocument()
  })
})

describe('SmokeCoDetectorDisplay without a trustworthy reading', () => {
  const clear = {
    'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: false },
    'smokecodetector.coDetected': { kind: CapabilityKind.Toggle, toggle: false },
  }

  it.each([
    { name: 'no value for smoke or CO', device: detector([smokeCap, coCap], {}) },
    { name: 'no state at all', device: { ...detector([smokeCap, coCap], {}), canonicalState: null } },
    { name: 'offline with old clear values', device: { ...detector([smokeCap, coCap], clear), availability: 'Offline' } },
    { name: 'silent with old clear values', device: { ...detector([smokeCap, coCap], clear), silent: true } },
  ])('never says it is safe: $name', ({ device }) => {
    for (const compact of [false, true]) {
      const { unmount } = render(<SmokeCoDetectorDisplay device={device} compact={compact} />, { wrapper: createWrapper() })
      expect(screen.getByText('Unknown')).toBeInTheDocument()
      expect(screen.queryByText('Safe')).not.toBeInTheDocument()
      expect(screen.queryByText('Smoke clear')).not.toBeInTheDocument()
      expect(screen.queryByText('CO clear')).not.toBeInTheDocument()
      unmount()
    }
  })

  it('does not vouch for CO when only smoke has reported', () => {
    const device = detector([smokeCap, coCap], { 'smokecodetector.smokeDetected': clear['smokecodetector.smokeDetected'] })
    render(<SmokeCoDetectorDisplay device={device} />, { wrapper: createWrapper() })
    expect(screen.queryByText('Safe')).not.toBeInTheDocument()
    expect(screen.getByText('Smoke clear')).toBeInTheDocument()
    expect(screen.queryByText('CO clear')).not.toBeInTheDocument()
    expect(screen.getByText('CO unknown')).toBeInTheDocument()
  })

  it('keeps the alarm of a detector that went offline during it', () => {
    const device = detector([smokeCap, coCap], { ...clear, 'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: true } })
    render(<SmokeCoDetectorDisplay device={{ ...device, availability: 'Offline' }} />, { wrapper: createWrapper() })
    expect(screen.getByText('ALARM')).toBeInTheDocument()
    expect(screen.queryByText('CO clear')).not.toBeInTheDocument()
  })
})

describe('SmokeCoDetectorDisplay (raised alarm state)', () => {
  it.each([false, true])('shows a warning without a detection as a warning, not an alarm (compact: %s)', (compact) => {
    const device = detector([smokeCap, coCap, alarmStateCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.coDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.alarmState': { kind: CapabilityKind.Enum, text: 'warning' },
    })
    render(<SmokeCoDetectorDisplay device={device} compact={compact} />, { wrapper: createWrapper() })

    expect(screen.queryByText('ALARM')).not.toBeInTheDocument()
    expect(screen.queryByText('Safe')).not.toBeInTheDocument()
    expect(screen.getByText('Warning', { selector: compact ? 'span' : 'h4' })).toBeInTheDocument()
  })

  it.each([false, true])('does not call a critical alarm safe (compact: %s)', (compact) => {
    const device = detector([smokeCap, coCap, alarmStateCap], {
      'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.coDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'smokecodetector.alarmState': { kind: CapabilityKind.Enum, text: 'critical' },
    })
    render(<SmokeCoDetectorDisplay device={device} compact={compact} />, { wrapper: createWrapper() })

    expect(screen.getByText('ALARM')).toBeInTheDocument()
    expect(screen.queryByText('Safe')).not.toBeInTheDocument()
  })
})
