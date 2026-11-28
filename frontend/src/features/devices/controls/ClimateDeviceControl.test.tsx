import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { formatCanonicalToken } from './capabilityRendering'
import { ClimateDeviceControl } from './ClimateDeviceControl'
import { DrawerPresentationContext } from './drawerPresentation'
import type { TypedClimateDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'

const mockDevice: TypedClimateDevice = {
  id: 'test-device',
  deviceType: 'Climate',
  sourceId: 'src-1',
  friendlyName: 'Test Thermostat',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-03-31T18:00:00Z',
  lastSeenAtUtc: '2026-03-31T18:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-device',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  unmappedProperties: [],
}

function createWrapper() {
  const qc = new QueryClient({
    defaultOptions: { mutations: { retry: false } },
  })
  return function Wrapper({ children }: { children: React.ReactNode }) {
    return <QueryClientProvider client={qc}>{children}</QueryClientProvider>
  }
}

type ClimateOverrides = {
  currentTemperature?: number | null
  occupiedHeatingSetpoint?: number | null
  systemMode?: string | null
  runningState?: string | null
  preset?: string | null
  localTemperatureCalibration?: number | null
  ecoTemperature?: number | null
  comfortTemperature?: number | null
  awayPresetTemperature?: number | null
  boostTime?: number | null
  awayPresetDays?: number | null
  workdaysSchedule?: string | null
  holidaysSchedule?: string | null
  week?: string | null
  availableWeeks?: string[] | null
}

function renderControl(
  overrides: ClimateOverrides = {},
  props: { canControl?: boolean; compact?: boolean } = {},
) {
  const currentTemperature = overrides.currentTemperature === undefined ? 22.5 : overrides.currentTemperature
  const targetTemperature = overrides.occupiedHeatingSetpoint === undefined ? 21 : overrides.occupiedHeatingSetpoint
  const mode = overrides.systemMode === undefined ? 'auto' : overrides.systemMode
  const runningState = overrides.runningState === undefined ? 'idle' : overrides.runningState
  const preset = overrides.preset === undefined ? 'manual' : overrides.preset

  const capabilities: CapabilityAvailability[] = [
    { key: 'climate.currentTemperature', kind: CapabilityKind.Number, controllable: false, label: 'Current temperature', unit: 'celsius' },
    { key: 'climate.targetTemperature', kind: CapabilityKind.Number, controllable: true, label: 'Target temperature', unit: 'celsius', min: 5, max: 30 },
    { key: 'climate.mode', kind: CapabilityKind.Enum, controllable: true, label: 'Mode', allowedTokens: ['system_off', 'heat', 'auto'] },
    { key: 'climate.runningState', kind: CapabilityKind.Enum, controllable: false, label: 'Running state', allowedTokens: ['idle', 'heat'] },
    { key: 'climate.preset', kind: CapabilityKind.Enum, controllable: true, label: 'Preset', allowedTokens: ['schedule', 'manual', 'boost', 'comfort', 'eco', 'away'] },
  ]
  const canonicalState: Record<string, CanonicalCapabilityStateValue | null> = {
    'climate.currentTemperature': currentTemperature === null ? null : { kind: CapabilityKind.Number, number: currentTemperature },
    'climate.targetTemperature': targetTemperature === null ? null : { kind: CapabilityKind.Number, number: targetTemperature },
    'climate.mode': mode === null ? null : { kind: CapabilityKind.Enum, text: mode },
    'climate.runningState': runningState === null ? null : { kind: CapabilityKind.Enum, text: runningState },
    'climate.preset': preset === null ? null : { kind: CapabilityKind.Enum, text: preset },
  }

  const numberAdvanced: [keyof ClimateOverrides, string, string, string?][] = [
    ['localTemperatureCalibration', 'climate.localTemperatureCalibration', 'Local temperature calibration', 'celsius'],
    ['ecoTemperature', 'climate.ecoTemperature', 'Eco temperature', 'celsius'],
    ['comfortTemperature', 'climate.comfortTemperature', 'Comfort temperature', 'celsius'],
    ['awayPresetTemperature', 'climate.awayPresetTemperature', 'Away preset temperature', 'celsius'],
    ['boostTime', 'climate.boostTime', 'Boost time', 'minute'],
    ['awayPresetDays', 'climate.awayPresetDays', 'Away preset days', 'day'],
  ]
  for (const [field, key, label, unit] of numberAdvanced) {
    const v = overrides[field] as number | null | undefined
    if (v !== undefined) {
      capabilities.push({ key, kind: CapabilityKind.Number, controllable: true, label, unit })
      canonicalState[key] = v === null ? null : { kind: CapabilityKind.Number, number: v }
    }
  }

  const textAdvanced: [keyof ClimateOverrides, string, string][] = [
    ['workdaysSchedule', 'climate.workdaysSchedule', 'Workdays schedule'],
    ['holidaysSchedule', 'climate.holidaysSchedule', 'Holidays schedule'],
  ]
  for (const [field, key, label] of textAdvanced) {
    const v = overrides[field] as string | null | undefined
    if (v !== undefined) {
      capabilities.push({ key, kind: CapabilityKind.Text, controllable: true, label })
      canonicalState[key] = v === null ? null : { kind: CapabilityKind.Text, text: v }
    }
  }

  if (overrides.week !== undefined || overrides.availableWeeks !== undefined) {
    capabilities.push({
      key: 'climate.week',
      kind: CapabilityKind.Enum,
      controllable: true,
      label: 'Week',
      allowedTokens: overrides.availableWeeks ?? ['weekdays_weekend', 'six_one', 'every_day', 'per_day'],
    })
    canonicalState['climate.week'] = overrides.week == null ? null : { kind: CapabilityKind.Enum, text: overrides.week }
  }

  const device: TypedClimateDevice = {
    ...mockDevice,
    availabilityDescriptor: { deviceType: 'Climate', capabilities },
    canonicalState,
  }
  return render(
    <ClimateDeviceControl
      device={device}
      canControl={props.canControl ?? true}
      compact={props.compact}
    />,
    { wrapper: createWrapper() },
  )
}

beforeEach(() => {
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

describe('compact view', () => {
  it('renders current temperature', () => {
    renderControl({}, { compact: true })
    expect(screen.getByText('22.5 °C')).toBeInTheDocument()
  })

  it('renders setpoint', () => {
    renderControl({}, { compact: true })
    expect(screen.getAllByText('21 °C').length).toBeGreaterThan(0)
  })

  it('shows system mode', () => {
    renderControl({ systemMode: 'heat' }, { compact: true })
    expect(screen.getByText(/HEAT/i)).toBeInTheDocument()
  })
})

describe('full view', () => {
  it('shows the room temperature beside the target', () => {
    renderControl()
    expect(screen.getByTestId('climate-state-line')).toHaveTextContent('room 22.5 °C')
  })

  it('says what the unit is doing from its running state, with the target it works towards', () => {
    renderControl({ runningState: 'heat' })
    expect(screen.getByTestId('climate-state-line')).toHaveTextContent('Heating to 21 °C · room 22.5 °C')
  })

  it('shows target temperature and slider', () => {
    renderControl()
    expect(screen.getByText(/Target temperature/i)).toBeInTheDocument()
    expect(screen.getAllByText(/21/i).length).toBeGreaterThan(0)
    expect(screen.getByRole('slider')).toBeInTheDocument()
  })

  it('sends a canonical climate.targetTemperature Number on slider commit', async () => {
    const user = setupUser()
    renderControl()

    const slider = screen.getByRole('slider')
    slider.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-device', {
        deviceType: CanonicalDeviceType.Climate,
        values: [{ key: 'climate.targetTemperature', kind: CapabilityKind.Number, numberValue: 21.5 }],
      })
    })
  })

  it('sends a canonical climate.mode token when clicking mode buttons', async () => {
    const user = setupUser()
    renderControl()

    await user.click(screen.getByRole('button', { name: 'Mode: Heat' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-device', {
        deviceType: CanonicalDeviceType.Climate,
        values: [{ key: 'climate.mode', kind: CapabilityKind.Enum, tokenValue: 'heat' }],
      })
    })
  })

  it('shows calibration info', () => {
    renderControl({ localTemperatureCalibration: 1.5 })
    expect(screen.getByText(/Calibration:/)).toBeInTheDocument()
    expect(screen.getByText(/\+1.5 °C/)).toBeInTheDocument()
  })
})

