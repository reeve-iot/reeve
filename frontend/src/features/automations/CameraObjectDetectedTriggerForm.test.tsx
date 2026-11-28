import { screen, waitFor, within } from '@testing-library/react'
import { findEnabled, setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import type { ReactElement } from 'react'
import { render as renderApp } from '../../test/render'
import { DecimalGuardHost } from '../../test/decimalGuardHost'
import { CameraObjectDetectedTriggerForm } from './CameraObjectDetectedTriggerForm'
import { cameraObjectDetectedConfigSchema } from './cameraTriggerConfig'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'

const render = (ui: ReactElement) => renderApp(<DecimalGuardHost>{ui}</DecimalGuardHost>)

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

const DRIVEWAY = makeDevice({
  id: '44444444-4444-4444-8444-444444444444',
  friendlyName: 'Driveway Camera',
  deviceType: 'Camera',
})

const PORCH = makeDevice({
  id: '55555555-5555-4555-8555-555555555555',
  friendlyName: 'Porch Camera',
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

const combo = (index: number) => screen.getAllByRole('combobox')[index]
const DEVICE = 0

async function selectOption(
  user: ReturnType<typeof setupUser>,
  index: number,
  name: RegExp | string,
) {
  await user.click(await findEnabled(() => combo(index)))
  const listbox = await screen.findByRole('listbox')
  await within(listbox).findByRole('option', { name })
  await within(listbox).getByRole('option', { name }).click()
  await waitFor(() => expect(screen.queryByRole('listbox')).not.toBeInTheDocument())
}

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('CameraObjectDetectedTriggerForm', () => {
  it('lists exactly the Camera devices in the picker', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([DRIVEWAY, REMOTE, PORCH])
    const user = setupUser()

    render(<CameraObjectDetectedTriggerForm configurationJson="{}" onChange={vi.fn()} />)

    await user.click(await findEnabled(() => combo(DEVICE)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getAllByRole('option').map((o) => o.textContent)).toEqual([
      'Driveway Camera',
      'Porch Camera',
    ])
  })

  it('writes only the camera when nothing else is filled in', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([DRIVEWAY])
    const onChange = vi.fn()
    const user = setupUser()

    render(<CameraObjectDetectedTriggerForm configurationJson="{}" onChange={onChange} />)
    await selectOption(user, DEVICE, 'Driveway Camera')

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({ deviceId: DRIVEWAY.id })
    })
  })

  it('writes the full filter set as the plugin reads it', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([DRIVEWAY])
    const onChange = vi.fn()
    const user = setupUser()

    render(<CameraObjectDetectedTriggerForm configurationJson="{}" onChange={onChange} />)
    await selectOption(user, DEVICE, 'Driveway Camera')
    await user.type(screen.getByLabelText('Object class (optional)'), 'person')
    await user.type(screen.getByLabelText('Zone (optional)'), 'driveway')
    await user.type(screen.getByLabelText('Minimum confidence (optional)'), '0.7')
    await user.type(screen.getByLabelText('Minimum interval between fires (seconds)'), '30')

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: DRIVEWAY.id,
        objectClass: 'person',
        zone: 'driveway',
        minConfidence: 0.7,
        cooldownSeconds: 30,
      })
    })
    expect(typeof lastConfig(onChange).minConfidence).toBe('number')
    expect(typeof lastConfig(onChange).cooldownSeconds).toBe('number')
  })

  it('shows the percentage mistake and still emits the value so the save can refuse it', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([DRIVEWAY])
    const onChange = vi.fn()
    const user = setupUser()

    render(<CameraObjectDetectedTriggerForm configurationJson="{}" onChange={onChange} />)
    await selectOption(user, DEVICE, 'Driveway Camera')
    await user.type(screen.getByLabelText('Minimum confidence (optional)'), '73')

    expect(
      await screen.findByText('Confidence must be between 0 and 1 — the detector reports 0.73, not 73.'),
    ).toBeInTheDocument()
    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({ deviceId: DRIVEWAY.id, minConfidence: 73 })
    })
    expect(cameraObjectDetectedConfigSchema.safeParse(lastConfig(onChange)).success).toBe(false)
  })

  it('keeps an unparsable interval on the wire too, as typed', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([DRIVEWAY])
    const onChange = vi.fn()
    const user = setupUser()

    render(<CameraObjectDetectedTriggerForm configurationJson="{}" onChange={onChange} />)
    await selectOption(user, DEVICE, 'Driveway Camera')
    await user.type(screen.getByLabelText('Minimum interval between fires (seconds)'), '1.5')

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({ deviceId: DRIVEWAY.id, cooldownSeconds: 1.5 })
    })
    expect(cameraObjectDetectedConfigSchema.safeParse(lastConfig(onChange)).success).toBe(false)
  })

  it('hydrates a saved config and re-emits it unchanged', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([DRIVEWAY])
    const onChange = vi.fn()

    render(
      <CameraObjectDetectedTriggerForm
        configurationJson={JSON.stringify({
          deviceId: DRIVEWAY.id,
          objectClass: 'car',
          zone: 'gate',
          minConfidence: 0.5,
          cooldownSeconds: 120,
        })}
        onChange={onChange}
      />,
    )

    await waitFor(() => {
      expect(screen.getByLabelText('Object class (optional)')).toHaveValue('car')
    })
    expect(screen.getByLabelText('Minimum interval between fires (seconds)')).toHaveValue(120)
    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: DRIVEWAY.id,
        objectClass: 'car',
        zone: 'gate',
        minConfidence: 0.5,
        cooldownSeconds: 120,
      })
    })
  })

  it('drops the host-reserved __triggerId key rather than round-tripping it', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([DRIVEWAY])
    const onChange = vi.fn()

    render(
      <CameraObjectDetectedTriggerForm
        configurationJson={JSON.stringify({ deviceId: DRIVEWAY.id, __triggerId: 'stale-row-id' })}
        onChange={onChange}
      />,
    )

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({ deviceId: DRIVEWAY.id })
    })
  })

  it('tells the operator what an absent zone and an absent confidence each do', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([DRIVEWAY])

    render(<CameraObjectDetectedTriggerForm configurationJson="{}" onChange={vi.fn()} />)

    expect(
      await screen.findByText(/never matches a zone filter, so a camera with no zones configured fires nothing/i),
    ).toBeInTheDocument()
    expect(
      screen.getByText(/without a confidence is not gated by the floor and still fires/i),
    ).toBeInTheDocument()
  })

  it('tells the operator the interval is per object class and zone, not per camera', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([DRIVEWAY])

    render(<CameraObjectDetectedTriggerForm configurationJson="{}" onChange={vi.fn()} />)

    expect(
      await screen.findByText(/same kind of object in the same zone on this camera is ignored/i),
    ).toBeInTheDocument()
  })

  it('says so when the household has no camera yet', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([REMOTE])

    render(<CameraObjectDetectedTriggerForm configurationJson="{}" onChange={vi.fn()} />)

    expect(await screen.findByText(/No cameras found/i)).toBeInTheDocument()
  })
})
