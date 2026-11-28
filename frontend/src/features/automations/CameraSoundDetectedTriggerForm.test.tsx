import { screen, waitFor, within } from '@testing-library/react'
import { findEnabled, setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { render } from '../../test/render'
import { CameraSoundDetectedTriggerForm } from './CameraSoundDetectedTriggerForm'
import { cameraSoundDetectedConfigSchema } from './cameraTriggerConfig'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'

function makeDevice(
  partial: Pick<TypedDeviceSummary, 'id' | 'friendlyName'> & Partial<TypedDeviceSummary>,
): TypedDeviceSummary {
  return {
    sourceId: `src-${partial.id}`,
    deviceType: null,
    roomId: null,
    roomName: null,
    availability: 'Online',
    capturedAtUtc: null,
    lastSeenAtUtc: null,
    freshness: 'Fresh',
    isControllable: false,
    capabilities: [],
    effectiveAccess: {
      deviceId: partial.id,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    unmappedProperties: [],
    ...partial,
  } as TypedDeviceSummary
}

const NURSERY = makeDevice({
  id: '44444444-4444-4444-8444-444444444444',
  friendlyName: 'Nursery Camera',
  deviceType: 'Camera',
})

const REMOTE = makeDevice({
  id: '66666666-6666-4666-8666-666666666666',
  friendlyName: 'Living Room Remote',
  deviceType: 'SceneController',
})

function lastConfig(onChange: ReturnType<typeof vi.fn>): Record<string, unknown> {
  const calls = onChange.mock.calls
  return JSON.parse(calls[calls.length - 1][0] as string)
}

async function selectCamera(user: ReturnType<typeof setupUser>, name: string) {
  await user.click(await findEnabled(() => screen.getByRole('combobox')))
  const listbox = await screen.findByRole('listbox')
  await user.click(await within(listbox).findByRole('option', { name }))
  await waitFor(() => expect(screen.queryByRole('listbox')).not.toBeInTheDocument())
}

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('CameraSoundDetectedTriggerForm', () => {
  it('lists exactly the Camera devices in the picker', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([NURSERY, REMOTE])
    const user = setupUser()

    render(<CameraSoundDetectedTriggerForm configurationJson="{}" onChange={vi.fn()} />)

    await user.click(await findEnabled(() => screen.getByRole('combobox')))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getAllByRole('option').map((o) => o.textContent)).toEqual(['Nursery Camera'])
  })

  it('writes only the camera when nothing else is filled in', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([NURSERY])
    const onChange = vi.fn()
    const user = setupUser()

    render(<CameraSoundDetectedTriggerForm configurationJson="{}" onChange={onChange} />)
    await selectCamera(user, 'Nursery Camera')

    await waitFor(() => expect(lastConfig(onChange)).toEqual({ deviceId: NURSERY.id }))
    expect(cameraSoundDetectedConfigSchema.safeParse(lastConfig(onChange)).success).toBe(true)
  })

  it('writes the sound list and the interval as the plugin reads them', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([NURSERY])
    const onChange = vi.fn()
    const user = setupUser()

    render(<CameraSoundDetectedTriggerForm configurationJson="{}" onChange={onChange} />)
    await selectCamera(user, 'Nursery Camera')
    await user.type(screen.getByLabelText('Sounds (optional)'), '  crying, scream ')
    await user.type(screen.getByLabelText('Minimum interval between fires (seconds)'), '60')

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({ deviceId: NURSERY.id, soundClass: 'crying, scream', cooldownSeconds: 60 })
    })
  })

  it('keeps an unusable interval on the wire so the save refuses it instead of dropping it', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([NURSERY])
    const onChange = vi.fn()
    const user = setupUser()

    render(<CameraSoundDetectedTriggerForm configurationJson="{}" onChange={onChange} />)
    await selectCamera(user, 'Nursery Camera')
    await user.type(screen.getByLabelText('Minimum interval between fires (seconds)'), '1.5')

    await waitFor(() => expect(lastConfig(onChange)).toEqual({ deviceId: NURSERY.id, cooldownSeconds: 1.5 }))
    expect(cameraSoundDetectedConfigSchema.safeParse(lastConfig(onChange)).success).toBe(false)
    expect(screen.getByText('Minimum interval must be a whole number of seconds, 0 or more.')).toBeInTheDocument()
  })

  it('hydrates a saved config, re-emits it unchanged and drops the host-reserved __triggerId', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([NURSERY])
    const onChange = vi.fn()

    render(
      <CameraSoundDetectedTriggerForm
        configurationJson={JSON.stringify({
          deviceId: NURSERY.id,
          soundClass: 'crying',
          cooldownSeconds: 120,
          __triggerId: 'stale-row-id',
        })}
        onChange={onChange}
      />,
    )

    await waitFor(() => expect(screen.getByLabelText('Sounds (optional)')).toHaveValue('crying'))
    expect(screen.getByLabelText('Minimum interval between fires (seconds)')).toHaveValue(120)
    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({ deviceId: NURSERY.id, soundClass: 'crying', cooldownSeconds: 120 })
    })
  })

  it('refuses a config with no camera', () => {
    expect(cameraSoundDetectedConfigSchema.safeParse({ deviceId: '', soundClass: 'crying' }).success).toBe(false)
  })
})