const currentTempCap: CapabilityAvailability = { key: 'climate.currentTemperature', kind: CapabilityKind.Number, controllable: false, label: 'Current temperature', unit: 'celsius' }
const targetTempCap: CapabilityAvailability = { key: 'climate.targetTemperature', kind: CapabilityKind.Number, controllable: true, label: 'Target temperature', unit: 'celsius', min: 5, max: 30 }
const modeCap: CapabilityAvailability = { key: 'climate.mode', kind: CapabilityKind.Enum, controllable: true, label: 'Mode', allowedTokens: ['system_off', 'heat', 'auto'] }
const presetCap: CapabilityAvailability = { key: 'climate.preset', kind: CapabilityKind.Enum, controllable: true, label: 'Preset', allowedTokens: ['comfort', 'eco', 'manual'] }

function canonicalClimate(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedClimateDevice {
  return { ...mockDevice, availabilityDescriptor: { deviceType: 'Climate', capabilities }, canonicalState }
}

describe('ClimateDeviceControl (canonical descriptor rendering)', () => {
  it('seeds the target-temperature slider from the canonical value (°C, no conversion)', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, presetCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 23 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.preset': { kind: CapabilityKind.Enum, text: 'manual' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('slider')).toHaveAttribute('aria-valuenow', '23')
    expect(screen.getByText('23 °C')).toBeInTheDocument()
    expect(screen.getByTestId('climate-state-line')).toHaveTextContent('room 19 °C')
  })

  it('absence: the system-mode buttons are NOT in the DOM when the descriptor omits climate.mode', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, presetCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 23 },
      'climate.preset': { kind: CapabilityKind.Enum, text: 'manual' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByRole('button', { name: 'Mode: Heat' })).toBeNull()
  })

  it('controllability: climate.targetTemperature controllable:false makes the setpoint slider non-interactive even with canControl true', () => {
    const device = canonicalClimate([currentTempCap, { ...targetTempCap, controllable: false }, modeCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 23 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('slider')).toHaveAttribute('tabindex', '-1')
  })

  it('the system-mode buttons render from the descriptor allowedTokens with friendly labels (incl. "Off" for system_off)', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 23 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('button', { name: 'Mode: Off' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Mode: Heat' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Mode: Auto' })).toBeInTheDocument()
  })

  it('interaction: the setpoint slider commits a canonical climate.targetTemperature Number', async () => {
    const user = setupUser()
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 23 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const slider = screen.getByRole('slider')
    slider.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-device', {
        deviceType: CanonicalDeviceType.Climate,
        values: [{ key: 'climate.targetTemperature', kind: CapabilityKind.Number, numberValue: 23.5 }],
      })
    })
  })

  it('interaction: clicking the "Off" system-mode button commits the canonical token `system_off` (NOT vendor `off`)', async () => {
    const user = setupUser()
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 23 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'auto' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: 'Mode: Off' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-device', {
        deviceType: CanonicalDeviceType.Climate,
        values: [{ key: 'climate.mode', kind: CapabilityKind.Enum, tokenValue: 'system_off' }],
      })
    })
  })

  it('interaction: clicking a system-mode button commits the canonical climate.mode token', async () => {
    const user = setupUser()
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 23 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'auto' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: 'Mode: Heat' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-device', {
        deviceType: CanonicalDeviceType.Climate,
        values: [{ key: 'climate.mode', kind: CapabilityKind.Enum, tokenValue: 'heat' }],
      })
    })
  })
})

