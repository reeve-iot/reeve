import { screen, waitFor, within } from '@testing-library/react'
import { findEnabled, setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { render } from '../../test/render'
import { CameraPlateRecognizedTriggerForm } from './CameraPlateRecognizedTriggerForm'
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

const GATE = makeDevice({
  id: '44444444-4444-4444-8444-444444444444',
  friendlyName: 'Gate Camera',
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
const MATCH_MODE = 1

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

describe('CameraPlateRecognizedTriggerForm', () => {
  it('lists exactly the Camera devices in the picker', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([GATE, REMOTE])
    const user = setupUser()

    render(<CameraPlateRecognizedTriggerForm configurationJson="{}" onChange={vi.fn()} />)

    await user.click(await findEnabled(() => combo(DEVICE)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getAllByRole('option').map((o) => o.textContent)).toEqual(['Gate Camera'])
  })

  it('offers exactly the three match modes', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([GATE])
    const user = setupUser()

    render(<CameraPlateRecognizedTriggerForm configurationJson="{}" onChange={vi.fn()} />)
    await selectOption(user, DEVICE, 'Gate Camera')

    await user.click(await findEnabled(() => combo(MATCH_MODE)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getAllByRole('option').map((o) => o.textContent)).toEqual([
      'One of the list',
      'Not in the list',
      'Any plate',
    ])
  })

  it('writes the plate list one plate per line, defaulting to "one of the list"', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([GATE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<CameraPlateRecognizedTriggerForm configurationJson="{}" onChange={onChange} />)
    await selectOption(user, DEVICE, 'Gate Camera')
    await user.type(screen.getByLabelText('Watched plates (one per line)'), 'AB 12345{Enter}CD-6789')

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: GATE.id,
        matchMode: 'inList',
        plates: 'AB 12345\nCD-6789',
      })
    })
  })

  it('trims each line and drops blank ones before emitting', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([GATE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<CameraPlateRecognizedTriggerForm configurationJson="{}" onChange={onChange} />)
    await selectOption(user, DEVICE, 'Gate Camera')
    await user.type(screen.getByLabelText('Watched plates (one per line)'), '  AB12345  {Enter}{Enter}CD6789 ')

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: GATE.id,
        matchMode: 'inList',
        plates: 'AB12345\nCD6789',
      })
    })
  })

  it('omits the list entirely in "Any plate" mode', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([GATE])
    const onChange = vi.fn()
    const user = setupUser()

    render(
      <CameraPlateRecognizedTriggerForm
        configurationJson={JSON.stringify({
          deviceId: GATE.id,
          matchMode: 'inList',
          plates: 'AB12345',
        })}
        onChange={onChange}
      />,
    )
    await selectOption(user, MATCH_MODE, 'Any plate')

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({ deviceId: GATE.id, matchMode: 'any' })
    })
  })

  it('refuses a line that is not a plate and does not emit it', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([GATE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<CameraPlateRecognizedTriggerForm configurationJson="{}" onChange={onChange} />)
    await selectOption(user, DEVICE, 'Gate Camera')
    await user.type(screen.getByLabelText('Watched plates (one per line)'), 'AB/12345')

    expect(
      await screen.findByText('"AB/12345" is not a plate: use letters, digits, spaces and hyphens only.'),
    ).toBeInTheDocument()
    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({ deviceId: GATE.id, matchMode: 'inList' })
    })
  })

  it('hydrates a saved config, drops __triggerId, and re-emits it unchanged', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([GATE])
    const onChange = vi.fn()

    render(
      <CameraPlateRecognizedTriggerForm
        configurationJson={JSON.stringify({
          deviceId: GATE.id,
          matchMode: 'notInList',
          plates: 'AB12345\nCD6789',
          __triggerId: 'stale-row-id',
        })}
        onChange={onChange}
      />,
    )

    await waitFor(() => {
      expect(screen.getByLabelText('Watched plates (one per line)')).toHaveValue('AB12345\nCD6789')
    })
    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: GATE.id,
        matchMode: 'notInList',
        plates: 'AB12345\nCD6789',
      })
    })
  })

  it('warns that a plate is not a key', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([GATE])

    render(<CameraPlateRecognizedTriggerForm configurationJson="{}" onChange={vi.fn()} />)

    expect(await screen.findByText(/treat a plate as a hint, not as a key/i)).toBeInTheDocument()
  })

  it('tells the operator the list holds plates and no names', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([GATE])

    render(<CameraPlateRecognizedTriggerForm configurationJson="{}" onChange={vi.fn()} />)

    expect(await screen.findByText(/and no names — this list holds plates and nothing else/i)).toBeInTheDocument()
  })
})
