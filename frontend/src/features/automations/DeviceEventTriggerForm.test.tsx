import { screen, waitFor, within } from '@testing-library/react'
import { findEnabled, setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { render } from '../../test/render'
import { DeviceEventTriggerForm } from './DeviceEventTriggerForm'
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

const REMOTE = makeDevice({
  id: '11111111-1111-4111-8111-111111111111',
  friendlyName: 'Living Room Remote',
  deviceType: 'SceneController',
})

const SECOND_REMOTE = makeDevice({
  id: '22222222-2222-4222-8222-222222222222',
  friendlyName: 'Bedroom Remote',
  deviceType: 'SceneController',
})

const LIGHT = makeDevice({
  id: '33333333-3333-4333-8333-333333333333',
  friendlyName: 'Hall Light',
  deviceType: 'Light',
})

function lastConfig(onChange: ReturnType<typeof vi.fn>): Record<string, unknown> {
  const calls = onChange.mock.calls
  return JSON.parse(calls[calls.length - 1][0] as string)
}

const combo = (index: number) => screen.getAllByRole('combobox')[index]
const DEVICE = 0
const EVENT_TYPE = 1
const BUTTON = 2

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

describe('DeviceEventTriggerForm', () => {
  it('lists only SceneController devices in the device picker (excludes stateful devices)', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([REMOTE, LIGHT, SECOND_REMOTE])
    const user = setupUser()

    render(<DeviceEventTriggerForm configurationJson="{}" onChange={vi.fn()} />)

    await user.click(await findEnabled(() => combo(DEVICE)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getByRole('option', { name: 'Living Room Remote' })).toBeInTheDocument()
    expect(within(listbox).getByRole('option', { name: 'Bedroom Remote' })).toBeInTheDocument()
    expect(within(listbox).queryByRole('option', { name: 'Hall Light' })).not.toBeInTheDocument()
  })

  it('offers EXACTLY the friendly event-type labels for the closed token set', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([REMOTE])
    const user = setupUser()

    render(<DeviceEventTriggerForm configurationJson="{}" onChange={vi.fn()} />)
    await selectOption(user, DEVICE, 'Living Room Remote')

    await user.click(await findEnabled(() => combo(EVENT_TYPE)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getAllByRole('option').map((o) => o.textContent)).toEqual([
      'Any event',
      'Single click',
      'Double click',
      'Triple click',
      'Hold',
      'Release',
      'Rotate',
      'Scene',
      'Raw',
    ])
  })

  it('does not offer a camera in the device picker, which is deliberately never widened', async () => {
    const CAMERA = makeDevice({
      id: '44444444-4444-4444-8444-444444444444',
      friendlyName: 'Driveway Camera',
      deviceType: 'Camera',
    })
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([REMOTE, CAMERA])
    const user = setupUser()

    render(<DeviceEventTriggerForm configurationJson="{}" onChange={vi.fn()} />)

    await user.click(await findEnabled(() => combo(DEVICE)))
    const listbox = await screen.findByRole('listbox')
    expect(within(listbox).getAllByRole('option').map((o) => o.textContent)).toEqual([
      'Living Room Remote',
    ])
  })

  it('writes { deviceId, eventType } using the CANONICAL token when an event type is chosen', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([REMOTE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<DeviceEventTriggerForm configurationJson="{}" onChange={onChange} />)
    await selectOption(user, DEVICE, 'Living Room Remote')
    await selectOption(user, EVENT_TYPE, 'Double click')

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: REMOTE.id,
        eventType: 'button.doubleClick',
      })
    })
    expect(lastConfig(onChange)).not.toHaveProperty('buttonIndex')
  })

  it('omits eventType entirely when "Any event" is selected (fire on any event from the device)', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([REMOTE])
    const onChange = vi.fn()
    const user = setupUser()

    render(
      <DeviceEventTriggerForm
        configurationJson={JSON.stringify({ deviceId: REMOTE.id, eventType: 'button.hold' })}
        onChange={onChange}
      />,
    )
    await selectOption(user, EVENT_TYPE, 'Any event')

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({ deviceId: REMOTE.id })
    })
    expect(lastConfig(onChange)).not.toHaveProperty('eventType')
  })

  it('writes a 0-based buttonIndex number (not a string) for a multi-button remote', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([REMOTE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<DeviceEventTriggerForm configurationJson="{}" onChange={onChange} />)
    await selectOption(user, DEVICE, 'Living Room Remote')
    await selectOption(user, EVENT_TYPE, 'Single click')

    const buttonInput = screen.getByLabelText('Button index (optional)')
    expect(buttonInput).toHaveAttribute('type', 'number')
    await user.type(buttonInput, '2')

    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: REMOTE.id,
        eventType: 'button.singleClick',
        buttonIndex: 2,
      })
    })
    expect(typeof lastConfig(onChange).buttonIndex).toBe('number')
  })

  it('clears the button index when the selected device changes', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([REMOTE, SECOND_REMOTE])
    const onChange = vi.fn()
    const user = setupUser()

    render(<DeviceEventTriggerForm configurationJson="{}" onChange={onChange} />)
    await selectOption(user, DEVICE, 'Living Room Remote')
    await user.type(screen.getByLabelText('Button index (optional)'), '2')
    await waitFor(() => expect(lastConfig(onChange).buttonIndex).toBe(2))

    await selectOption(user, DEVICE, 'Bedroom Remote')

    expect(screen.getByLabelText('Button index (optional)')).toHaveValue(null)
    await waitFor(() => expect(lastConfig(onChange)).toEqual({ deviceId: SECOND_REMOTE.id }))
  })

  it('offers declared channelLabels in the button select and saves their declared index', async () => {
    const labelledRemote = makeDevice({
      ...REMOTE,
      availabilityDescriptor: {
        deviceType: 'SceneController',
        capabilities: [{
          key: 'scenecontroller.channels', kind: 'Channel', controllable: false, isCritical: false, label: 'Buttons',
          channelLabels: [{ index: 8, label: 'Top button' }],
        }],
      },
    })
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([labelledRemote])
    const onChange = vi.fn()
    const user = setupUser()
    render(<DeviceEventTriggerForm configurationJson="{}" onChange={onChange} />)
    await selectOption(user, DEVICE, 'Living Room Remote')
    await selectOption(user, BUTTON, 'Top button')
    await waitFor(() => expect(lastConfig(onChange).buttonIndex).toBe(8))
  })

  it('hydrates an existing config (round-trips deviceId + eventType + buttonIndex back into the controls)', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([REMOTE])
    const onChange = vi.fn()

    render(
      <DeviceEventTriggerForm
        configurationJson={JSON.stringify({ deviceId: REMOTE.id, eventType: 'sceneController.scene', buttonIndex: 1 })}
        onChange={onChange}
      />,
    )

    await waitFor(() => {
      expect(screen.getByLabelText('Button index (optional)')).toHaveValue(1)
    })
    await waitFor(() => {
      expect(lastConfig(onChange)).toEqual({
        deviceId: REMOTE.id,
        eventType: 'sceneController.scene',
        buttonIndex: 1,
      })
    })
  })

  it('shows a hint when there are no scene-controller devices', async () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([LIGHT])

    render(<DeviceEventTriggerForm configurationJson="{}" onChange={vi.fn()} />)

    expect(await screen.findByText(/No scene-controller \/ button devices found/i)).toBeInTheDocument()
  })
})