const childLockCap: CapabilityAvailability = { key: 'climate.childLock', kind: CapabilityKind.Enum, controllable: true, label: 'Child lock', allowedTokens: ['locked', 'unlocked'] }
const awayModeCap: CapabilityAvailability = { key: 'climate.awayMode', kind: CapabilityKind.Enum, controllable: true, label: 'Away mode', allowedTokens: ['enabled', 'disabled'] }
const calibrationCap: CapabilityAvailability = { key: 'climate.localTemperatureCalibration', kind: CapabilityKind.Number, controllable: true, label: 'Local temperature calibration', unit: 'celsius' }

describe('ClimateDeviceControl (canonical ADVANCED fields — #71)', () => {
  it('absence: an advanced toggle NOT in the descriptor is not rendered (childLock omitted → no Child lock switch)', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 23 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByText('Child lock')).toBeNull()
  })

  it('childLock switch reflects the canonical token (locked → checked) and commits the canonical Enum token on toggle', async () => {
    const user = setupUser()
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, childLockCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 23 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.childLock': { kind: CapabilityKind.Enum, text: 'unlocked' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const childLockSwitch = screen.getByText('Child lock').parentElement!.querySelector('input')!
    expect(childLockSwitch).not.toBeChecked()
    await user.click(childLockSwitch)
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-device', {
        deviceType: CanonicalDeviceType.Climate,
        values: [{ key: 'climate.childLock', kind: CapabilityKind.Enum, tokenValue: 'locked' }],
      })
    })
  })

  it('awayMode switch commits the canonical enabled/disabled token (enabled when turning on)', async () => {
    const user = setupUser()
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, awayModeCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 23 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.awayMode': { kind: CapabilityKind.Enum, text: 'disabled' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const awaySwitch = screen.getByText('Away mode').parentElement!.querySelector('input')!
    await user.click(awaySwitch)
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-device', {
        deviceType: CanonicalDeviceType.Climate,
        values: [{ key: 'climate.awayMode', kind: CapabilityKind.Enum, tokenValue: 'enabled' }],
      })
    })
  })

  it('calibration: the value reads from canonicalState and editing commits a canonical climate.localTemperatureCalibration Number', async () => {
    const user = setupUser()
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, calibrationCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 23 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.localTemperatureCalibration': { kind: CapabilityKind.Number, number: 1.5 },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.getByText(/\+1.5 °C/)).toBeInTheDocument()
    await user.click(screen.getByText(/\+1.5 °C/))
    const input = screen.getByRole('textbox') as HTMLInputElement
    await user.clear(input)
    await user.type(input, '2')
    await user.click(screen.getByTestId('CheckIcon').closest('button')!)
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-device', {
        deviceType: CanonicalDeviceType.Climate,
        values: [{ key: 'climate.localTemperatureCalibration', kind: CapabilityKind.Number, numberValue: 2 }],
      })
    })
  })
})

const currentHumidityCap: CapabilityAvailability = { key: 'climate.currentHumidity', kind: CapabilityKind.Number, controllable: false, label: 'Current humidity', unit: 'percent', min: 0, max: 100 }
const targetHumidityCap: CapabilityAvailability = { key: 'climate.targetHumidity', kind: CapabilityKind.Number, controllable: true, label: 'Target humidity', unit: 'percent', min: 0, max: 100 }
const acFanModeCap: CapabilityAvailability = { key: 'climate.fanMode', kind: CapabilityKind.Enum, controllable: true, label: 'Fan mode', allowedTokens: ['auto', 'low', 'medium', 'high', 'turbo'] }
const swingModeCap: CapabilityAvailability = { key: 'climate.swingMode', kind: CapabilityKind.Enum, controllable: true, label: 'Swing mode', allowedTokens: ['off', 'on', 'auto'] }
const swingHorizontalModeCap: CapabilityAvailability = { key: 'climate.swingHorizontalMode', kind: CapabilityKind.Enum, controllable: true, label: 'Swing horizontal mode', allowedTokens: ['off', 'on', 'auto'] }

