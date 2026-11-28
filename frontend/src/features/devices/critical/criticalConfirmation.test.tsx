import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import {
  CanonicalDeviceType,
  CapabilityKind,
  canonicalToggle,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'
import { render } from '../../../test/render'
import { DeviceTile } from '../../home/DeviceTile'
import { DeviceControlPanel } from '../DeviceControlPanel'
import { criticalItemsOfCommand } from './criticalCommand'
import { requestCriticalConfirmation } from './criticalConfirmation'

const DEVICE_ID = '33333333-3333-4333-8333-333333333333'

function toggleCap(key: string, label: string, isCritical: boolean): CapabilityAvailability {
  return { key, kind: CapabilityKind.Toggle, controllable: true, label, isCritical }
}

function buildDevice(
  deviceType: string,
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedDeviceSummary {
  return {
    id: DEVICE_ID,
    deviceType,
    sourceId: 'src-1',
    friendlyName: 'Server rack',
    roomId: null,
    roomName: null,
    availability: 'Online',
    capturedAtUtc: new Date().toISOString(),
    lastSeenAtUtc: new Date().toISOString(),
    freshness: 'Fresh',
    isControllable: true,
    effectiveAccess: { deviceId: DEVICE_ID, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    unmappedProperties: [],
    availabilityDescriptor: { deviceType, capabilities },
    canonicalState,
  } as unknown as TypedDeviceSummary
}

const switchWithCriticalBacklight = (critical: boolean) =>
  buildDevice('Switch', [toggleCap('switch.backlight', 'Backlight', critical)], {
    'switch.backlight': { kind: CapabilityKind.Toggle, toggle: false },
  })

let sendCanonicalCommand: ReturnType<typeof vi.spyOn>
let notifications: Event[]
const collect = (event: Event) => notifications.push(event)

beforeEach(() => {
  sendCanonicalCommand = vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
  notifications = []
  window.addEventListener('reeve:notification', collect)
})

afterEach(() => {
  window.removeEventListener('reeve:notification', collect)
  vi.restoreAllMocks()
})

describe('critical confirmation in a device control', () => {
  it('sends a critical value only after the resident confirms that exact value', async () => {
    const user = setupUser()
    render(<DeviceControlPanel device={switchWithCriticalBacklight(true)} canControl />)

    await user.click(screen.getByTestId('device-toggle-switch-backlight').querySelector('input')!)

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText('Backlight: On')).toBeInTheDocument()
    expect(sendCanonicalCommand).not.toHaveBeenCalled()

    await user.click(within(dialog).getByRole('button', { name: 'Send' }))
    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledWith(DEVICE_ID, {
        deviceType: CanonicalDeviceType.Switch,
        values: [{ key: 'switch.backlight', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  it('declining sends nothing and reports no failure', async () => {
    const user = setupUser()
    render(<DeviceControlPanel device={switchWithCriticalBacklight(true)} canControl />)

    await user.click(screen.getByTestId('device-toggle-switch-backlight').querySelector('input')!)
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Cancel' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
    expect(sendCanonicalCommand).not.toHaveBeenCalled()
    expect(notifications).toEqual([])
  })

  it('sends a value that is not critical without asking', async () => {
    const user = setupUser()
    render(<DeviceControlPanel device={switchWithCriticalBacklight(false)} canControl />)

    await user.click(screen.getByTestId('device-toggle-switch-backlight').querySelector('input')!)

    await waitFor(() => expect(sendCanonicalCommand).toHaveBeenCalledTimes(1))
    expect(screen.queryByRole('dialog')).toBeNull()
  })

  it('a critical slider asks for the value it is released on, and a decline puts the thumb back', async () => {
    const user = setupUser()
    const siren = buildDevice('Siren', [
      toggleCap('siren.isOn', 'Alarm', false),
      { key: 'siren.volume', kind: CapabilityKind.Number, controllable: true, label: 'Volume', min: 0, max: 100, step: 1, isCritical: true },
    ], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'siren.volume': { kind: CapabilityKind.Number, number: 50 },
    })
    render(<DeviceControlPanel device={siren} canControl />)

    const slider = screen.getByTestId('volume-slider').querySelector('input') as HTMLInputElement
    slider.focus()
    await user.keyboard('{ArrowRight}')

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText(/^Volume: 51/)).toBeInTheDocument()
    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(slider).toHaveValue('50'))
    expect(sendCanonicalCommand).not.toHaveBeenCalled()
  })
})

describe('critical confirmation on a tile', () => {
  it('asks before the quick toggle switches a critical power capability', async () => {
    const user = setupUser()
    const light = buildDevice('Light', [toggleCap('light.isOn', 'Power', true)], {
      'light.isOn': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<DeviceTile device={light} onOpen={() => {}} />)

    await user.click(screen.getByRole('switch'))

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText('Power: On')).toBeInTheDocument()
    expect(within(dialog).getByText('Server rack')).toBeInTheDocument()
    expect(sendCanonicalCommand).not.toHaveBeenCalled()

    await user.click(within(dialog).getByRole('button', { name: 'Send' }))
    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledWith(DEVICE_ID, expect.objectContaining({
        values: [{ key: 'light.isOn', kind: CapabilityKind.Toggle, boolValue: true }],
      }))
    })
  })
})

describe('critical confirmation queue', () => {
  const scope = { deviceName: 'Server rack', capabilities: [toggleCap('outlet.isOn', 'Power', true)] }
  const itemsFor = (on: boolean) => criticalItemsOfCommand(DEVICE_ID, scope, [canonicalToggle('outlet.isOn', on)])

  it('answers two requests for the same value with one dialog', async () => {
    const user = setupUser()
    render(<div />)

    const first = requestCriticalConfirmation(itemsFor(false))
    const second = requestCriticalConfirmation(itemsFor(false))
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Send' }))

    await expect(first).resolves.toBe(true)
    await expect(second).resolves.toBe(true)
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
  })

  it('asks for a different value separately, after the first is answered', async () => {
    const user = setupUser()
    render(<div />)

    const off = requestCriticalConfirmation(itemsFor(false))
    const on = requestCriticalConfirmation(itemsFor(true))
    const firstDialog = await screen.findByRole('dialog')
    expect(within(firstDialog).getByText('Power: Off')).toBeInTheDocument()
    await user.click(within(firstDialog).getByRole('button', { name: 'Cancel' }))
    await expect(off).resolves.toBe(false)

    await waitFor(() => expect(screen.getByText('Power: On')).toBeInTheDocument())
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Send' }))
    await expect(on).resolves.toBe(true)
  })

  it('declines when no dialog host is mounted to ask', async () => {
    vi.spyOn(console, 'error').mockImplementation(() => {})

    await expect(requestCriticalConfirmation(itemsFor(true))).resolves.toBe(false)
  })
})
