import { screen, waitFor, within } from '@testing-library/react'
import { findEnabled, setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { render } from '../../test/render'
import { stubBrowserLocale } from '../../test/browserLocale'
import { DecimalGuardContext, useDecimalGuard } from '../../lib/decimalGuard'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { CameraObjectDetectedTriggerForm } from './CameraObjectDetectedTriggerForm'

stubBrowserLocale('de-DE')

const DRIVEWAY = {
  id: '44444444-4444-4444-8444-444444444444',
  friendlyName: 'Driveway Camera',
  deviceType: 'Camera',
  sourceId: 'src-driveway',
  roomId: null,
  roomName: null,
  availability: 'Online',
  capturedAtUtc: null,
  lastSeenAtUtc: null,
  freshness: 'Fresh',
  isControllable: false,
  capabilities: [],
  effectiveAccess: { deviceId: '44444444-4444-4444-8444-444444444444', canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
  unmappedProperties: [],
} as unknown as TypedDeviceSummary

function Host({ onChange }: { onChange: (json: string) => void }) {
  const guard = useDecimalGuard()
  return (
    <DecimalGuardContext value={guard.registry}>
      <CameraObjectDetectedTriggerForm configurationJson="{}" onChange={onChange} />
      <button type="button" disabled={guard.blocked}>
        Save
      </button>
    </DecimalGuardContext>
  )
}

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('CameraObjectDetectedTriggerForm confidence in a browser that groups with "."', () => {
  it('refuses a typed "1.500" instead of emitting 1.5, and emits the comma reading', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([DRIVEWAY])
    const onChange = vi.fn()
    const user = setupUser()
    render(<Host onChange={onChange} />)
    await user.click(await findEnabled(() => screen.getAllByRole('combobox')[0]))
    await within(await screen.findByRole('listbox')).getByRole('option', { name: 'Driveway Camera' }).click()
    const confidence = screen.getByLabelText('Minimum confidence (optional)')
    const lastConfig = () => JSON.parse(onChange.mock.calls.at(-1)![0] as string) as Record<string, unknown>

    await user.type(confidence, '1.500')

    expect(await screen.findByText(/"1\.500" is ambiguous/)).toBeInTheDocument()
    await waitFor(() => expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled())
    expect(lastConfig().minConfidence).not.toBe(1.5)

    await user.clear(confidence)
    await user.type(confidence, '0,5')
    await waitFor(() => expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled())
    expect(lastConfig().minConfidence).toBe(0.5)
  })
})