describe('ClimateDeviceControl (AC air-handling — humidity + fan/swing)', () => {
  it('renders the current-humidity readout + a swing selector when the descriptor advertises them', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, currentHumidityCap, swingModeCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 24 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 21 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'auto' },
      'climate.currentHumidity': { kind: CapabilityKind.Number, number: 48 },
      'climate.swingMode': { kind: CapabilityKind.Enum, text: 'auto' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('climate-current-humidity')).toHaveTextContent('48 %')
    expect(screen.getByTestId('climate-swing-mode')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Auto' })).toBeInTheDocument()
  })

  it('renders the fan-mode selector and the swing-horizontal selector when advertised', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, acFanModeCap, swingHorizontalModeCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 24 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 21 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'auto' },
      'climate.fanMode': { kind: CapabilityKind.Enum, text: 'medium' },
      'climate.swingHorizontalMode': { kind: CapabilityKind.Enum, text: 'off' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('climate-fan-mode')).toBeInTheDocument()
    expect(screen.getByTestId('climate-swing-horizontal-mode')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Medium' })).toHaveClass('MuiChip-filled')
  })

  it('absence: a TRV that omits humidity/fan/swing renders NO air-handling section', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, presetCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.preset': { kind: CapabilityKind.Enum, text: 'manual' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('climate-air-handling')).toBeNull()
    expect(screen.queryByTestId('climate-swing-mode')).toBeNull()
    expect(screen.queryByTestId('climate-fan-mode')).toBeNull()
  })

  it('interaction: clicking a swing-mode chip commits the canonical climate.swingMode token', async () => {
    const user = setupUser()
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, swingModeCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 24 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 21 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'auto' },
      'climate.swingMode': { kind: CapabilityKind.Enum, text: 'off' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: 'On' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-device', {
        deviceType: CanonicalDeviceType.Climate,
        values: [{ key: 'climate.swingMode', kind: CapabilityKind.Enum, tokenValue: 'on' }],
      })
    })
  })

  it('interaction: the target-humidity slider commits a canonical climate.targetHumidity Number', async () => {
    const user = setupUser()
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, targetHumidityCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 24 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 21 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'auto' },
      'climate.targetHumidity': { kind: CapabilityKind.Number, number: 50 },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const slider = screen.getByRole('slider', { name: 'Target humidity' })
    expect(slider).toHaveValue('50')
    slider.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-device', {
        deviceType: CanonicalDeviceType.Climate,
        values: [{ key: 'climate.targetHumidity', kind: CapabilityKind.Number, numberValue: 51 }],
      })
    })
  })
})

const ecoTempCap: CapabilityAvailability = { key: 'climate.ecoTemperature', kind: CapabilityKind.Number, controllable: true, label: 'Eco temperature', unit: 'celsius' }
const awayTempCap: CapabilityAvailability = { key: 'climate.awayPresetTemperature', kind: CapabilityKind.Number, controllable: true, label: 'Away preset temperature', unit: 'celsius' }
const boostTimeCap: CapabilityAvailability = { key: 'climate.boostTime', kind: CapabilityKind.Number, controllable: true, label: 'Boost time', unit: 'second' }
const awayDaysCap: CapabilityAvailability = { key: 'climate.awayPresetDays', kind: CapabilityKind.Number, controllable: true, label: 'Away preset days', unit: 'day' }
const weekCap: CapabilityAvailability = { key: 'climate.week', kind: CapabilityKind.Enum, controllable: true, label: 'Week', allowedTokens: ['weekdays_weekend', 'every_day'] }
const workdaysScheduleCap: CapabilityAvailability = { key: 'climate.workdaysSchedule', kind: CapabilityKind.Text, controllable: true, label: 'Workdays schedule' }

describe('ClimateDeviceControl (TRV advanced fields surface when advertised — not preset-gated)', () => {
  it('renders eco / away-temp / boost / away-days value chips when advertised, even on the manual preset', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, presetCap, ecoTempCap, awayTempCap, boostTimeCap, awayDaysCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.preset': { kind: CapabilityKind.Enum, text: 'manual' },
      'climate.ecoTemperature': { kind: CapabilityKind.Number, number: 17 },
      'climate.awayPresetTemperature': { kind: CapabilityKind.Number, number: 12 },
      'climate.boostTime': { kind: CapabilityKind.Number, number: 300 },
      'climate.awayPresetDays': { kind: CapabilityKind.Number, number: 30 },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('climate-advanced-settings')).toBeInTheDocument()
    expect(screen.getByTestId('climate-eco-temperature')).toHaveTextContent('17 °C')
    expect(screen.getByTestId('climate-away-preset-temperature')).toHaveTextContent('12 °C')
    expect(screen.getByTestId('climate-boost-time')).toHaveTextContent('300 s')
    expect(screen.getByTestId('climate-away-preset-days')).toHaveTextContent('30 d')
  })

  it('refuses a fraction of a day instead of rounding it', async () => {
    const user = setupUser()
    const awayPresetCap = { ...presetCap, allowedTokens: ['manual', 'away'] }
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, awayPresetCap, awayDaysCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.preset': { kind: CapabilityKind.Enum, text: 'away' },
      'climate.awayPresetDays': { kind: CapabilityKind.Number, number: 30 },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByText(/^Away days:/))
    const input = screen.getByRole('textbox')
    await user.clear(input)
    await user.type(input, '2,5')

    expect(screen.getByText('Enter a whole number')).toBeInTheDocument()
    await waitFor(() => expect(screen.getByTestId('CheckIcon').closest('button')).toBeDisabled())
    expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).not.toHaveBeenCalled()
  })

  it('renders a week selector when advertised and commits the canonical climate.week token', async () => {
    const user = setupUser()
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, presetCap, weekCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.preset': { kind: CapabilityKind.Enum, text: 'manual' },
      'climate.week': { kind: CapabilityKind.Enum, text: 'weekdays_weekend' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const weekBox = screen.getByTestId('climate-week')
    expect(weekBox).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Every day' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-device', {
        deviceType: CanonicalDeviceType.Climate,
        values: [{ key: 'climate.week', kind: CapabilityKind.Enum, tokenValue: 'every_day' }],
      })
    })
  })

  it('renders the workdays schedule editor when advertised on a non-schedule preset', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, presetCap, workdaysScheduleCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.preset': { kind: CapabilityKind.Enum, text: 'manual' },
      'climate.workdaysSchedule': { kind: CapabilityKind.Text, text: '06:00/21.0 22:00/17.0' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('climate-advanced-schedules')).toBeInTheDocument()
  })

  it('absence: an AC that omits all advanced TRV fields renders NO advanced-settings block', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 24 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 21 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'auto' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('climate-advanced-settings')).toBeNull()
  })
})

