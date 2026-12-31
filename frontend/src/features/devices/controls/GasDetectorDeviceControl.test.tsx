import { screen } from '@testing-library/react'
import { render } from '../../../test/render'
import { describe, it, expect } from 'vitest'
import { GasDetectorDeviceControl } from './GasDetectorDeviceControl'
import type { TypedGasDetectorDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'

const gasCap: CapabilityAvailability = { key: 'gasdetector.gasDetected', kind: CapabilityKind.Toggle, controllable: false, label: 'Gas detected' }
const concentrationCap: CapabilityAvailability = { key: 'gasdetector.gasConcentration', kind: CapabilityKind.Number, controllable: false, label: 'Gas concentration', unit: 'ppm' }
const alarmStateCap: CapabilityAvailability = { key: 'gasdetector.alarmState', kind: CapabilityKind.Enum, controllable: false, label: 'Alarm state', allowedTokens: ['normal', 'warning', 'critical'] }
const batteryCap: CapabilityAvailability = { key: 'gasdetector.batteryLevel', kind: CapabilityKind.Number, controllable: false, label: 'Battery level', unit: 'percent', min: 0, max: 100 }
const faultCap: CapabilityAvailability = { key: 'gasdetector.faultDetected', kind: CapabilityKind.Toggle, controllable: false, label: 'Fault detected' }
const sensitivityCap: CapabilityAvailability = { key: 'gasdetector.sensitivity', kind: CapabilityKind.Enum, controllable: false, label: 'Sensitivity', allowedTokens: ['low', 'standard', 'high'] }
const batteryLowCap: CapabilityAvailability = { key: 'gasdetector.batteryLow', kind: CapabilityKind.Toggle, controllable: false, label: 'Battery low' }

const baseDevice: Omit<TypedGasDetectorDevice, 'availabilityDescriptor' | 'canonicalState'> = {
  id: 'test-gas',
  deviceType: 'GasDetector',
  sourceId: 'src-1',
  friendlyName: 'Kitchen Gas Detector',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-06-09T18:00:00Z',
  lastSeenAtUtc: '2026-06-09T18:00:00Z',
  freshness: 'Fresh',
  isControllable: false,
  effectiveAccess: {
    deviceId: 'test-gas',
    canView: true,
    canControl: false,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  unmappedProperties: [],
}

function gasDetector(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedGasDetectorDevice {
  return {
    ...baseDevice,
    availabilityDescriptor: { deviceType: 'GasDetector', capabilities },
    canonicalState,
  }
}

describe('GasDetectorDeviceControl', () => {
  it('renders the safe state from a cleared gas toggle (MUI CheckCircle icon, no emoji)', () => {
    const device = gasDetector([gasCap, batteryCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'gasdetector.batteryLevel': { kind: CapabilityKind.Number, number: 85 },
    })
    const { container } = render(<GasDetectorDeviceControl device={device} />)
    expect(screen.getByText('Safe')).toBeInTheDocument()
    expect(container.textContent).not.toMatch(/✅/)
    expect(container.textContent).not.toMatch(/🚨/)
    expect(screen.getByText('Gas clear')).toBeInTheDocument()
    expect(screen.queryByText('GAS ALARM')).not.toBeInTheDocument()
  })

  it('drives the alarm state from the canonical gas-detected toggle (MUI WarningAmber icon, no emoji)', () => {
    const device = gasDetector([gasCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: true },
    })
    const { container } = render(<GasDetectorDeviceControl device={device} />)
    expect(screen.getByText('GAS ALARM')).toBeInTheDocument()
    expect(container.textContent).not.toMatch(/🚨/)
    expect(container.textContent).not.toMatch(/✅/)
    expect(screen.getByText('Gas detected')).toBeInTheDocument()
    expect(screen.queryByText('Safe')).not.toBeInTheDocument()
  })

  it('renders the concentration card with the canonical "ppm" unit when declared', () => {
    const device = gasDetector([gasCap, concentrationCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'gasdetector.gasConcentration': { kind: CapabilityKind.Number, number: 320 },
    })
    render(<GasDetectorDeviceControl device={device} />)
    const card = screen.getByTestId('gas-concentration')
    expect(card).toHaveTextContent('320 ppm')
    expect(screen.getByText('Gas concentration')).toBeInTheDocument()
  })

  it('absence: the concentration card is NOT in the DOM when the descriptor omits gasConcentration', () => {
    const device = gasDetector([gasCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<GasDetectorDeviceControl device={device} />)
    expect(screen.queryByTestId('gas-concentration')).toBeNull()
  })

  it.each([
    { alarm: 'warning', verdict: 'Warning' },
    { alarm: 'critical', verdict: 'GAS ALARM' },
  ])('reads a $alarm alarm state without a detection as $verdict', ({ alarm, verdict }) => {
    const device = gasDetector([gasCap, alarmStateCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'gasdetector.alarmState': { kind: CapabilityKind.Enum, text: alarm },
    })
    render(<GasDetectorDeviceControl device={device} />)

    expect(screen.getByText(verdict, { selector: 'h4' })).toBeInTheDocument()
    expect(screen.queryByText('Safe')).not.toBeInTheDocument()
    expect(screen.queryByText('GAS ALARM') !== null).toBe(alarm === 'critical')
  })

  it('renders the alarm-state chip from the canonical alarmState token', () => {
    const device = gasDetector([gasCap, alarmStateCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: true },
      'gasdetector.alarmState': { kind: CapabilityKind.Enum, text: 'critical' },
    })
    render(<GasDetectorDeviceControl device={device} />)
    expect(screen.getByTestId('alarm-state')).toHaveTextContent('Critical')
  })

  it('absence: the alarm-state chip is NOT in the DOM when alarmState is undeclared', () => {
    const device = gasDetector([gasCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: true },
    })
    render(<GasDetectorDeviceControl device={device} />)
    expect(screen.queryByTestId('alarm-state')).toBeNull()
  })

  it('renders the fault enrichment chip only when declared AND active', () => {
    const active = gasDetector([gasCap, faultCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'gasdetector.faultDetected': { kind: CapabilityKind.Toggle, toggle: true },
    })
    const { unmount } = render(<GasDetectorDeviceControl device={active} />)
    expect(screen.getByText('Fault')).toBeInTheDocument()
    unmount()

    const inactive = gasDetector([gasCap, faultCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'gasdetector.faultDetected': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<GasDetectorDeviceControl device={inactive} />)
    expect(screen.queryByText('Fault')).toBeNull()
  })

  it('renders the sensitivity chip with its canonical token when advertised, and omits it when undeclared', () => {
    const withSensitivity = gasDetector([gasCap, sensitivityCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'gasdetector.sensitivity': { kind: CapabilityKind.Enum, text: 'high' },
    })
    const { unmount } = render(<GasDetectorDeviceControl device={withSensitivity} />)
    expect(screen.getByTestId('sensitivity')).toHaveTextContent('High')
    unmount()

    const noSensitivity = gasDetector([gasCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<GasDetectorDeviceControl device={noSensitivity} />)
    expect(screen.queryByTestId('sensitivity')).toBeNull()
  })

  it('renders the battery-low chip only when declared AND active', () => {
    const active = gasDetector([gasCap, batteryLowCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'gasdetector.batteryLow': { kind: CapabilityKind.Toggle, toggle: true },
    })
    const { unmount } = render(<GasDetectorDeviceControl device={active} />)
    expect(screen.getByText('Low battery')).toBeInTheDocument()
    unmount()

    const inactive = gasDetector([gasCap, batteryLowCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'gasdetector.batteryLow': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<GasDetectorDeviceControl device={inactive} />)
    expect(screen.queryByText('Low battery')).toBeNull()
  })

  it('renders the battery bar from the canonical battery-level value, and omits it when undeclared', () => {
    const withBattery = gasDetector([gasCap, batteryCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'gasdetector.batteryLevel': { kind: CapabilityKind.Number, number: 33 },
    })
    const { unmount } = render(<GasDetectorDeviceControl device={withBattery} />)
    expect(screen.getByText('Battery')).toBeInTheDocument()
    expect(screen.getByText('33 %')).toBeInTheDocument()
    expect(getComputedStyle(screen.getByText('33 %').previousElementSibling!.firstElementChild!).width).toBe('33%')
    unmount()

    const noBattery = gasDetector([gasCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<GasDetectorDeviceControl device={noBattery} />)
    expect(screen.queryByText('Battery')).toBeNull()
  })

  it('renders the compact safe + alarm views with the concentration suffix (MUI icons, no emoji)', () => {
    const safe = gasDetector([gasCap, batteryCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: false },
      'gasdetector.batteryLevel': { kind: CapabilityKind.Number, number: 85 },
    })
    const { unmount, container: safeContainer } = render(<GasDetectorDeviceControl device={safe} compact />)
    expect(screen.getByText('Safe')).toBeInTheDocument()
    expect(safeContainer.textContent).not.toMatch(/✅/)
    expect(screen.queryByText('Battery')).not.toBeInTheDocument()
    unmount()

    const alarm = gasDetector([gasCap, concentrationCap], {
      'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: true },
      'gasdetector.gasConcentration': { kind: CapabilityKind.Number, number: 410 },
    })
    const { container: alarmContainer } = render(<GasDetectorDeviceControl device={alarm} compact />)
    expect(screen.getByText(/GAS ALARM \(410 ppm\)/)).toBeInTheDocument()
    expect(alarmContainer.textContent).not.toMatch(/🚨/)
  })
})

describe('GasDetectorDeviceControl without a trustworthy reading', () => {
  const clear = { 'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: false } }
  const alarm = { 'gasdetector.gasDetected': { kind: CapabilityKind.Toggle, toggle: true } }

  it.each([
    { name: 'no value for gas', device: gasDetector([gasCap], {}) },
    { name: 'no state at all', device: { ...gasDetector([gasCap], {}), canonicalState: null } },
    { name: 'offline with an old clear value', device: { ...gasDetector([gasCap], clear), availability: 'Offline' } },
    { name: 'silent with an old clear value', device: { ...gasDetector([gasCap], clear), silent: true } },
  ])('never says it is safe: $name', ({ device }) => {
    for (const compact of [false, true]) {
      const { unmount } = render(<GasDetectorDeviceControl device={device} compact={compact} />)
      expect(screen.getByText('Unknown')).toBeInTheDocument()
      expect(screen.queryByText('Safe')).not.toBeInTheDocument()
      expect(screen.queryByText('Gas clear')).not.toBeInTheDocument()
      unmount()
    }
  })

  it('makes no verdict for a working detector that does not declare gas detection', () => {
    const device = gasDetector([concentrationCap], { 'gasdetector.gasConcentration': { kind: CapabilityKind.Number, number: 12 } })
    render(<GasDetectorDeviceControl device={device} />)
    expect(screen.getByTestId('gas-concentration')).toHaveTextContent('12 ppm')
    expect(screen.queryByText('Safe')).not.toBeInTheDocument()
    expect(screen.queryByText('Unknown')).not.toBeInTheDocument()
    expect(screen.queryByText(/^Gas (clear|unknown|detected)$/)).not.toBeInTheDocument()
  })

  it('keeps the alarm of a detector that went offline during it', () => {
    render(<GasDetectorDeviceControl device={{ ...gasDetector([gasCap], alarm), availability: 'Offline' }} />)
    expect(screen.getByText('GAS ALARM')).toBeInTheDocument()
  })
})
