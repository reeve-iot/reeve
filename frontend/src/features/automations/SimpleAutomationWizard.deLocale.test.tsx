import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { render } from '../../test/render'
import { stubBrowserLocale } from '../../test/browserLocale'
import { buildUser } from '../../test/fixtures'
import { useAuthStore } from '../auth/authStore'
import { CapabilityKind, CanonicalDeviceType } from '../../contracts/capabilityAvailability'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { SimpleAutomationWizard } from './SimpleAutomationWizard'

stubBrowserLocale('de-DE')

const LIGHT_ID = '11111111-1111-4111-8111-111111111111'

const DIMMER = {
  id: LIGHT_ID,
  sourceId: 'src-light',
  friendlyName: 'Kitchen Light',
  deviceType: 'Light',
  roomId: null,
  roomName: null,
  availability: 'Online',
  capturedAtUtc: null,
  lastSeenAtUtc: null,
  freshness: 'Fresh',
  isControllable: true,
  capabilities: [],
  effectiveAccess: { deviceId: LIGHT_ID, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
  unmappedProperties: [],
  availabilityDescriptor: {
    deviceType: CanonicalDeviceType.Light,
    capabilities: [
      { key: 'light.brightness', kind: CapabilityKind.Number, controllable: true, label: 'Brightness', min: 0, max: 1000 },
    ],
  },
} as TypedDeviceSummary

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

async function selectFromCombobox(user: ReturnType<typeof setupUser>, index: number, optionName: string) {
  await user.click(screen.getAllByRole('combobox')[index])
  const listbox = await screen.findByRole('listbox')
  await within(listbox).getByRole('option', { name: optionName }).click()
  await waitFor(() => expect(screen.queryByRole('listbox')).not.toBeInTheDocument())
}

describe('SimpleAutomationWizard number fields in a browser that groups with "."', () => {
  it('refuses a typed "1.500" in the trigger value and in the command value instead of reading 1.5', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([DIMMER])
    const create = vi.spyOn(apiClient.workflows, 'create')
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const user = setupUser()
    render(<SimpleAutomationWizard onCancel={vi.fn()} onSuccess={vi.fn()} />)

    await user.type(screen.getByRole('textbox', { name: /automation name/i }), 'Dimmed')
    await user.click(screen.getByRole('button', { name: /next/i }))
    await selectFromCombobox(user, 1, 'Kitchen Light')
    await selectFromCombobox(user, 2, 'Brightness')
    const toState = screen.getByRole('textbox', { name: 'To state' })

    await user.type(toState, '1.500')
    expect(await screen.findByText(/"1\.500" is ambiguous/)).toBeInTheDocument()
    await waitFor(() => expect(screen.getByRole('button', { name: /next/i })).toBeDisabled())
    await user.clear(toState)
    await user.type(toState, '1,5')
    await waitFor(() => expect(screen.getByRole('button', { name: /next/i })).toBeEnabled())
    await user.click(screen.getByRole('button', { name: /next/i }))

    await selectFromCombobox(user, 0, 'Kitchen Light')
    await selectFromCombobox(user, 1, 'Brightness')
    const command = screen.getByRole('textbox', { name: /command value/i })
    await user.type(command, '1.500')

    expect(await screen.findByText(/"1\.500" is ambiguous/)).toBeInTheDocument()
    await waitFor(() => expect(screen.getByRole('button', { name: /finish/i })).toBeDisabled())
    expect(create).not.toHaveBeenCalled()
  })
})