const acModeCap: CapabilityAvailability = { key: 'climate.mode', kind: CapabilityKind.Enum, controllable: true, label: 'Mode', allowedTokens: ['system_off', 'heat', 'cool', 'auto', 'dry', 'fan_only'] }
const heatingSetpointCap: CapabilityAvailability = { key: 'climate.heatingSetpoint', kind: CapabilityKind.Number, controllable: true, label: 'Heating setpoint', unit: 'celsius', min: 16, max: 30, step: 0.5 }
const coolingSetpointCap: CapabilityAvailability = { key: 'climate.coolingSetpoint', kind: CapabilityKind.Number, controllable: true, label: 'Cooling setpoint', unit: 'celsius', min: 16, max: 30, step: 0.5 }

describe('ClimateDeviceControl (calibration label)', () => {
  it('renders the calibration value ONCE without a double colon ("Calibration: -0.5°C", not ": -0.5°C")', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, calibrationCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 23 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.localTemperatureCalibration': { kind: CapabilityKind.Number, number: -0.5 },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getAllByText('Calibration:')).toHaveLength(1)
    expect(screen.getByText('-0.5 °C')).toBeInTheDocument()
    expect(screen.queryByText(/:\s*-0\.5°C/)).toBeNull()
  })

  it('prefixes the OTHER (labelled) inline-edit chips with their label (e.g. "Eco: 17°C")', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, presetCap, ecoTempCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.preset': { kind: CapabilityKind.Enum, text: 'eco' },
      'climate.ecoTemperature': { kind: CapabilityKind.Number, number: 17 },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('Eco: 17 °C')).toBeInTheDocument()
  })
})

describe('ClimateDeviceControl (distinct AC mode icons)', () => {
  it('gives each of the 6 AC modes a DISTINCT MUI icon (cool/auto/dry/fan_only no longer collapse to one glyph)', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, acModeCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 24 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 21 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'cool' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const iconFor = (mode: string) =>
      screen
        .getByRole('button', { name: `Mode: ${formatCanonicalToken(mode)}` })
        .querySelector('svg')
        ?.getAttribute('data-testid')

    const icons = {
      system_off: iconFor('system_off'),
      heat: iconFor('heat'),
      cool: iconFor('cool'),
      auto: iconFor('auto'),
      dry: iconFor('dry'),
      fan_only: iconFor('fan_only'),
    }
    expect(icons.system_off).toBe('PowerSettingsNewIcon')
    expect(icons.heat).toBe('WhatshotIcon')
    expect(icons.cool).toBe('AcUnitIcon')
    expect(icons.auto).toBe('ThermostatAutoIcon')
    expect(icons.dry).toBe('WaterDropIcon')
    expect(icons.fan_only).toBe('AirIcon')
    const values = Object.values(icons)
    expect(new Set(values).size).toBe(6)
  })
})

describe('ClimateDeviceControl (AC dual setpoints)', () => {
  it('renders heating + cooling setpoint steppers when the descriptor advertises them', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, acModeCap, heatingSetpointCap, coolingSetpointCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 24 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'auto' },
      'climate.heatingSetpoint': { kind: CapabilityKind.Number, number: 20 },
      'climate.coolingSetpoint': { kind: CapabilityKind.Number, number: 24 },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('climate-setpoint-band')).toBeInTheDocument()
    expect(screen.getByTestId('climate-heating-setpoint')).toHaveTextContent('20 °C')
    expect(screen.getByTestId('climate-cooling-setpoint')).toHaveTextContent('24 °C')
  })

  it('the cooling-setpoint "+" stepper commits a canonical climate.coolingSetpoint Number (one step up, clamped)', async () => {
    const user = setupUser()
    const device = canonicalClimate([currentTempCap, targetTempCap, acModeCap, coolingSetpointCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 24 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'auto' },
      'climate.coolingSetpoint': { kind: CapabilityKind.Number, number: 24 },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: /increase cooling setpoint/i }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-device', {
        deviceType: CanonicalDeviceType.Climate,
        values: [{ key: 'climate.coolingSetpoint', kind: CapabilityKind.Number, numberValue: 24.5 }],
      })
    })
  })

  it('the heating-setpoint "−" stepper commits a canonical climate.heatingSetpoint Number (one step down)', async () => {
    const user = setupUser()
    const device = canonicalClimate([currentTempCap, targetTempCap, acModeCap, heatingSetpointCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 24 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'auto' },
      'climate.heatingSetpoint': { kind: CapabilityKind.Number, number: 20 },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: /decrease heating setpoint/i }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-device', {
        deviceType: CanonicalDeviceType.Climate,
        values: [{ key: 'climate.heatingSetpoint', kind: CapabilityKind.Number, numberValue: 19.5 }],
      })
    })
  })

  it('absence: a TRV that omits both setpoints renders NO setpoint band', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, presetCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.preset': { kind: CapabilityKind.Enum, text: 'manual' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('climate-setpoint-band')).toBeNull()
  })
})

