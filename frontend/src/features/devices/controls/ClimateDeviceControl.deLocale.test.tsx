import { render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ClimateDeviceControl } from './ClimateDeviceControl'
import { stubBrowserLocale } from '../../../test/browserLocale'
import type { TypedClimateDevice } from '../../../contracts/typedDeviceContracts'
import { CapabilityKind, type CapabilityAvailability } from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'

stubBrowserLocale('de-DE')

const capabilities: CapabilityAvailability[] = [
  { key: 'climate.currentTemperature', kind: CapabilityKind.Number, controllable: false, label: 'Current temperature', unit: 'celsius' },
  { key: 'climate.targetTemperature', kind: CapabilityKind.Number, controllable: true, label: 'Target temperature', unit: 'celsius', min: 5, max: 30 },
  { key: 'climate.mode', kind: CapabilityKind.Enum, controllable: true, label: 'Mode', allowedTokens: ['system_off', 'heat', 'auto'] },
  { key: 'climate.localTemperatureCalibration', kind: CapabilityKind.Number, controllable: true, label: 'Local temperature calibration', unit: 'celsius' },
]

const device = {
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
  effectiveAccess: { deviceId: 'test-device', canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
  unmappedProperties: [],
  availabilityDescriptor: { deviceType: 'Climate', capabilities },
  canonicalState: {
    'climate.currentTemperature': { kind: CapabilityKind.Number, number: 19 },
    'climate.targetTemperature': { kind: CapabilityKind.Number, number: 23 },
    'climate.mode': { kind: CapabilityKind.Enum, text: 'heat' },
    'climate.localTemperatureCalibration': { kind: CapabilityKind.Number, number: 1.5 },
  },
} as unknown as TypedClimateDevice

beforeEach(() => {
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

afterEach(() => {
  vi.restoreAllMocks()
})

describe('ClimateDeviceControl inline edit in a browser that groups with "."', () => {
  it('refuses a typed "1.500" calibration instead of sending 1.5, and sends the comma reading', async () => {
    const user = setupUser()
    const qc = new QueryClient({ defaultOptions: { mutations: { retry: false } } })
    render(
      <QueryClientProvider client={qc}>
        <ClimateDeviceControl device={device} canControl />
      </QueryClientProvider>,
    )

    await user.click(screen.getByText(/\+1[.,]5 °C/))
    const input = screen.getByRole('textbox')
    const commit = screen.getByTestId('CheckIcon').closest('button')!
    await user.clear(input)
    await user.type(input, '1.500')

    expect(await screen.findByText(/"1\.500" is ambiguous/)).toBeInTheDocument()
    await waitFor(() => expect(commit).toBeDisabled())
    expect(apiClient.devices.sendCanonicalCommand).not.toHaveBeenCalled()

    await user.clear(input)
    await user.type(input, '1,5')
    await waitFor(() => expect(commit).toBeEnabled())
    await user.click(commit)
    await waitFor(() =>
      expect(apiClient.devices.sendCanonicalCommand).toHaveBeenCalledWith('test-device', {
        deviceType: 'Climate',
        values: [{ key: 'climate.localTemperatureCalibration', kind: CapabilityKind.Number, numberValue: 1.5 }],
      }),
    )
  })
})