describe('ClimateDeviceControl (heading, week label, humidity rounding, empty-band gating)', () => {
  it('does NOT render its own duplicate "Climate Controls" overline (the page already renders the h3 title)', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 23 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByText(/climate controls/i)).toBeNull()
  })

  it('humanizes the week-mode selector labels via formatCanonicalToken ("Weekdays & weekend", not "Weekdays weekend")', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, presetCap, weekCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.preset': { kind: CapabilityKind.Enum, text: 'manual' },
      'climate.week': { kind: CapabilityKind.Enum, text: 'weekdays_weekend' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('button', { name: 'Weekdays & weekend' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Every day' })).toBeInTheDocument()
    expect(screen.queryByText(/weekdays_weekend/)).toBeNull()
    expect(screen.queryByText(/Weekdays weekend/)).toBeNull()
  })

  it('rounds the current-humidity readout to an integer (49.8 → "50%")', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, currentHumidityCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 24 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 21 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'auto' },
      'climate.currentHumidity': { kind: CapabilityKind.Number, number: 49.8 },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('climate-current-humidity')).toHaveTextContent('50 %')
    expect(screen.getByTestId('climate-current-humidity')).not.toHaveTextContent('49.8')
  })

  it('does NOT render the advanced-toggles band for an AC (no child-lock/away/auto-lock/window-detect → no empty divider)', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, acModeCap, currentHumidityCap, swingModeCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 24 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 21 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'auto' },
      'climate.currentHumidity': { kind: CapabilityKind.Number, number: 50 },
      'climate.swingMode': { kind: CapabilityKind.Enum, text: 'auto' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('climate-advanced-toggles')).toBeNull()
  })

  it('DOES render the advanced-toggles band for a TRV that advertises a child-lock toggle', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, childLockCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.childLock': { kind: CapabilityKind.Enum, text: 'unlocked' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('climate-advanced-toggles')).toBeInTheDocument()
  })
})

const batteryLevelCap: CapabilityAvailability = {
  key: 'climate.batteryLevel',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'Battery level',
  unit: 'percent',
  min: 0,
  max: 100,
}
const batteryLowCap: CapabilityAvailability = {
  key: 'climate.batteryLow',
  kind: CapabilityKind.Toggle,
  controllable: false,
  label: 'Battery low',
}

describe('ClimateDeviceControl (climate.batteryLevel — battery % chip)', () => {
  it('shows the battery percentage chip from the canonical battery-level value when the descriptor declares it', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, batteryLevelCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.batteryLevel': { kind: CapabilityKind.Number, number: 85 },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('85 %')).toBeInTheDocument()
  })

  it('rounds and shows a full 100% battery reading', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, batteryLevelCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.batteryLevel': { kind: CapabilityKind.Number, number: 100 },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('100 %')).toBeInTheDocument()
  })

  it('battery chip has a descriptive aria-label for screen readers', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, batteryLevelCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.batteryLevel': { kind: CapabilityKind.Number, number: 72 },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByLabelText(/battery: 72\s%/i)).toBeInTheDocument()
  })

  it('colours the battery chip error when climate.batteryLow is also set', () => {
    const { container } = render(<ClimateDeviceControl device={canonicalClimate(
      [currentTempCap, targetTempCap, modeCap, batteryLevelCap, batteryLowCap],
      {
        'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
        'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
        'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
        'climate.batteryLevel': { kind: CapabilityKind.Number, number: 8 },
        'climate.batteryLow': { kind: CapabilityKind.Toggle, toggle: true },
      },
    )} canControl />, { wrapper: createWrapper() })
    const chip = container.querySelector('.MuiChip-colorError')
    expect(chip).toBeInTheDocument()
    expect(chip?.textContent).toContain('8\u00a0%')
  })

  it('absence: NO battery-% element in the DOM when the descriptor omits climate.batteryLevel', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByLabelText(/battery:/i)).toBeNull()
    expect(screen.queryByText('85%')).toBeNull()
  })

  it('anti-fabrication: no battery-% chip when the descriptor declares climate.batteryLevel but the value is null', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, batteryLevelCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.batteryLevel': null,
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByLabelText(/battery:/i)).toBeNull()
  })

  it('dying battery: shows "0%" (0 is a real reading, not treated as absent)', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, batteryLevelCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.batteryLevel': { kind: CapabilityKind.Number, number: 0 },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('0 %')).toBeInTheDocument()
    expect(screen.getByLabelText(/battery: 0\s%/i)).toBeInTheDocument()
  })
})

describe('raw canonical tokens never reach a resident-facing string', () => {
  const multiWordModes: CapabilityAvailability = {
    key: 'climate.mode',
    kind: CapabilityKind.Enum,
    controllable: true,
    label: 'Mode',
    allowedTokens: ['system_off', 'fan_only', 'heat_cool'],
  }
  const multiWordPresets: CapabilityAvailability = {
    key: 'climate.preset',
    kind: CapabilityKind.Enum,
    controllable: true,
    label: 'Preset',
    allowedTokens: ['boost_10min', 'away_long'],
  }

  it('humanises every mode and preset token, in the accessible name as well as the label', () => {
    const device = canonicalClimate([multiWordModes, multiWordPresets], {
      'climate.mode': { kind: CapabilityKind.Enum, text: 'fan_only' },
      'climate.preset': { kind: CapabilityKind.Enum, text: 'boost_10min' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const parts: string[] = [document.body.textContent ?? '']
    for (const element of document.body.querySelectorAll('*')) {
      for (const attribute of Array.from(element.attributes)) parts.push(attribute.value)
    }
    const surface = parts.join('\n')

    for (const token of ['system_off', 'fan_only', 'heat_cool', 'boost_10min', 'away_long']) {
      expect(surface, `the raw canonical token "${token}" reached a resident-facing string`).not.toContain(
        token,
      )
    }

    expect(surface).toContain('Mode: Fan only')
    expect(surface).toContain('Boost 10min')
  })
})

describe('ClimateDeviceControl inside the Basic drawer', () => {
  const device = canonicalClimate([currentTempCap, targetTempCap, modeCap, presetCap, calibrationCap], {
    'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
    'climate.targetTemperature': { kind: CapabilityKind.Number, number: 23 },
    'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
    'climate.preset': { kind: CapabilityKind.Enum, text: 'schedule' },
    'climate.localTemperatureCalibration': { kind: CapabilityKind.Number, number: 1.5 },
  })
  let settingsTarget: HTMLElement

  function renderInDrawer() {
    settingsTarget = document.createElement('div')
    document.body.appendChild(settingsTarget)
    render(
      <DrawerPresentationContext.Provider value={{ settingsTarget }}>
        <ClimateDeviceControl device={device} canControl showExtraInfo={false} />
      </DrawerPresentationContext.Provider>,
      { wrapper: createWrapper() },
    )
  }

  afterEach(() => {
    cleanup()
    settingsTarget.remove()
  })

  it('keeps the calibration out of the control and in the collapsed Settings, where it still commits', async () => {
    const user = setupUser()
    renderInDrawer()

    expect(within(settingsTarget).getByTestId('basic-drawer-settings')).toHaveTextContent('Settings · 1')
    expect(screen.getByRole('button', { name: /Settings/ })).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByText(/Calibration:/)).not.toBeVisible()

    await user.click(screen.getByRole('button', { name: /Settings/ }))
    await user.click(screen.getByText(/\+1.5 °C/))
    const input = screen.getByRole('textbox') as HTMLInputElement
    await user.clear(input)
    await user.type(input, '2')
    await user.click(screen.getByTestId('CheckIcon').closest('button')!)
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-device', {
        deviceType: CanonicalDeviceType.Climate,
        values: [{ key: 'climate.localTemperatureCalibration', kind: CapabilityKind.Number, numberValue: 2 }],
      })
    })
  })

  it('leaves no empty footer band behind when the calibration was the only thing in it', () => {
    renderInDrawer()

    expect(screen.queryByText(/Schedules/)).not.toBeInTheDocument()
    expect(settingsTarget.querySelectorAll('[data-testid="basic-drawer-settings"]')).toHaveLength(1)
  })

  it('keeps the week-mode selector visible on the schedule preset while the Schedules link stays hidden', () => {
    const scheduled = canonicalClimate([currentTempCap, targetTempCap, modeCap, presetCap, weekCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 22 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
      'climate.preset': { kind: CapabilityKind.Enum, text: 'schedule' },
      'climate.week': { kind: CapabilityKind.Enum, text: 'weekdays_weekend' },
    })
    render(<ClimateDeviceControl device={scheduled} canControl showExtraInfo={false} />, { wrapper: createWrapper() })

    expect(screen.getByRole('button', { name: 'Every day' })).toBeInTheDocument()
    expect(screen.queryByText(/Schedules/)).not.toBeInTheDocument()
  })
})

describe('ClimateDeviceControl state line', () => {
  const acModeTokens: CapabilityAvailability = { ...acModeCap, allowedTokens: ['system_off', 'heat', 'cool', 'auto'] }
  const runningCap: CapabilityAvailability = { key: 'climate.runningState', kind: CapabilityKind.Enum, controllable: false, label: 'Running state', allowedTokens: ['idle', 'heat', 'cool'] }

  function line(mode: string | null, running: string | null, current: number | null, target: number | null): string | null {
    const caps = [currentTempCap, targetTempCap, acModeTokens, ...(running === null ? [] : [runningCap])]
    const state: Record<string, CanonicalCapabilityStateValue | null> = {
      'climate.currentTemperature': current === null ? null : { kind: CapabilityKind.Number, number: current },
      'climate.targetTemperature': target === null ? null : { kind: CapabilityKind.Number, number: target },
      'climate.mode': mode === null ? null : { kind: CapabilityKind.Enum, text: mode },
    }
    if (running !== null) state['climate.runningState'] = { kind: CapabilityKind.Enum, text: running }
    const { unmount } = render(<ClimateDeviceControl device={canonicalClimate(caps, state)} canControl />, { wrapper: createWrapper() })
    const text = screen.queryByTestId('climate-state-line')?.textContent?.replace(/\u00a0/g, ' ') ?? null
    unmount()
    return text
  }

  it('says the unit is off, with what it is set to and the room reading', () => {
    expect(line('system_off', null, 25.5, 26)).toBe('Off · set to 26 °C · room 25.5 °C')
    expect(line('system_off', 'heat', 25.5, 26)).toBe('Off · set to 26 °C · room 25.5 °C')
  })

  it('reports heating or cooling towards the target from the running state', () => {
    expect(line('heat', 'heat', 19, 21)).toBe('Heating to 21 °C · room 19 °C')
    expect(line('cool', 'cool', 27, 24)).toBe('Cooling to 24 °C · room 27 °C')
    expect(line('auto', 'idle', 26, 24)).toBe('Idle · room 26 °C')
  })

  it('never infers heating, cooling or idle from the temperatures when no running state is reported', () => {
    expect(line('heat', null, 19, 21)).toBe('Heat · set to 21 °C · room 19 °C')
    expect(line('heat', null, 23, 21)).toBe('Heat · set to 21 °C · room 23 °C')
    expect(line('cool', null, 27, 24)).toBe('Cool · set to 24 °C · room 27 °C')
    expect(line('auto', null, 27, 24)).toBe('Auto · set to 24 °C · room 27 °C')
  })

  it('works to the cooling setpoint in cool mode when the device declares one', () => {
    const caps = [currentTempCap, targetTempCap, heatingSetpointCap, coolingSetpointCap, acModeTokens, runningCap]
    const numberState = (n: number): CanonicalCapabilityStateValue => ({ kind: CapabilityKind.Number, number: n })
    const device = canonicalClimate(caps, {
      'climate.currentTemperature': numberState(27),
      'climate.targetTemperature': numberState(20),
      'climate.heatingSetpoint': numberState(20),
      'climate.coolingSetpoint': numberState(24),
      'climate.mode': { kind: CapabilityKind.Enum, text: 'cool' },
      'climate.runningState': { kind: CapabilityKind.Enum, text: 'cool' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('climate-state-line').textContent?.replace(/\u00a0/g, ' ')).toBe('Cooling to 24 °C · room 27 °C')
  })

  it('is a status sentence, not a heading in the page outline', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, acModeTokens], {
      'climate.mode': { kind: CapabilityKind.Enum, text: 'system_off' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('climate-state-line').tagName).toBe('P')
  })

  it('degrades to what is known when a reading is missing', () => {
    expect(line('heat', null, null, 21)).toBe('Heat · set to 21 °C')
    expect(line(null, null, null, null)).toBeNull()
  })

  it('names every mode in visible text, not only in a tooltip', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, acModeTokens], {
      'climate.mode': { kind: CapabilityKind.Enum, text: 'system_off' },
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    for (const word of ['Off', 'Heat', 'Cool', 'Auto']) {
      expect(screen.getByRole('button', { name: `Mode: ${word}` })).toHaveTextContent(word)
    }
    expect(screen.getByRole('button', { name: 'Mode: Off' })).toHaveAttribute('aria-pressed', 'true')
  })
})

describe('ClimateDeviceControl air handling in the Basic drawer', () => {
  const device = canonicalClimate(
    [currentTempCap, targetTempCap, acModeCap, currentHumidityCap, acFanModeCap, swingModeCap, swingHorizontalModeCap, calibrationCap],
    {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 25.5 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 26 },
      'climate.mode': { kind: CapabilityKind.Enum, text: 'system_off' },
      'climate.currentHumidity': { kind: CapabilityKind.Number, number: 43 },
      'climate.fanMode': { kind: CapabilityKind.Enum, text: 'auto' },
      'climate.swingMode': { kind: CapabilityKind.Enum, text: 'off' },
      'climate.swingHorizontalMode': { kind: CapabilityKind.Enum, text: 'off' },
      'climate.localTemperatureCalibration': { kind: CapabilityKind.Number, number: 0 },
    },
  )
  let settingsTarget: HTMLElement

  afterEach(() => {
    cleanup()
    settingsTarget.remove()
  })

  function renderIn(drawer: boolean) {
    settingsTarget = document.createElement('div')
    document.body.appendChild(settingsTarget)
    render(
      drawer ? (
        <DrawerPresentationContext.Provider value={{ settingsTarget }}>
          <ClimateDeviceControl device={device} canControl showExtraInfo={false} />
        </DrawerPresentationContext.Provider>
      ) : (
        <ClimateDeviceControl device={device} canControl />
      ),
      { wrapper: createWrapper() },
    )
  }

  it('collapses fan, swing, horizontal swing and calibration into one Settings group', () => {
    renderIn(true)
    const group = within(settingsTarget).getByTestId('basic-drawer-settings')
    expect(group).toHaveTextContent('Settings · 4')
    expect(settingsTarget.querySelectorAll('[data-testid="basic-drawer-settings"]')).toHaveLength(1)
    expect(within(group).getByTestId('climate-fan-mode')).toBeInTheDocument()
    expect(within(group).getByTestId('climate-swing-mode')).toBeInTheDocument()
    expect(within(group).getByTestId('climate-swing-horizontal-mode')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Settings/ })).toHaveAttribute('aria-expanded', 'false')
  })

  it('shows humidity as a plain reading, not under an Air handling heading', () => {
    renderIn(true)
    expect(screen.queryByText('Air handling')).toBeNull()
    expect(screen.getByTestId('climate-current-humidity')).toHaveTextContent('Current humidity: 43 %')
    expect(screen.getByTestId('climate-current-humidity').closest('.MuiChip-root')).toBeNull()
  })

  it('keeps every selector visible in place on an Advanced page', () => {
    renderIn(false)
    expect(screen.getByText('Air handling')).toBeInTheDocument()
    expect(screen.getByTestId('climate-fan-mode')).toBeVisible()
    expect(screen.getByTestId('climate-swing-mode')).toBeVisible()
    expect(screen.getByTestId('climate-swing-horizontal-mode')).toBeVisible()
    expect(settingsTarget.querySelector('[data-testid="basic-drawer-settings"]')).toBeNull()
  })
})

describe('ClimateDeviceControl values the device has not reported', () => {
  it('reads "—" on the dial for an unreported setpoint, never the handle\'s resting place', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': null,
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.getByRole('slider', { name: 'Target temperature' })).toHaveTextContent('—')
    expect(screen.queryByText('20 °C')).toBeNull()
  })

  it('reads "—" for an unreported target humidity, never the range minimum', () => {
    const device = canonicalClimate([currentTempCap, targetTempCap, { ...targetHumidityCap, min: 30 }], {
      'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
      'climate.targetTemperature': { kind: CapabilityKind.Number, number: 21 },
      'climate.targetHumidity': null,
    })
    render(<ClimateDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const readout = screen.getByTestId('climate-target-humidity').firstElementChild!
    expect(readout).toHaveTextContent('—')
    expect(readout).not.toHaveTextContent('30')
  })
})
