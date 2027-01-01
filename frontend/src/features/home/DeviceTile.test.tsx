import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query'
import { act, cleanup, screen, waitFor } from '@testing-library/react'
import { render } from '../../test/render'
import { setupUser } from '../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  type CanonicalCapabilityStateValue,
  type CapabilityAvailability,
} from '../../contracts/capabilityAvailability'
import { OFF_LABEL, ON_LABEL } from '../devices/basic/deviceStateWords'
import { formatCanonicalNumber, formatCanonicalToken } from '../devices/controls/capabilityRendering'
import { describeCoverPosition } from '../devices/controls/coverPresentation'
import { formatLinkQualityPercent } from '../devices/controls/sensorCapabilityTreatments'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { createGlobalMutationCache, queryClient as appQueryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'
import { useDeviceRealtimeSync, type AutomationNotification } from '../devices/useDeviceRealtimeSync'
import { DeviceTile } from './DeviceTile'
import {
  answerCriticalConfirmation,
  registerCriticalConfirmationHost,
  useCriticalConfirmationStore,
} from '../devices/critical/criticalConfirmation'


const DEVICE_ID = '11111111-1111-4111-8111-111111111111'
const OTHER_DEVICE_ID = '22222222-2222-4222-8222-222222222222'
const SOURCE_ID = '0x00124b0022aa55bb'

const ADAPTER_TIMEOUT_DETAIL =
  `The device adapter ('reeve.zigbee2mqtt') did not respond in time for device '${DEVICE_ID}'.`

function hoursAgo(hours: number): string {
  return new Date(Date.now() - hours * 60 * 60 * 1000).toISOString()
}

function buildDevice(overrides: Partial<Record<string, unknown>> = {}): TypedDeviceSummary {
  return {
    id: DEVICE_ID,
    deviceType: 'Light',
    sourceId: SOURCE_ID,
    friendlyName: 'Lampa w salonie',
    roomId: '99999999-8888-7777-6666-555555555555',
    roomName: 'Salon',
    availability: 'Online',
    capturedAtUtc: hoursAgo(0.05),
    lastSeenAtUtc: hoursAgo(0.05),
    freshness: 'Fresh',
    isControllable: true,
    effectiveAccess: {
      deviceId: DEVICE_ID,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    pluginTypeId: 'reeve.zigbee2mqtt',
    pluginDisplayName: 'Zigbee2MQTT',
    unmappedProperties: [
      {
        key: 'linkquality',
        displayName: 'Link quality',
        valueType: 'Number',
        currentValue: 42,
        allowedValues: null,
        minValue: null,
        maxValue: null,
        isReadOnly: true,
        unit: 'lqi',
        description: null,
      },
    ],
    availabilityDescriptor: null,
    canonicalState: null,
    ...overrides,
  } as unknown as TypedDeviceSummary
}

const BANNED_STRINGS = [
  DEVICE_ID,
  SOURCE_ID,
  'Stale',
  'stale',
  'Fresh',
  'fresh',
  'unknown',
  'reeve.zigbee2mqtt',
  'Zigbee2MQTT',
  'linkquality',
  'Link quality',
  'Salon',
  '99999999-8888-7777-6666-555555555555',
]

function attributeValues(root: HTMLElement): string[] {
  const values: string[] = []
  for (const element of [root, ...root.querySelectorAll('*')]) {
    for (const attribute of Array.from(element.attributes)) values.push(attribute.value)
  }
  return values
}

function renderedSurface(root: HTMLElement): string {
  return [root.textContent ?? '', ...attributeValues(root)].join('\n')
}

function descriptor(capabilities: CapabilityAvailability[]) {
  return { deviceType: 'Light', capabilities }
}

function toggleCap(key: string, label: string, controllable = true): CapabilityAvailability {
  return { key, kind: CapabilityKind.Toggle, controllable, label, isCritical: false }
}

function numberCap(
  key: string,
  label: string,
  unit: string,
  controllable = false,
  range: { min: number; max: number; step?: number | null } | null = { min: 0, max: 100, step: 1 },
): CapabilityAvailability {
  return {
    key,
    kind: CapabilityKind.Number,
    controllable,
    label,
    isCritical: false,
    unit,
    min: range?.min ?? null,
    max: range?.max ?? null,
    step: range?.step ?? null,
  }
}

function channelCap(
  key: string,
  label: string,
  channelLabels: { index: number; label: string }[],
): CapabilityAvailability {
  return {
    key,
    kind: CapabilityKind.Channel,
    controllable: true,
    label,
    isCritical: false,
    channels: channelLabels.map(({ index, label: channelLabel }) => ({
      number: index, sourceId: null, label: channelLabel, controllable: true,
    })),
  }
}

function toggleState(value: boolean): CanonicalCapabilityStateValue {
  return { kind: CapabilityKind.Toggle, toggle: value }
}

function numberState(value: number): CanonicalCapabilityStateValue {
  return { kind: CapabilityKind.Number, number: value }
}

function buildLight(isOn: boolean, brightness: number | null): TypedDeviceSummary {
  return buildDevice({
    availabilityDescriptor: descriptor([
      toggleCap('light.isOn', 'Power'),
      numberCap('light.brightness', 'Brightness', 'percent', true),
    ]),
    canonicalState: {
      'light.isOn': toggleState(isOn),
      'light.brightness': brightness === null ? null : numberState(brightness),
    },
  })
}

function createClient() {
  return new QueryClient({
    mutationCache: createGlobalMutationCache(),
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
}

function captureNotifications(): { events: AutomationNotification[]; stop: () => void } {
  const events: AutomationNotification[] = []
  const listener = (event: Event) => {
    events.push((event as CustomEvent<AutomationNotification>).detail)
  }
  window.addEventListener('reeve:notification', listener)
  return { events, stop: () => window.removeEventListener('reeve:notification', listener) }
}

function createDeferred<T>() {
  let resolve!: (value: T) => void
  let reject!: (error: unknown) => void
  const promise = new Promise<T>((res, rej) => {
    resolve = res
    reject = rej
  })
  return { promise, resolve, reject }
}

function HouseholdTile({
  queryFn,
  deviceId = DEVICE_ID,
}: {
  queryFn: () => Promise<TypedDeviceSummary[]>
  deviceId?: string
}) {
  const { data } = useQuery({ queryKey: queryKeys.typedDevices, queryFn })
  const device = data?.find((entry) => entry.id === deviceId)
  return device === undefined ? null : <DeviceTile device={device} onOpen={noop} />
}

function noop() {}

function renderTile(device: TypedDeviceSummary, onOpen = vi.fn()) {
  const result = render(
    <QueryClientProvider client={createClient()}>
      <DeviceTile device={device} onOpen={onOpen} />
    </QueryClientProvider>,
  )
  return { ...result, onOpen }
}

let sendCanonicalCommand: ReturnType<typeof vi.spyOn>
let getTypedDevice: ReturnType<typeof vi.spyOn>

beforeEach(() => {
  vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
    favoriteDeviceIds: [],
    customProperties: {},
  })
  sendCanonicalCommand = vi
    .spyOn(apiClient.devices, 'sendCanonicalCommand')
    .mockResolvedValue(undefined as never)
  getTypedDevice = vi
    .spyOn(apiClient.devices, 'getTypedDevice')
    .mockRejectedValue(new Error('getTypedDevice is not stubbed in this test') as never)
})

afterEach(() => {
  cleanup()
})

describe('switchable device', () => {
  it('renders the device-type icon, the friendly name, the human state and an inline quick action', async () => {
    const { container } = renderTile(buildLight(true, 14.5))

    expect(container.querySelector('[data-testid="LightbulbOutlinedIcon"]')).not.toBeNull()

    expect(screen.getByText('Lampa w salonie')).toBeInTheDocument()

    expect(formatCanonicalNumber(14.5, 'percent')).toBe('15\u00a0%')
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('On · 15 %')

    const quickAction = await screen.findByRole('switch')
    expect(quickAction).toBeEnabled()
    expect(quickAction).toBeChecked()
  })

  it('commits the primary control through the canonical command path when the quick action is used', async () => {
    const user = setupUser()
    renderTile(buildLight(true, 14.5))

    await user.click(await screen.findByRole('switch'))

    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledWith(DEVICE_ID, {
        deviceType: 'Light',
        values: [{ key: 'light.isOn', kind: CapabilityKind.Toggle, boolValue: false }],
      })
    })
  })

  it("binds the quick action to a single-gang switch's own gang, addressed by its canonical index", async () => {
    const user = setupUser()
    const device = buildDevice({
      deviceType: 'Switch',
      availabilityDescriptor: {
        deviceType: 'Switch',
        capabilities: [channelCap('switch.channels', 'State', [{ index: 1, label: 'State' }])],
      },
      canonicalState: { 'switch.channels[1].isOn': toggleState(false) },
    })
    renderTile(device)

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Off')

    await user.click(await screen.findByRole('switch'))

    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledWith(DEVICE_ID, {
        deviceType: 'Switch',
        values: [
          { key: 'switch.channels[1].isOn', kind: CapabilityKind.Toggle, boolValue: true },
        ],
      })
    })
  })

  it('keeps the commanded position without refetching the whole household', async () => {
    const user = setupUser()
    const device = buildLight(false, null)

    let householdFetches = 0
    const queryFn = vi.fn(() => {
      householdFetches += 1
      return Promise.resolve([device])
    })

    const confirmation = createDeferred<TypedDeviceSummary>()
    getTypedDevice.mockReturnValue(confirmation.promise as never)

    const client = createClient()
    render(
      <QueryClientProvider client={client}>
        <HouseholdTile queryFn={queryFn} />
      </QueryClientProvider>,
    )

    const quickAction = await screen.findByRole('switch')
    expect(quickAction).not.toBeChecked()

    await user.click(quickAction)

    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledTimes(1)
    })
    await waitFor(() => {
      expect(getTypedDevice).toHaveBeenCalledTimes(1)
    })
    expect(getTypedDevice.mock.calls[0]?.[0]).toBe(DEVICE_ID)

    await Promise.resolve()
    expect(householdFetches).toBe(1)
    expect(client.getQueryState(queryKeys.typedDevices)?.isInvalidated).toBe(true)

    expect(screen.getByRole('switch')).toBeChecked()
    await Promise.resolve()
    expect(screen.getByRole('switch')).toBeChecked()

    confirmation.resolve(buildLight(false, null))
    await waitFor(() => {
      expect(screen.getByRole('switch')).not.toBeChecked()
    })
    expect(householdFetches).toBe(1)
  })

  it("folds the commanded device's confirmation into the shared entry, leaving every other device alone", async () => {
    const user = setupUser()
    const device = buildLight(false, null)
    const other = buildDevice({ id: OTHER_DEVICE_ID, friendlyName: 'Lampa w kuchni' })

    const queryFn = vi.fn(() => Promise.resolve([device, other]))
    getTypedDevice.mockResolvedValue({
      ...buildLight(true, 40),
      state: { raw: 'vendor' },
      capabilities: [],
      recentCommands: [],
    } as never)

    const client = createClient()
    render(
      <QueryClientProvider client={client}>
        <HouseholdTile queryFn={queryFn} />
      </QueryClientProvider>,
    )

    await user.click(await screen.findByRole('switch'))

    await waitFor(() => {
      const cached = client.getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)
      expect(cached?.[0]?.canonicalState?.['light.isOn']).toEqual({
        kind: CapabilityKind.Toggle,
        toggle: true,
      })
    })

    const cached = client.getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)
    expect(cached?.[0]?.canonicalState?.['light.brightness']).toEqual({
      kind: CapabilityKind.Number,
      number: 40,
    })
    expect(cached?.[1]).toBe(other)
    expect(cached?.[0]).not.toHaveProperty('recentCommands')
    expect(cached?.[0]).not.toHaveProperty('capabilities')
    expect(cached?.[0]).not.toHaveProperty('state')
    expect(queryFn).toHaveBeenCalledTimes(1)
  })

  it('hands the device to the open handler when the tile is tapped', async () => {
    const user = setupUser()
    const device = buildLight(true, 14.5)
    const { onOpen } = renderTile(device)

    await user.click(screen.getByText('Lampa w salonie'))

    expect(onOpen).toHaveBeenCalledWith(device)
  })
})

describe('optimistic echo is SHARED, not per-tile', () => {
  function sharedToggle(client: QueryClient): boolean | null | undefined {
    const cached = client.getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)?.[0]
    const value = cached?.canonicalState?.['light.isOn']
    return value?.kind === CapabilityKind.Toggle ? value.toggle : undefined
  }

  it('publishes the committed value into the shared household list while the command is in flight', async () => {
    const user = setupUser()
    const client = createClient()
    const device = buildLight(false, null)
    client.setQueryData(queryKeys.typedDevices, [device])

    const command = createDeferred<void>()
    sendCanonicalCommand.mockReturnValue(command.promise as never)

    render(
      <QueryClientProvider client={client}>
        <DeviceTile device={device} onOpen={vi.fn()} />
      </QueryClientProvider>,
    )

    await user.click(await screen.findByRole('switch'))

    await waitFor(() => {
      expect(sharedToggle(client)).toBe(true)
    })
    expect(client.getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)?.[0]).not.toBe(device)
    expect(device.canonicalState?.['light.isOn']).toEqual({
      kind: CapabilityKind.Toggle,
      toggle: false,
    })

    command.resolve()
  })

  it('puts the shared household list back when the command fails', async () => {
    const user = setupUser()
    const client = createClient()
    const device = buildLight(false, null)
    client.setQueryData(queryKeys.typedDevices, [device])
    sendCanonicalCommand.mockRejectedValue(new Error('device refused the command') as never)

    render(
      <QueryClientProvider client={client}>
        <DeviceTile device={device} onOpen={vi.fn()} />
      </QueryClientProvider>,
    )

    await user.click(await screen.findByRole('switch'))

    await waitFor(() => {
      expect(sharedToggle(client)).toBe(false)
    })
    await waitFor(() => {
      expect(screen.getByRole('switch')).not.toBeChecked()
    })
  })

  it('reports a failed command through the global notification channel', async () => {
    const user = setupUser()
    const client = createClient()
    const device = buildLight(false, null)
    client.setQueryData(queryKeys.typedDevices, [device])
    sendCanonicalCommand.mockRejectedValue(new ApiError(ADAPTER_TIMEOUT_DETAIL, 504) as never)

    const notifications = captureNotifications()
    try {
      render(
        <QueryClientProvider client={client}>
          <DeviceTile device={device} onOpen={vi.fn()} />
        </QueryClientProvider>,
      )

      await user.click(await screen.findByRole('switch'))

      await waitFor(() => {
        expect(notifications.events).toHaveLength(1)
      })
      expect(notifications.events[0]?.level).toBe('error')

      expect(notifications.events[0]?.title).toBe('Command failed')
      expect(notifications.events[0]?.message).toBe(
        'The device is not responding. Try again in a moment.',
      )
      const payload = JSON.stringify(notifications.events[0])
      expect(payload).not.toContain(ADAPTER_TIMEOUT_DETAIL)
      for (const banned of BANNED_STRINGS) {
        expect(payload).not.toContain(banned)
      }

      await waitFor(() => {
        expect(sharedToggle(client)).toBe(false)
      })
      expect(screen.getByRole('switch')).not.toBeChecked()
    } finally {
      notifications.stop()
    }
  })

  it.each([
    ['the plugin did not carry out', 'device.command.failed', 'The command was not carried out. Check the device and try again.'],
    ['a proxy answered', undefined, 'The command could not be sent. Please try again.'],
  ])('rolls back and reports a 502 where %s', async (_case, errorCode, expected) => {
    const user = setupUser()
    const client = createClient()
    const device = buildLight(false, null)
    client.setQueryData(queryKeys.typedDevices, [device])
    sendCanonicalCommand.mockRejectedValue(new ApiError('The command was not carried out: outcome=NoSession', 502, errorCode) as never)

    const notifications = captureNotifications()
    try {
      render(
        <QueryClientProvider client={client}>
          <DeviceTile device={device} onOpen={vi.fn()} />
        </QueryClientProvider>,
      )

      await user.click(await screen.findByRole('switch'))

      await waitFor(() => {
        expect(notifications.events).toHaveLength(1)
      })
      expect(notifications.events[0]?.level).toBe('error')
      expect(notifications.events[0]?.message).toBe(expected)
      await waitFor(() => {
        expect(sharedToggle(client)).toBe(false)
      })
      expect(screen.getByRole('switch')).not.toBeChecked()
    } finally {
      notifications.stop()
    }
  })

  it('shows resident-facing copy for a failure with no HTTP status', async () => {
    const user = setupUser()
    const client = createClient()
    const device = buildLight(false, null)
    client.setQueryData(queryKeys.typedDevices, [device])
    const zodIssueList = `Invalid input: expected string, received undefined at commandLogId for device ${DEVICE_ID}`
    sendCanonicalCommand.mockRejectedValue(new ApiError(zodIssueList) as never)

    const notifications = captureNotifications()
    try {
      render(
        <QueryClientProvider client={client}>
          <DeviceTile device={device} onOpen={vi.fn()} />
        </QueryClientProvider>,
      )

      await user.click(await screen.findByRole('switch'))

      await waitFor(() => {
        expect(notifications.events).toHaveLength(1)
      })
      expect(notifications.events[0]?.level).toBe('error')
      expect(notifications.events[0]?.message).toBe(
        'The command could not be sent. Please try again.',
      )
      const payload = JSON.stringify(notifications.events[0])
      expect(payload).not.toContain(zodIssueList)
      for (const banned of BANNED_STRINGS) {
        expect(payload).not.toContain(banned)
      }
    } finally {
      notifications.stop()
    }
  })

  it('rolls back only the commanded device, keeping realtime pushes for other devices', async () => {
    const user = setupUser()
    const client = createClient()
    const device = buildLight(false, null)
    const other = buildDevice({
      id: OTHER_DEVICE_ID,
      friendlyName: 'Czujnik w przedpokoju',
      canonicalState: { 'sensor.motionDetected': toggleState(false) },
    })

    const command = createDeferred<void>()
    sendCanonicalCommand.mockReturnValue(command.promise as never)

    render(
      <QueryClientProvider client={client}>
        <HouseholdTile queryFn={vi.fn(() => Promise.resolve([device, other]))} />
      </QueryClientProvider>,
    )

    await user.click(await screen.findByRole('switch'))
    await waitFor(() => {
      expect(sharedToggle(client)).toBe(true)
    })

    client.setQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices, (current) =>
      current?.map((entry) =>
        entry.id === OTHER_DEVICE_ID
          ? { ...entry, canonicalState: { 'sensor.motionDetected': toggleState(true) } }
          : entry,
      ),
    )

    command.reject(new Error('device refused the command'))

    await waitFor(() => {
      expect(sharedToggle(client)).toBe(false)
    })

    const cached = client.getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)
    const neighbour = cached?.find((entry) => entry.id === OTHER_DEVICE_ID)
    expect(neighbour?.canonicalState?.['sensor.motionDetected']).toEqual({
      kind: CapabilityKind.Toggle,
      toggle: true,
    })
  })
})

describe('overlapping commands', () => {
  function createSettleableCommand() {
    let resolve!: () => void
    let reject!: (error: unknown) => void
    const promise = new Promise<void>((res, rej) => {
      resolve = res
      reject = rej
    })
    return { promise, resolve, reject }
  }

  function sharedToggle(client: QueryClient): boolean | null | undefined {
    const cached = client.getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)?.[0]
    const value = cached?.canonicalState?.['light.isOn']
    return value?.kind === CapabilityKind.Toggle ? value.toggle : undefined
  }

  function confirmationOf(isOn: boolean) {
    return { ...buildLight(isOn, null), state: {}, capabilities: [], recentCommands: [] }
  }

  it("does not fold a superseded command's confirmation on top of the newer echo", async () => {
    const user = setupUser()
    const device = buildLight(false, null)
    const first = createSettleableCommand()
    const second = createSettleableCommand()
    sendCanonicalCommand
      .mockReturnValueOnce(first.promise as never)
      .mockReturnValueOnce(second.promise as never)
    getTypedDevice.mockResolvedValue(confirmationOf(true) as never)

    const client = createClient()
    render(
      <QueryClientProvider client={client}>
        <HouseholdTile queryFn={vi.fn(() => Promise.resolve([device]))} />
      </QueryClientProvider>,
    )

    await user.click(await screen.findByRole('switch'))
    await waitFor(() => {
      expect(screen.getByRole('switch')).toBeChecked()
    })
    await user.click(screen.getByRole('switch'))
    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledTimes(2)
    })
    await waitFor(() => {
      expect(sharedToggle(client)).toBe(false)
    })

    first.resolve()
    await waitFor(() => {
      expect(client.getQueryState(queryKeys.typedDevices)?.isInvalidated).toBe(true)
    })

    expect(getTypedDevice).not.toHaveBeenCalled()
    expect(sharedToggle(client)).toBe(false)
    expect(screen.getByRole('switch')).not.toBeChecked()

    second.resolve()
    await waitFor(() => {
      expect(getTypedDevice).toHaveBeenCalledTimes(1)
    })
    expect(getTypedDevice.mock.calls[0]?.[0]).toBe(DEVICE_ID)
  })

  it('does not let a superseded command retire the local echo of a newer one', async () => {
    const user = setupUser()
    const client = createClient()
    const device = buildLight(false, null)
    client.setQueryData(queryKeys.typedDevices, [device])

    const commands = [createSettleableCommand(), createSettleableCommand(), createSettleableCommand()]
    sendCanonicalCommand
      .mockReturnValueOnce(commands[0]!.promise as never)
      .mockReturnValueOnce(commands[1]!.promise as never)
      .mockReturnValueOnce(commands[2]!.promise as never)

    render(
      <QueryClientProvider client={client}>
        <DeviceTile device={device} onOpen={vi.fn()} />
      </QueryClientProvider>,
    )

    await user.click(await screen.findByRole('switch'))
    await user.click(screen.getByRole('switch'))
    await user.click(screen.getByRole('switch'))
    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledTimes(3)
    })
    expect(screen.getByRole('switch')).toBeChecked()

    commands[0]!.resolve()
    await waitFor(() => {
      expect(client.getQueryState(queryKeys.typedDevices)?.isInvalidated).toBe(true)
    })

    expect(screen.getByRole('switch')).toBeChecked()

    commands[1]!.resolve()
    commands[2]!.resolve()
    await waitFor(() => {
      expect(screen.getByRole('switch')).not.toBeChecked()
    })
  })

  it("does not discard a newer command's shared echo when an earlier command fails", async () => {
    const user = setupUser()
    const client = createClient()
    const device = buildLight(false, null)

    const commands = [createSettleableCommand(), createSettleableCommand(), createSettleableCommand()]
    sendCanonicalCommand
      .mockReturnValueOnce(commands[0]!.promise as never)
      .mockReturnValueOnce(commands[1]!.promise as never)
      .mockReturnValueOnce(commands[2]!.promise as never)

    const notifications = captureNotifications()
    try {
      render(
        <QueryClientProvider client={client}>
          <HouseholdTile queryFn={vi.fn(() => Promise.resolve([device]))} />
        </QueryClientProvider>,
      )

      await user.click(await screen.findByRole('switch'))
      await user.click(screen.getByRole('switch'))
      await user.click(screen.getByRole('switch'))
      await waitFor(() => {
        expect(sendCanonicalCommand).toHaveBeenCalledTimes(3)
      })
      await waitFor(() => {
        expect(sharedToggle(client)).toBe(true)
      })

      commands[0]!.reject(new Error('device refused the command'))
      await waitFor(() => {
        expect(notifications.events).toHaveLength(1)
      })

      expect(sharedToggle(client)).toBe(true)
      expect(screen.getByRole('switch')).toBeChecked()
    } finally {
      notifications.stop()
      commands[1]!.resolve()
      commands[2]!.resolve()
    }
  })
})

describe('no unambiguous primary control', () => {
  it('renders one switch for a multi-gang device that drives every gang, and no slider', async () => {
    const device = buildDevice({
      deviceType: 'Switch',
      availabilityDescriptor: {
        deviceType: 'Switch',
        capabilities: [
          channelCap('switch.channels', 'State', [
            { index: 1, label: 'State' },
            { index: 2, label: 'State' },
          ]),
          toggleCap('switch.backlight', 'Backlight'),
        ],
      },
      canonicalState: {
        'switch.channels[1].isOn': toggleState(true),
        'switch.channels[2].isOn': toggleState(false),
        'switch.backlight': toggleState(true),
      },
    })
    renderTile(device)

    const toggle = screen.getByRole('switch', { name: /Turn off all channels/ })
    expect(toggle).toBeChecked()
    expect(screen.getAllByRole('switch')).toHaveLength(1)
    expect(screen.queryByRole('slider')).not.toBeInTheDocument()
    expect(screen.queryByText('Unavailable')).not.toBeInTheDocument()
    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('1 of 2 on')
    expect(state.textContent).not.toContain('—')
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
  })

  it('folds a plain multi-gang wall switch (no Number, no Enum) into a gang count rather than "—"', () => {
    const device = buildDevice({
      deviceType: 'Switch',
      availabilityDescriptor: {
        deviceType: 'Switch',
        capabilities: [
          channelCap('switch.channels', 'State', [
            { index: 1, label: 'State' },
            { index: 2, label: 'State' },
          ]),
        ],
      },
      canonicalState: {
        'switch.channels[1].isOn': toggleState(true),
        'switch.channels[2].isOn': toggleState(true),
      },
    })
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('2 of 2 on')
    expect(state.textContent).not.toContain('—')
    expect(screen.queryByText('Unavailable')).not.toBeInTheDocument()
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
    expect(screen.getByRole('switch', { name: /Turn off all channels/ })).toBeChecked()
  })

  it('switches every controllable gang of a multi-gang device together, and none of its settings', async () => {
    const user = setupUser()
    const device = buildDevice({
      deviceType: 'Switch',
      availabilityDescriptor: {
        deviceType: 'Switch',
        capabilities: [
          channelCap('switch.channels', 'State', [
            { index: 1, label: 'State' },
            { index: 2, label: 'State' },
          ]),
          toggleCap('switch.backlight', 'Backlight'),
        ],
      },
      canonicalState: {
        'switch.channels[1].isOn': toggleState(true),
        'switch.channels[2].isOn': toggleState(false),
        'switch.backlight': toggleState(true),
      },
    })
    renderTile(device)

    await user.click(screen.getByRole('switch', { name: /Turn off all channels/ }))

    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledWith(DEVICE_ID, {
        deviceType: 'Switch',
        values: [
          { key: 'switch.channels[1].isOn', kind: CapabilityKind.Toggle, boolValue: false },
          { key: 'switch.channels[2].isOn', kind: CapabilityKind.Toggle, boolValue: false },
        ],
      })
    })
  })

  const twoGangSwitch = (state: Record<string, ReturnType<typeof toggleState>>, overrides: Partial<TypedDeviceSummary> = {}) =>
    buildDevice({
      deviceType: 'Switch',
      availabilityDescriptor: {
        deviceType: 'Switch',
        capabilities: [
          channelCap('switch.channels', 'State', [
            { index: 1, label: 'State' },
            { index: 2, label: 'State' },
          ]),
        ],
      },
      canonicalState: state,
      ...overrides,
    })

  it('reads on while any gang is on and turns every gang off on a tap', async () => {
    const user = setupUser()
    renderTile(twoGangSwitch({ 'switch.channels[1].isOn': toggleState(false), 'switch.channels[2].isOn': toggleState(true) }))

    const toggle = screen.getByRole('switch', { name: /Turn off all channels/ })
    expect(toggle).toBeChecked()
    await user.click(toggle)

    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledWith(DEVICE_ID, {
        deviceType: 'Switch',
        values: [
          { key: 'switch.channels[1].isOn', kind: CapabilityKind.Toggle, boolValue: false },
          { key: 'switch.channels[2].isOn', kind: CapabilityKind.Toggle, boolValue: false },
        ],
      })
    })
  })

  it('disables the switch of a multi-gang device the user may not control', () => {
    const device = twoGangSwitch(
      { 'switch.channels[1].isOn': toggleState(true), 'switch.channels[2].isOn': toggleState(true) },
      { effectiveAccess: { deviceId: DEVICE_ID, canView: true, canControl: false, resolutionSource: 'RolePermissions', overrideMode: null } },
    )
    renderTile(device)

    expect(screen.getByRole('switch')).toBeDisabled()
  })

  it('reads only the gangs that reported, and commands them all', async () => {
    const user = setupUser()
    renderTile(twoGangSwitch({ 'switch.channels[1].isOn': toggleState(false) }))

    const toggle = screen.getByRole('switch', { name: /Turn on all channels/ })
    expect(toggle).not.toBeChecked()
    await user.click(toggle)

    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledWith(DEVICE_ID, {
        deviceType: 'Switch',
        values: [
          { key: 'switch.channels[1].isOn', kind: CapabilityKind.Toggle, boolValue: true },
          { key: 'switch.channels[2].isOn', kind: CapabilityKind.Toggle, boolValue: true },
        ],
      })
    })
  })

  it('offers no group switch when only one of the gangs can be controlled', () => {
    const device = twoGangSwitch({ 'switch.channels[1].isOn': toggleState(true), 'switch.channels[2].isOn': toggleState(true) })
    const channels = device.availabilityDescriptor?.capabilities[0]?.channels
    if (channels?.[1] !== undefined) channels[1].controllable = false
    renderTile(device)

    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
  })

  it('says Online for a reachable device whose declared gangs report nothing', () => {
    const device = buildDevice({
      deviceType: 'Switch',
      availabilityDescriptor: {
        deviceType: 'Switch',
        capabilities: [
          channelCap('switch.channels', 'State', [
            { index: 1, label: 'State' },
            { index: 2, label: 'State' },
          ]),
        ],
      },
      canonicalState: { 'switch.channels[1].isOn': null, 'switch.channels[2].isOn': null },
    })
    renderTile(device)

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Online')
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
  })

  it('counts only the gangs that actually REPORT — a null gang is unknown, never "off"', () => {
    const device = buildDevice({
      deviceType: 'Switch',
      availabilityDescriptor: {
        deviceType: 'Switch',
        capabilities: [
          channelCap('switch.channels', 'State', [
            { index: 1, label: 'State' },
            { index: 2, label: 'State' },
            { index: 3, label: 'State' },
          ]),
        ],
      },
      canonicalState: {
        'switch.channels[1].isOn': toggleState(true),
        'switch.channels[2].isOn': toggleState(false),
      },
    })
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('1 of 2 on')
    expect(state.textContent).not.toContain('z 3')
    expect(state.textContent).not.toContain('—')
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
    expect(screen.getByRole('switch', { name: /Turn off all channels/ })).toBeChecked()
  })

  it('renders no inline action for a device whose capabilities are all read-only', () => {
    const device = buildDevice({
      deviceType: 'Sensor',
      availabilityDescriptor: {
        deviceType: 'Sensor',
        capabilities: [
          readingCap('sensor.linkQuality', 'Link quality', 'lqi'),
          readingCap('sensor.temperature', 'Temperature'),
          numberCap('sensor.humidity', 'Humidity', 'percent_relative_humidity'),
        ],
      },
      canonicalState: {
        'sensor.linkQuality': numberState(142),
        'sensor.temperature': numberState(28.5),
        'sensor.humidity': numberState(41),
      },
    })
    renderTile(device)

    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
    expect(screen.queryByRole('slider')).not.toBeInTheDocument()
    expect(formatCanonicalNumber(28.5, 'celsius')).toBe('28.5\u00a0°C')
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('28.5 °C')
    expect(screen.getByTestId('basic-device-state')).not.toHaveTextContent('142')
  })

  it('renders no inline action for a smoke/CO detector whose only controllable toggle is testMode', () => {
    const device = buildDevice({
      deviceType: 'SmokeCoDetector',
      availabilityDescriptor: {
        deviceType: 'SmokeCoDetector',
        capabilities: [
          toggleCap('smokecodetector.smokeDetected', 'Smoke detected', false),
          toggleCap('smokecodetector.coDetected', 'Co detected', false),
          toggleCap('smokecodetector.testMode', 'Test mode', true),
          toggleCap('smokecodetector.batteryLow', 'Battery low', false),
          toggleCap('smokecodetector.endOfLife', 'End of life', false),
          toggleCap('smokecodetector.faultDetected', 'Fault detected', false),
          toggleCap('smokecodetector.muted', 'Muted', false),
          readingCap('smokecodetector.batteryLevel', 'Battery level', 'percent'),
        ],
      },
      canonicalState: {
        'smokecodetector.smokeDetected': toggleState(false),
        'smokecodetector.coDetected': toggleState(false),
        'smokecodetector.testMode': toggleState(false),
        'smokecodetector.batteryLow': toggleState(false),
        'smokecodetector.endOfLife': toggleState(false),
        'smokecodetector.faultDetected': toggleState(false),
        'smokecodetector.muted': toggleState(false),
        'smokecodetector.batteryLevel': numberState(84),
      },
    })
    renderTile(device)

    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
    expect(screen.queryByRole('slider')).not.toBeInTheDocument()
    expect(screen.queryByLabelText(`Turn on: ${device.friendlyName}`)).not.toBeInTheDocument()
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Clear')
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
  })

  it('renders no inline action for an ALARMING detector whose only controllable toggle is muted', () => {
    const device = buildDevice({
      deviceType: 'SmokeCoDetector',
      availabilityDescriptor: {
        deviceType: 'SmokeCoDetector',
        capabilities: [
          toggleCap('smokecodetector.smokeDetected', 'Smoke detected', false),
          toggleCap('smokecodetector.muted', 'Muted', true),
          readingCap('smokecodetector.batteryLevel', 'Battery level', 'percent'),
        ],
      },
      canonicalState: {
        'smokecodetector.smokeDetected': toggleState(true),
        'smokecodetector.muted': toggleState(false),
        'smokecodetector.batteryLevel': numberState(84),
      },
    })
    renderTile(device)

    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Smoke')
  })

  it('renders no inline action for a gas detector whose only controllable toggle is testMode', () => {
    const device = buildDevice({
      deviceType: 'GasDetector',
      availabilityDescriptor: {
        deviceType: 'GasDetector',
        capabilities: [
          toggleCap('gasdetector.gasDetected', 'Gas detected', false),
          toggleCap('gasdetector.testMode', 'Test mode', true),
          toggleCap('gasdetector.muted', 'Muted', true),
          readingCap('gasdetector.batteryLevel', 'Battery level', 'percent'),
        ],
      },
      canonicalState: {
        'gasdetector.gasDetected': toggleState(false),
        'gasdetector.testMode': toggleState(false),
        'gasdetector.muted': toggleState(false),
        'gasdetector.batteryLevel': numberState(84),
      },
    })
    renderTile(device)

    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
    expect(screen.queryByLabelText(`Turn on: ${device.friendlyName}`)).not.toBeInTheDocument()
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
  })

  it('renders no inline action when the POWER toggle is read-only and only awayMode is controllable', () => {
    const device = buildDevice({
      deviceType: 'WaterHeater',
      availabilityDescriptor: {
        deviceType: 'WaterHeater',
        capabilities: [
          toggleCap('waterheater.isOn', 'Is on', false),
          toggleCap('waterheater.awayMode', 'Away mode', true),
          readingCap('waterheater.currentTemperature', 'Current temperature', 'celsius'),
        ],
      },
      canonicalState: {
        'waterheater.isOn': toggleState(true),
        'waterheater.awayMode': toggleState(false),
        'waterheater.currentTemperature': numberState(48.5),
      },
    })
    renderTile(device)

    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('On')
  })

  it('renders no inline action for a media player whose only controllable toggle is isMuted', () => {
    const device = buildDevice({
      deviceType: 'MediaPlayer',
      availabilityDescriptor: {
        deviceType: 'MediaPlayer',
        capabilities: [toggleCap('mediaplayer.isMuted', 'Is muted', true)],
      },
      canonicalState: { 'mediaplayer.isMuted': toggleState(false) },
    })
    renderTile(device)

    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
    expect(screen.queryByLabelText(`Turn on: ${device.friendlyName}`)).not.toBeInTheDocument()
  })

  it.each([
    { name: 'a user who may control it', canControl: true, availability: 'Online', enabled: true },
    { name: 'a view-only user', canControl: false, availability: 'Online', enabled: false },
    { name: 'an offline player', canControl: true, availability: 'Offline', enabled: false },
  ])('gives a media player its power switch for $name', ({ canControl, availability, enabled }) => {
    renderTile(
      buildDevice({
        deviceType: 'MediaPlayer',
        availability,
        effectiveAccess: { deviceId: DEVICE_ID, canView: true, canControl, resolutionSource: 'RolePermissions', overrideMode: null },
        availabilityDescriptor: {
          deviceType: 'MediaPlayer',
          capabilities: [toggleCap('mediaplayer.isOn', 'Power', true)],
        },
        canonicalState: { 'mediaplayer.isOn': toggleState(true) },
      }),
    )

    const control = screen.getByRole('switch')
    if (enabled) expect(control).toBeEnabled()
    else expect(control).toBeDisabled()
  })

  it('still binds the quick action to a POWER toggle spelled isOpen (a valve)', async () => {
    const user = setupUser()
    const device = buildDevice({
      deviceType: 'Valve',
      availabilityDescriptor: {
        deviceType: 'Valve',
        capabilities: [
          toggleCap('valve.batteryLow', 'Battery low', false),
          toggleCap('valve.isOpen', 'Is open', true),
        ],
      },
      canonicalState: {
        'valve.batteryLow': toggleState(false),
        'valve.isOpen': toggleState(true),
      },
    })
    renderTile(device)

    const quickAction = await screen.findByRole('switch')
    expect(quickAction).toBeEnabled()
    expect(quickAction).toBeChecked()
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Open')

    await user.click(quickAction)
    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledWith(DEVICE_ID, {
        deviceType: 'Valve',
        values: [{ key: 'valve.isOpen', kind: CapabilityKind.Toggle, boolValue: false }],
      })
    })
  })
})

function readingCap(key: string, label: string, unit?: string): CapabilityAvailability {
  return {
    key,
    kind: CapabilityKind.Number,
    controllable: false,
    label,
    isCritical: false,
    unit: unit ?? null,
    min: null,
    max: null,
    step: null,
  } as CapabilityAvailability
}

function sensorTile(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
) {
  return buildDevice({
    deviceType: 'Sensor',
    availabilityDescriptor: { deviceType: 'Sensor', capabilities },
    canonicalState,
  })
}

describe('leading reading uses the shared treatment registry', () => {
  it('leads with the environment reading even when the descriptor declares link quality first', () => {
    renderTile(
      sensorTile(
        [
          readingCap('sensor.linkQuality', 'Link quality', 'lqi'),
          readingCap('sensor.temperature', 'Temperature'),
        ],
        {
          'sensor.linkQuality': numberState(142),
          'sensor.temperature': numberState(21.5),
        },
      ),
    )

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('21.5 °C')
    expect(state).not.toHaveTextContent('142')
  })

  it('leads with the security binary rather than the radio diagnostic for a motion sensor', () => {
    renderTile(
      sensorTile(
        [
          readingCap('sensor.linkQuality', 'Link quality', 'lqi'),
          toggleCap('sensor.motionDetected', 'Motion', false),
        ],
        {
          'sensor.linkQuality': numberState(142),
          'sensor.motionDetected': toggleState(true),
        },
      ),
    )

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Motion')
    expect(state).not.toHaveTextContent('142')
    expect(state).not.toHaveTextContent('56 %')
  })

  it('renders the security binary’s cleared wording from the registry', () => {
    renderTile(
      sensorTile([toggleCap('sensor.motionDetected', 'Motion', false)], {
        'sensor.motionDetected': toggleState(false),
      }),
    )

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Clear')
  })

  it('speaks neither the battery level nor the low-battery flag of a sensor that reports nothing else', () => {
    renderTile(
      sensorTile(
        [
          toggleCap('sensor.batteryLow', 'Battery low', false),
          readingCap('sensor.batteryLevel', 'Battery', 'percent'),
        ],
        {
          'sensor.batteryLow': toggleState(false),
          'sensor.batteryLevel': numberState(93),
        },
      ),
    )

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Online')
    expect(state).not.toHaveTextContent('93')
    expect(state).not.toHaveTextContent('OK')
  })
})

function enumCap(key: string, label: string, allowedTokens: string[]): CapabilityAvailability {
  return {
    key,
    kind: CapabilityKind.Enum,
    controllable: false,
    label,
    isCritical: false,
    allowedTokens,
  } as CapabilityAvailability
}

function enumState(text: string): CanonicalCapabilityStateValue {
  return { kind: CapabilityKind.Enum, text }
}

describe('state line ranks meaning over kind', () => {
  it('renders a lock’s lockState token, never its battery percentage', () => {
    const device = buildDevice({
      deviceType: 'Lock',
      availabilityDescriptor: {
        deviceType: 'Lock',
        capabilities: [
          readingCap('lock.batteryLevel', 'Battery level', 'percent'),
          enumCap('lock.lockState', 'Lock state', ['locked', 'unlocked', 'jammed']),
        ],
      },
      canonicalState: {
        'lock.batteryLevel': numberState(84),
        'lock.lockState': enumState('locked'),
      },
    })
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(formatCanonicalToken('locked')).toBe('Locked')
    expect(state).toHaveTextContent('Locked')
    expect(state).not.toHaveTextContent('84')
    expect(state).not.toHaveTextContent('—')
  })

  it('renders a jammed lock’s token rather than falling back to the neutral marker', () => {
    const device = buildDevice({
      deviceType: 'Lock',
      availabilityDescriptor: {
        deviceType: 'Lock',
        capabilities: [enumCap('lock.lockState', 'Lock state', ['locked', 'unlocked', 'jammed'])],
      },
      canonicalState: { 'lock.lockState': enumState('jammed') },
    })
    renderTile(device)

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Jammed')
  })

  it('renders an alarming smoke/CO detector’s state, never its ppm or battery reading', () => {
    const device = buildDevice({
      deviceType: 'SmokeCoDetector',
      availabilityDescriptor: {
        deviceType: 'SmokeCoDetector',
        capabilities: [
          readingCap('smokecodetector.batteryLevel', 'Battery level', 'percent'),
          readingCap('smokecodetector.coPpm', 'Co ppm', 'ppm'),
          toggleCap('smokecodetector.smokeDetected', 'Smoke detected', false),
          enumCap('smokecodetector.alarmState', 'Alarm state', ['normal', 'warning', 'critical']),
        ],
      },
      canonicalState: {
        'smokecodetector.batteryLevel': numberState(84),
        'smokecodetector.coPpm': numberState(0),
        'smokecodetector.smokeDetected': toggleState(true),
        'smokecodetector.alarmState': enumState('critical'),
      },
    })
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Smoke')
    expect(state).toHaveTextContent('Critical')
    expect(state).not.toHaveTextContent('ppm')
    expect(state).not.toHaveTextContent('84')
  })

  it('renders a quiet detector’s cleared wording rather than its battery percentage', () => {
    const device = buildDevice({
      deviceType: 'SmokeCoDetector',
      availabilityDescriptor: {
        deviceType: 'SmokeCoDetector',
        capabilities: [
          readingCap('smokecodetector.batteryLevel', 'Battery level', 'percent'),
          toggleCap('smokecodetector.smokeDetected', 'Smoke detected', false),
        ],
      },
      canonicalState: {
        'smokecodetector.batteryLevel': numberState(84),
        'smokecodetector.smokeDetected': toggleState(false),
      },
    })
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Clear')
    expect(state).not.toHaveTextContent('84')
  })

  it('renders a contact sensor’s open/closed state, never its battery or link quality', () => {
    const device = buildDevice({
      deviceType: 'Sensor',
      availabilityDescriptor: {
        deviceType: 'Sensor',
        capabilities: [
          readingCap('sensor.batteryLevel', 'Battery level', 'percent'),
          readingCap('sensor.linkQuality', 'Link quality', 'lqi'),
          toggleCap('sensor.contactOpen', 'Contact', false),
        ],
      },
      canonicalState: {
        'sensor.batteryLevel': numberState(84),
        'sensor.linkQuality': numberState(142),
        'sensor.contactOpen': toggleState(true),
      },
    })
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Open')
    expect(state).not.toHaveTextContent('84')
    expect(state).not.toHaveTextContent('56 %')
  })

  it('does not lead with a housekeeping reading even when the device reports nothing else', () => {
    const device = buildDevice({
      deviceType: 'Sensor',
      availabilityDescriptor: {
        deviceType: 'Sensor',
        capabilities: [readingCap('sensor.batteryLevel', 'Battery level', 'percent')],
      },
      canonicalState: { 'sensor.batteryLevel': numberState(84) },
    })
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Online')
    expect(state.textContent).not.toContain('84')
  })

  it('renders a cleaning vacuum’s activity, never its battery percentage', () => {
    renderTile(vacuumTile('cleaning'))

    const state = screen.getByTestId('basic-device-state')
    expect(formatCanonicalToken('cleaning')).toBe('Cleaning')
    expect(state).toHaveTextContent('Cleaning')
    expect(state).not.toHaveTextContent('84')
    expect(state).not.toHaveTextContent('Start')
    expect(state).not.toHaveTextContent('turbo')
    expect(state.textContent).not.toContain('—')
  })

  it('renders the same vacuum’s docked activity rather than its battery percentage', () => {
    renderTile(vacuumTile('returning'))

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Returning')
    expect(state).not.toHaveTextContent('84')
  })
})

function vacuumTile(activity: string): TypedDeviceSummary {
  return buildDevice({
    deviceType: 'Vacuum',
    availabilityDescriptor: {
      deviceType: 'Vacuum',
      capabilities: [
        enumCap('vacuum.activity', 'Activity', [
          'cleaning',
          'docked',
          'idle',
          'paused',
          'returning',
          'error',
        ]),
        enumCap('vacuum.command', 'Command', [
          'start',
          'pause',
          'stop',
          'return_to_base',
          'locate',
        ]),
        {
          key: 'vacuum.fanSpeed',
          kind: CapabilityKind.OpenEnum,
          controllable: false,
          label: 'Fan speed',
          isCritical: false,
          allowedTokens: null,
        } as CapabilityAvailability,
        readingCap('vacuum.batteryLevel', 'Battery level', 'percent'),
      ],
    },
    canonicalState: {
      'vacuum.activity': enumState(activity),
      'vacuum.command': enumState('start'),
      'vacuum.fanSpeed': {
        kind: CapabilityKind.OpenEnum,
        text: 'turbo',
      } as CanonicalCapabilityStateValue,
      'vacuum.batteryLevel': numberState(84),
    },
  })
}

function reachableTile(
  deviceType: string,
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedDeviceSummary {
  return buildDevice({
    deviceType,
    availabilityDescriptor: { deviceType, capabilities },
    canonicalState,
  })
}

describe('a cover speaks its openness, in the drawer\'s words', () => {
  it('renders the position of a blind whose only capability is cover.position', () => {
    const device = reachableTile(
      'Cover',
      [numberCap('cover.position', 'Position', 'percent', true)],
      { 'cover.position': numberState(30) },
    )
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('30 % open')
    expect(state).not.toHaveTextContent('—')
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
  })

  it('uses exactly the wording the cover control renders', () => {
    expect(describeCoverPosition({ position: 30, positionUnit: '%', deviceClass: null })).toBe('30\u00a0% open')
    expect(describeCoverPosition({ position: 0, positionUnit: '%', deviceClass: 'garage' })).toBe('Closed')
    expect(describeCoverPosition({ position: 55, positionUnit: '%', deviceClass: 'gate' })).toBe('Open')
    expect(describeCoverPosition({ position: null, positionUnit: '%', deviceClass: null })).toBeNull()
  })

  it('says Closed rather than "0% open" for a garage door', () => {
    const device = reachableTile(
      'Cover',
      [
        numberCap('cover.position', 'Position', 'percent', true),
        enumCap('cover.deviceClass', 'Device class', ['garage', 'gate', 'blind']),
      ],
      { 'cover.position': numberState(0), 'cover.deviceClass': enumState('garage') },
    )
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Closed')
    expect(state).not.toHaveTextContent('0 % open')
  })

  it('speaks openness, not the last command, for a cover that stands still', () => {
    const device = reachableTile(
      'Cover',
      [
        enumCap('cover.state', 'State', ['open', 'close', 'stop', 'opening', 'closing']),
        numberCap('cover.position', 'Position', 'percent', true),
        toggleCap('cover.moving', 'Moving', false),
      ],
      { 'cover.state': enumState('stop'), 'cover.position': numberState(30), 'cover.moving': toggleState(false) },
    )
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('30 % open')
    expect(state).not.toHaveTextContent(/stop/i)
  })

  it('says a cover is closing only while it moves, beside how open it is', () => {
    const capabilities = [
      enumCap('cover.state', 'State', ['open', 'close', 'stop', 'opening', 'closing']),
      numberCap('cover.position', 'Position', 'percent', true),
      toggleCap('cover.moving', 'Moving', false),
    ]
    const moving = renderTile(
      reachableTile('Cover', capabilities, {
        'cover.state': enumState('close'),
        'cover.position': numberState(60),
        'cover.moving': toggleState(true),
      }),
    )
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Closing · 60 % open')
    moving.unmount()

    renderTile(
      reachableTile('Cover', capabilities, {
        'cover.state': enumState('close'),
        'cover.position': numberState(0),
        'cover.moving': toggleState(false),
      }),
    )
    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('0 % open')
    expect(state).not.toHaveTextContent(/clos/i)
  })

  it('says Opening from the transitional state token when no moving toggle is declared', () => {
    renderTile(
      reachableTile(
        'Cover',
        [
          enumCap('cover.state', 'State', ['open', 'close', 'stop', 'opening', 'closing']),
          numberCap('cover.position', 'Position', 'percent', true),
        ],
        { 'cover.state': enumState('opening'), 'cover.position': numberState(40) },
      ),
    )

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Opening · 40 % open')
  })

  it('never describes a dimmer as open', () => {
    renderTile(buildLight(true, 65))

    const state = screen.getByTestId('basic-device-state')
    expect(state).not.toHaveTextContent('open')
    expect(state).toHaveTextContent('On')
  })

  it('says Online for a cover whose position has not reported', () => {
    const device = reachableTile(
      'Cover',
      [numberCap('cover.position', 'Position', 'percent', true)],
      { 'cover.position': null },
    )
    renderTile(device)

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Online')
  })
})

describe('a cover with no position value still says its state', () => {
  const stateCap = enumCap('cover.state', 'State', ['open', 'close', 'stop', 'opening', 'closing'])
  const positionCap = numberCap('cover.position', 'Position', 'percent', true)
  const tiltCap = numberCap('cover.tiltPercent', 'Tilt', 'percent', true)
  const movingCap = toggleCap('cover.moving', 'Moving', false)

  it.each([
    ['open/close only', [stateCap], { 'cover.state': enumState('open') }, 'Open'],
    ['open/close only, closed', [stateCap], { 'cover.state': enumState('close') }, 'Closed'],
    ['a declared position with no value', [stateCap, positionCap], { 'cover.state': enumState('close'), 'cover.position': null }, 'Closed'],
    ['tilt only', [stateCap, tiltCap], { 'cover.state': enumState('open'), 'cover.tiltPercent': numberState(45) }, 'Open'],
    ['no moving flag, travelling', [stateCap], { 'cover.state': enumState('closing') }, 'Closing'],
    ['the moving flag on', [stateCap, movingCap], { 'cover.state': enumState('open'), 'cover.moving': toggleState(true) }, 'Opening'],
  ])('%s', (_case, capabilities, canonicalState, expected) => {
    renderTile(reachableTile('Cover', capabilities, canonicalState))

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent(new RegExp(`^${expected}$`))
  })

  it('says nothing of openness after a stop when no position is reported', () => {
    renderTile(reachableTile('Cover', [stateCap, movingCap], { 'cover.state': enumState('stop'), 'cover.moving': toggleState(false) }))

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Online')
    expect(state).not.toHaveTextContent(/stop|open|closed/i)
  })

  it.each([
    ['a stop echo', { 'cover.state': enumState('stop') }],
    ['no state', { 'cover.state': null }],
  ])('says Moving while the toggle is on with %s', (_case, state) => {
    renderTile(
      reachableTile('Cover', [stateCap, positionCap, movingCap], {
        ...state,
        'cover.position': numberState(30),
        'cover.moving': toggleState(true),
      }),
    )

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Moving · 30 % open')
  })
})

describe('only a STATE enum may lead the state line', () => {
  it('says Online for a wall switch whose gangs are silent but whose child lock reported', () => {
    const device = reachableTile(
      'Switch',
      [
        channelCap('switch.channels', 'State', [
          { index: 1, label: 'State' },
          { index: 2, label: 'State' },
        ]),
        enumCap('switch.childLock', 'Child lock', ['locked', 'unlocked']),
      ],
      {
        'switch.channels[1].isOn': null,
        'switch.channels[2].isOn': null,
        'switch.childLock': enumState('locked'),
      },
    )
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Online')
    expect(state).not.toHaveTextContent('Locked')
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
    expect(screen.queryByText('Unavailable')).not.toBeInTheDocument()
  })

  it('says Online for a switch whose only reported enum is its power-on behaviour', () => {
    const device = reachableTile(
      'Switch',
      [enumCap('switch.powerOnBehavior', 'Power on behavior', ['stay_off', 'turn_on', 'previous'])],
      { 'switch.powerOnBehavior': enumState('stay_off') },
    )
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Online')
    expect(formatCanonicalToken('stay_off')).toBe('Stay off')
    expect(state).not.toHaveTextContent('Stay off')
  })

  it('says Online for a detector whose only reported enum is its sensitivity setting', () => {
    const device = reachableTile(
      'SmokeCoDetector',
      [enumCap('smokecodetector.sensitivity', 'Sensitivity', ['low', 'standard', 'high'])],
      { 'smokecodetector.sensitivity': enumState('low') },
    )
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Online')
    expect(state).not.toHaveTextContent('Low')
  })

  it('still renders a fan’s mode and never its direction — a stateful enum is allowlisted, a setting is not', () => {
    const device = reachableTile(
      'Fan',
      [
        enumCap('fan.direction', 'Direction', ['forward', 'reverse']),
        enumCap('fan.fanMode', 'Fan mode', ['stopped', 'low', 'medium', 'high', 'auto']),
      ],
      {
        'fan.direction': enumState('forward'),
        'fan.fanMode': enumState('high'),
      },
    )
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('High')
    expect(state).not.toHaveTextContent('Forward')
  })

  it('leads a climate tile with what the TRV is DOING, not the setpoint mode declared before it', () => {
    const device = reachableTile(
      'Climate',
      [
        enumCap('climate.mode', 'Mode', ['system_off', 'heat', 'cool', 'auto']),
        enumCap('climate.runningState', 'Running state', ['idle', 'heat', 'cool']),
      ],
      {
        'climate.mode': enumState('heat'),
        'climate.runningState': enumState('idle'),
      },
    )
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Idle')
    expect(state).not.toHaveTextContent('Heat')
  })

  it('falls back to the setpoint mode for a thermostat that reports no running state', () => {
    const device = reachableTile(
      'Climate',
      [enumCap('climate.mode', 'Mode', ['system_off', 'heat', 'cool', 'auto'])],
      { 'climate.mode': enumState('heat') },
    )
    renderTile(device)

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Heat')
    expect(state.textContent).not.toContain('—')
  })
})

describe('unavailable device', () => {
  it('renders the neutral label, dims the tile and DISABLES the quick action when there is no canonical state', async () => {
    const device = buildDevice({
      availabilityDescriptor: descriptor([toggleCap('light.isOn', 'Power')]),
      canonicalState: null,
    })
    renderTile(device)

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Unavailable')
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'true')

    const quickAction = await screen.findByRole('switch')
    expect(quickAction).toBeDisabled()

    for (const banned of BANNED_STRINGS) {
      expect(screen.queryByText(banned)).not.toBeInTheDocument()
    }
  })

  it('renders the neutral label when the availability descriptor is inert', () => {
    const device = buildDevice({
      availabilityDescriptor: null,
      canonicalState: { 'light.isOn': toggleState(true) },
    })
    renderTile(device)

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Unavailable')
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'true')
    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
  })

  it('draws no switch for an offline device that has a definition and no values', () => {
    renderTile(
      buildDevice({
        availability: 'Offline',
        availabilityDescriptor: descriptor([toggleCap('light.isOn', 'Power')]),
        canonicalState: null,
      }),
    )

    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Unavailable')
  })

  it('renders the neutral label for a device the source reports offline', () => {
    const device = buildDevice({
      availability: 'Offline',
      availabilityDescriptor: descriptor([toggleCap('light.isOn', 'Power')]),
      canonicalState: { 'light.isOn': toggleState(true) },
    })
    renderTile(device)

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Unavailable')
    expect(screen.getByRole('switch')).toBeDisabled()
    expect(screen.queryByText('On')).not.toBeInTheDocument()
  })

  it('renders the neutral label for an ORPHANED device and refuses to command it', async () => {
    const user = setupUser({ pointerEventsCheck: 0 })
    const device = buildDevice({
      deviceType: 'Light',
      availability: 'Orphaned',
      freshness: 'fresh',
      availabilityDescriptor: {
        deviceType: 'Light',
        capabilities: [toggleCap('light.isOn', 'Power')],
      },
      canonicalState: { 'light.isOn': toggleState(true) },
    })
    renderTile(device)

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Unavailable')
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'true')
    expect(screen.queryByText('On')).not.toBeInTheDocument()

    const quickAction = await screen.findByRole('switch')
    expect(quickAction).toBeDisabled()

    await user.click(quickAction)
    expect(sendCanonicalCommand).not.toHaveBeenCalled()
  })

  it('renders the neutral label when the source binding is gone (Orphaned)', () => {
    const device = buildDevice({
      availability: 'Orphaned',
      freshness: 'fresh',
      availabilityDescriptor: descriptor([toggleCap('light.isOn', 'Power')]),
      canonicalState: { 'light.isOn': toggleState(true) },
    })
    renderTile(device)

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Unavailable')
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'true')
    expect(screen.getByRole('switch')).toBeDisabled()
  })

  it('keeps a device with Unknown availability and a state live, as on the phone', () => {
    const device = buildDevice({
      availability: 'Unknown',
      availabilityDescriptor: descriptor([toggleCap('light.isOn', 'Power')]),
      canonicalState: { 'light.isOn': toggleState(true) },
    })
    renderTile(device)

    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
    expect(screen.getByRole('switch')).toBeEnabled()
  })

  it('keeps an ONLINE sensor live however long it has been silent', () => {
    const device = buildDevice({
      deviceType: 'Sensor',
      availability: 'Online',
      freshness: 'stale',
      capturedAtUtc: hoursAgo(72),
      lastSeenAtUtc: hoursAgo(72),
      availabilityDescriptor: { deviceType: 'Sensor', capabilities: [readingCap('sensor.temperature', 'Temperature')] },
      canonicalState: { 'sensor.temperature': numberState(28.5) },
    })
    renderTile(device)

    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
    expect(screen.getByTestId('basic-device-tile').textContent ?? '').not.toContain('stale')
  })

  it('keeps an ONLINE light live and controllable however long it has reported nothing', () => {
    const device = buildDevice({
      deviceType: 'Light',
      availability: 'Online',
      freshness: 'fresh',
      capturedAtUtc: hoursAgo(72),
      lastSeenAtUtc: hoursAgo(72),
      availabilityDescriptor: descriptor([toggleCap('light.isOn', 'Power')]),
      canonicalState: { 'light.isOn': toggleState(true) },
    })
    renderTile(device)

    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('On')
    expect(screen.getByRole('switch')).toBeEnabled()
  })

  it('does not read a missing timestamp as an outage', () => {
    const device = buildDevice({
      availability: 'Online',
      freshness: 'unknown',
      capturedAtUtc: null,
      lastSeenAtUtc: null,
      availabilityDescriptor: descriptor([toggleCap('light.isOn', 'Power')]),
      canonicalState: { 'light.isOn': toggleState(true) },
    })
    renderTile(device)

    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
    expect(screen.getByRole('switch')).toBeEnabled()
  })

  it("keeps a quiet-but-recent device LIVE even though the backend's 120 s token calls it stale", async () => {
    const device = buildDevice({
      availability: 'Online',
      freshness: 'stale',
      capturedAtUtc: hoursAgo(0.17),
      lastSeenAtUtc: hoursAgo(0.17),
      availabilityDescriptor: descriptor([toggleCap('light.isOn', 'Power')]),
      canonicalState: { 'light.isOn': toggleState(true) },
    })
    renderTile(device)

    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('On')
    expect(await screen.findByRole('switch')).toBeEnabled()
  })

  it('keeps a battery sensor that reports every few hours LIVE — the threshold is resident-scaled', async () => {
    const device = buildDevice({
      deviceType: 'Sensor',
      availability: 'Online',
      freshness: 'stale',
      capturedAtUtc: hoursAgo(8),
      lastSeenAtUtc: hoursAgo(8),
      availabilityDescriptor: {
        deviceType: 'Sensor',
        capabilities: [numberCap('sensor.temperature', 'Temperature', 'celsius')],
      },
      canonicalState: { 'sensor.temperature': numberState(21.5) },
    })
    renderTile(device)

    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('21.5 °C')
  })

  it('takes the NEWER of capturedAtUtc / lastSeenAtUtc as the reading age', async () => {
    const device = buildDevice({
      availability: 'Online',
      capturedAtUtc: hoursAgo(40),
      lastSeenAtUtc: hoursAgo(1),
      availabilityDescriptor: descriptor([toggleCap('light.isOn', 'Power')]),
      canonicalState: { 'light.isOn': toggleState(true) },
    })
    renderTile(device)

    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
    expect(await screen.findByRole('switch')).toBeEnabled()
  })
})

describe('a quiet device stays live, however long the clock runs', () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['Date'] })
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('never ages a light out', () => {
    const device = buildDevice({
      availability: 'Online',
      freshness: 'stale',
      capturedAtUtc: hoursAgo(23),
      lastSeenAtUtc: hoursAgo(23),
      availabilityDescriptor: descriptor([toggleCap('light.isOn', 'Power')]),
      canonicalState: { 'light.isOn': toggleState(true) },
    })
    renderTile(device)
    vi.setSystemTime(Date.now() + 72 * 60 * 60 * 1000)

    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('On')
    expect(screen.getByRole('switch')).toBeEnabled()
  })
})

describe('technical fields', () => {
  it('never renders ids, protocol/source names, freshness tokens, unmapped properties or the room', () => {
    const { container } = renderTile(buildLight(true, 14.5))

    for (const banned of BANNED_STRINGS) {
      expect(screen.queryByText(banned)).not.toBeInTheDocument()
    }
    const rendered = renderedSurface(container)
    for (const banned of BANNED_STRINGS) {
      expect(rendered).not.toContain(banned)
    }
  })

  it('sweeps the ATTRIBUTE surface too — a leak into an accessible name is still a leak', () => {
    const { container } = renderTile(buildLight(true, 14.5))
    const rendered = attributeValues(container).join('\n')

    expect(rendered).toContain('Lampa w salonie')
    for (const banned of BANNED_STRINGS) {
      expect(rendered, `attribute surface leaked "${banned}"`).not.toContain(banned)
    }
  })

  it('would CATCH a technical field that leaks only into an attribute', () => {
    const { container } = renderTile(buildLight(true, 14.5))
    const tile = container.querySelector('[data-testid="basic-device-tile"]') as HTMLElement | null
    expect(tile, 'no tile rendered').not.toBeNull()

    ;(tile as HTMLElement).setAttribute('aria-label', `Lampa w salonie (${SOURCE_ID})`)

    expect(BANNED_STRINGS).toContain(SOURCE_ID)
    expect(container.textContent ?? '').not.toContain(SOURCE_ID)
    expect(renderedSurface(container)).toContain(SOURCE_ID)
    expect(attributeValues(container).join('\n')).toContain(SOURCE_ID)
  })
})

describe('favourites', () => {
  it('renders the favourite star for the device', async () => {
    renderTile(buildLight(true, 14.5))

    expect(
      await screen.findByRole('button', { name: 'Add to favourites: Lampa w salonie' }),
    ).toBeInTheDocument()
  })
})

describe('role/name a11y', () => {
  it('locates the tile by role and accessible name', async () => {
    renderTile(buildLight(true, 14.5))

    expect(await screen.findByRole('button', { name: 'Lampa w salonie' })).toBeInTheDocument()
  })
})

describe('range-less Number capability', () => {
  function buildRangelessThermostat(overrides: CapabilityAvailability[] = []) {
    return buildDevice({
      deviceType: 'Climate',
      friendlyName: 'Termostat w salonie',
      availabilityDescriptor: {
        deviceType: 'Climate',
        capabilities: [
          numberCap('climate.currentTemperature', 'Current temperature', 'celsius', false, null),
          numberCap('climate.targetTemperature', 'Target temperature', 'celsius', true, null),
          ...overrides,
        ],
      },
      canonicalState: {
        'climate.currentTemperature': numberState(21),
        'climate.targetTemperature': numberState(22),
      },
    })
  }

  it('renders NO inline action for a controllable Number whose descriptor declares no range', () => {
    renderTile(buildRangelessThermostat())

    expect(screen.queryByRole('slider')).not.toBeInTheDocument()
    expect(screen.queryByRole('switch')).not.toBeInTheDocument()

    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
    expect(formatCanonicalNumber(21, 'celsius')).toBe('21\u00a0°C')
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('21 °C')
    expect(sendCanonicalCommand).not.toHaveBeenCalled()
  })

  it('falls through to the next headline capability that DOES declare its domain', async () => {
    const user = setupUser()
    renderTile(
      buildRangelessThermostat([
        numberCap('climate.heatingSetpoint', 'Heating setpoint', 'celsius', true, { min: 5, max: 30, step: 1 }),
      ]),
    )

    const slider = screen.getByRole('slider', { name: 'Heating setpoint: Termostat w salonie' })
    expect(slider).toHaveAttribute('max', '30')

    slider.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledWith(DEVICE_ID, {
        deviceType: 'Climate',
        values: [{ key: 'climate.heatingSetpoint', kind: CapabilityKind.Number, numberValue: 6 }],
      })
    })
  })

  it('renders no inline action at all when the range-less Number is the only controllable capability', () => {
    renderTile(
      buildRangelessThermostat([
        numberCap('climate.batteryLevel', 'Battery level', 'percent', false, {
          min: 0,
          max: 100,
          step: 1,
        }),
      ]),
    )

    expect(screen.queryByRole('slider')).not.toBeInTheDocument()
    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
  })

  it('bounds and SEATS the slider on the declared range when the producer does declare one', async () => {
    const user = setupUser()
    renderTile(
      buildDevice({
        deviceType: 'Climate',
        friendlyName: 'Termostat w salonie',
        availabilityDescriptor: {
          deviceType: 'Climate',
          capabilities: [
            numberCap('climate.targetTemperature', 'Target temperature', 'celsius', true, {
              min: 5,
              max: 30,
              step: 0.5,
            }),
          ],
        },
        canonicalState: { 'climate.targetTemperature': null },
      }),
    )

    const slider = screen.getByRole('slider', { name: 'Target temperature: Termostat w salonie' })
    expect(slider).toHaveAttribute('min', '5')
    expect(slider).toHaveAttribute('max', '30')
    expect(slider).toHaveAttribute('step', '0.5')
    expect(slider).toHaveAttribute('aria-valuenow', '5')

    slider.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledWith(DEVICE_ID, {
        deviceType: 'Climate',
        values: [{ key: 'climate.targetTemperature', kind: CapabilityKind.Number, numberValue: 5.5 }],
      })
    })
  })

  it.each([
    { confirmed: false, shown: '5', sent: false },
    { confirmed: true, shown: '5.5', sent: true },
  ])('a critical slider value answered $confirmed is shown as $shown afterwards', async ({ confirmed, shown, sent }) => {
    const unregister = registerCriticalConfirmationHost()
    try {
      const user = setupUser()
      renderTile(
        buildDevice({
          deviceType: 'Climate',
          friendlyName: 'Termostat w salonie',
          availabilityDescriptor: {
            deviceType: 'Climate',
            capabilities: [
              {
                ...numberCap('climate.targetTemperature', 'Target temperature', 'celsius', true, { min: 5, max: 30, step: 0.5 }),
                isCritical: true,
              },
            ],
          },
          canonicalState: { 'climate.targetTemperature': null },
        }),
      )

      const slider = screen.getByRole('slider', { name: 'Target temperature: Termostat w salonie' })
      slider.focus()
      await user.keyboard('{ArrowRight}')
      await waitFor(() => expect(useCriticalConfirmationStore.getState().queue).toHaveLength(1))
      expect(slider).toHaveAttribute('aria-valuenow', '5.5')

      act(() => answerCriticalConfirmation(confirmed))

      await waitFor(() => expect(slider).toHaveAttribute('aria-valuenow', shown))
      if (sent) await waitFor(() => expect(sendCanonicalCommand).toHaveBeenCalled())
      else expect(sendCanonicalCommand).not.toHaveBeenCalled()
    } finally {
      unregister()
    }
  })
})

const RAW_LQI = 212

function expectNoLinkQualityAnywhere(container: HTMLElement) {
  const rendered = renderedSurface(container)
  expect(rendered).not.toContain(String(RAW_LQI))
  expect(formatLinkQualityPercent(RAW_LQI)).toBe('83\u00a0%')
  expect(rendered).not.toContain(formatLinkQualityPercent(RAW_LQI))
}

describe('real backend declare order', () => {
  it('renders a battery contact sensor’s open state, not its battery percentage', () => {
    const { container } = renderTile(
      sensorTile(
        [
          toggleCap('sensor.batteryLow', 'Battery low', false),
          readingCap('sensor.batteryLevel', 'Battery level', 'percent'),
          toggleCap('sensor.contactOpen', 'Contact', false),
          readingCap('sensor.linkQuality', 'Link quality', 'lqi'),
        ],
        {
          'sensor.batteryLow': toggleState(false),
          'sensor.batteryLevel': numberState(84),
          'sensor.contactOpen': toggleState(true),
          'sensor.linkQuality': numberState(RAW_LQI),
        },
      ),
    )

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Open')
    expect(state).not.toHaveTextContent('84')
    expect(state).not.toHaveTextContent('OK')
    expect(state.textContent).not.toContain('—')
    expectNoLinkQualityAnywhere(container)
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
  })

  it('renders the closed state of the same sensor rather than collapsing to the neutral marker', () => {
    renderTile(
      sensorTile(
        [
          toggleCap('sensor.batteryLow', 'Battery low', false),
          readingCap('sensor.batteryLevel', 'Battery level', 'percent'),
          toggleCap('sensor.contactOpen', 'Contact', false),
          readingCap('sensor.linkQuality', 'Link quality', 'lqi'),
        ],
        {
          'sensor.batteryLow': toggleState(false),
          'sensor.batteryLevel': numberState(84),
          'sensor.contactOpen': toggleState(false),
          'sensor.linkQuality': numberState(RAW_LQI),
        },
      ),
    )

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Closed')
    expect(state.textContent).not.toContain('—')
  })

  it('renders a mains motion sensor’s motion state, never the bare canonical link quality', () => {
    const { container } = renderTile(
      sensorTile(
        [
          toggleCap('sensor.motionDetected', 'Motion', false),
          readingCap('sensor.linkQuality', 'Link quality', 'lqi'),
        ],
        {
          'sensor.motionDetected': toggleState(true),
          'sensor.linkQuality': numberState(RAW_LQI),
        },
      ),
    )

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Motion')
    expectNoLinkQualityAnywhere(container)
  })

  it('renders a leak detector’s wet/dry state under the real order, never its battery', () => {
    const { container } = renderTile(
      sensorTile(
        [
          toggleCap('sensor.batteryLow', 'Battery low', false),
          readingCap('sensor.batteryLevel', 'Battery level', 'percent'),
          toggleCap('sensor.leakDetected', 'Leak', false),
          readingCap('sensor.linkQuality', 'Link quality', 'lqi'),
        ],
        {
          'sensor.batteryLow': toggleState(false),
          'sensor.batteryLevel': numberState(84),
          'sensor.leakDetected': toggleState(true),
          'sensor.linkQuality': numberState(RAW_LQI),
        },
      ),
    )

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Wet')
    expect(state).not.toHaveTextContent('84')
    expectNoLinkQualityAnywhere(container)
  })

  it.each([
    ['sensor.rainDetected', 'Rain', 'Raining'],
    ['sensor.freezeDetected', 'Freeze', 'Freezing'],
  ])('renders %s as its own state word, never its battery', (key, label, word) => {
    const { container } = renderTile(
      sensorTile(
        [
          toggleCap('sensor.batteryLow', 'Battery low', false),
          readingCap('sensor.batteryLevel', 'Battery level', 'percent'),
          toggleCap(key, label, false),
          readingCap('sensor.linkQuality', 'Link quality', 'lqi'),
        ],
        {
          'sensor.batteryLow': toggleState(false),
          'sensor.batteryLevel': numberState(84),
          [key]: toggleState(true),
          'sensor.linkQuality': numberState(RAW_LQI),
        },
      ),
    )

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent(word)
    expect(state).not.toHaveTextContent('84')
    expectNoLinkQualityAnywhere(container)
  })

  it.each([
    [true, 'Ready'],
    [false, 'Disabled'],
  ])('reads a chime that is enabled=%s as %s, never as Online', (enabled, word) => {
    renderTile(
      buildDevice({
        deviceType: 'Chime',
        availabilityDescriptor: {
          deviceType: 'Chime',
          capabilities: [
            { key: 'chime.command', kind: CapabilityKind.Enum, controllable: true, label: 'Command', allowedTokens: ['play'], isCritical: false },
            toggleCap('chime.enabled', 'Enabled'),
          ],
        },
        canonicalState: { 'chime.enabled': toggleState(enabled) },
      }),
    )

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent(word)
  })

  it.each([
    [true, 'good', 'On · Good'],
    [true, 'very_poor', 'On · Very poor'],
    [false, 'good', 'Off'],
  ])('reads an air purifier (on=%s, air quality %s) as %s', (isOn, quality, line) => {
    renderTile(
      buildDevice({
        deviceType: 'AirPurifier',
        availabilityDescriptor: {
          deviceType: 'AirPurifier',
          capabilities: [
            toggleCap('airpurifier.isOn', 'Is on'),
            enumCap('airpurifier.airQuality', 'Air quality', ['good', 'fair', 'moderate', 'poor', 'very_poor', 'extremely_poor']),
            { key: 'airpurifier.command', kind: CapabilityKind.Enum, controllable: true, label: 'Command', allowedTokens: ['reset_hepa_filter', 'reset_carbon_filter'], isCritical: false },
          ],
        },
        canonicalState: {
          'airpurifier.isOn': toggleState(isOn),
          'airpurifier.airQuality': enumState(quality),
        },
      }),
    )

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent(line)
    expect(state).not.toHaveTextContent('Reset')
  })

  it('reads a running appliance as its operational state and the time left, never its command verbs', () => {
    renderTile(
      buildDevice({
        deviceType: 'Appliance',
        availabilityDescriptor: {
          deviceType: 'Appliance',
          capabilities: [
            enumCap('appliance.deviceClass', 'Device class', ['laundry_washer']),
            enumCap('appliance.operationalState', 'Operational state', ['stopped', 'running', 'paused', 'error']),
            { key: 'appliance.command', kind: CapabilityKind.Enum, controllable: true, label: 'Command', allowedTokens: ['start', 'pause', 'resume', 'stop'], isCritical: false },
            readingCap('appliance.remainingTime', 'Remaining time', 'second'),
          ],
        },
        canonicalState: {
          'appliance.deviceClass': enumState('laundry_washer'),
          'appliance.operationalState': enumState('running'),
          'appliance.remainingTime': numberState(1830),
        },
      }),
    )

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('Running')
    expect(state).toHaveTextContent('Running · 31 min')
    expect(state).not.toHaveTextContent('Start')
    expect(state).not.toHaveTextContent('1830')
  })

  it.each([
    ['running', 1830, 'Running · 31 min'],
    ['stopped', 0, 'Stopped'],
  ])('reads an appliance with a power switch by its operational state (%s), not by On', (operational, seconds, line) => {
    renderTile(
      buildDevice({
        deviceType: 'Appliance',
        availabilityDescriptor: {
          deviceType: 'Appliance',
          capabilities: [
            enumCap('appliance.operationalState', 'Operational state', ['stopped', 'running', 'paused', 'error']),
            readingCap('appliance.remainingTime', 'Remaining time', 'second'),
            toggleCap('appliance.isOn', 'Power'),
          ],
        },
        canonicalState: {
          'appliance.operationalState': enumState(operational),
          'appliance.remainingTime': numberState(seconds),
          'appliance.isOn': toggleState(true),
        },
      }),
    )

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent(new RegExp(`^${line}$`))
  })

  it('reads a tariff sensor by its energy price', () => {
    renderTile(
      buildDevice({
        deviceType: 'Sensor',
        availabilityDescriptor: {
          deviceType: 'Sensor',
          capabilities: [readingCap('sensor.energyPrice', 'Energy price', 'currency_per_kilowatt_hour')],
        },
        canonicalState: { 'sensor.energyPrice': numberState(0.27345) },
      }),
    )

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('0.273 /kWh')
  })

  it('leads an air-quality sensor with its temperature, not the battery declared before the CO₂', () => {
    const { container } = renderTile(
      sensorTile(
        [
          readingCap('sensor.temperature', 'Temperature'),
          toggleCap('sensor.batteryLow', 'Battery low', false),
          readingCap('sensor.batteryLevel', 'Battery level', 'percent'),
          readingCap('sensor.co2', 'CO2', 'ppm'),
          readingCap('sensor.pm25', 'PM2.5', 'microgram_per_cubic_meter'),
          readingCap('sensor.linkQuality', 'Link quality', 'lqi'),
        ],
        {
          'sensor.temperature': numberState(21.4),
          'sensor.batteryLow': toggleState(false),
          'sensor.batteryLevel': numberState(84),
          'sensor.co2': numberState(1180),
          'sensor.pm25': numberState(12),
          'sensor.linkQuality': numberState(RAW_LQI),
        },
      ),
    )

    const state = screen.getByTestId('basic-device-state')
    expect(formatCanonicalNumber(21.4, 'celsius')).toBe('21.4\u00a0°C')
    expect(state).toHaveTextContent('21.4 °C')
    expect(state).not.toHaveTextContent('84')
    expectNoLinkQualityAnywhere(container)
  })

  it('leads the same sensor with its CO₂ when no temperature is declared, never the battery', () => {
    const { container } = renderTile(
      sensorTile(
        [
          toggleCap('sensor.batteryLow', 'Battery low', false),
          readingCap('sensor.batteryLevel', 'Battery level', 'percent'),
          readingCap('sensor.co2', 'CO2', 'ppm'),
          readingCap('sensor.pm25', 'PM2.5', 'microgram_per_cubic_meter'),
          readingCap('sensor.linkQuality', 'Link quality', 'lqi'),
        ],
        {
          'sensor.batteryLow': toggleState(false),
          'sensor.batteryLevel': numberState(84),
          'sensor.co2': numberState(1180),
          'sensor.pm25': numberState(12),
          'sensor.linkQuality': numberState(RAW_LQI),
        },
      ),
    )

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent(formatCanonicalNumber(1180, 'ppm').replace(/\u00a0/g, ' '))
    expect(state).not.toHaveTextContent('84 %')
    expectNoLinkQualityAnywhere(container)
  })

  it('speaks neither the radio diagnostic nor the battery, in whichever order the producer declared them', () => {
    const { container } = renderTile(
      sensorTile(
        [
          readingCap('sensor.linkQuality', 'Link quality', 'lqi'),
          readingCap('sensor.batteryLevel', 'Battery level', 'percent'),
        ],
        {
          'sensor.linkQuality': numberState(RAW_LQI),
          'sensor.batteryLevel': numberState(84),
        },
      ),
    )

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Online')
    expect(screen.getByTestId('basic-device-state')).not.toHaveTextContent('84')
    expectNoLinkQualityAnywhere(container)
  })

  it('leaks no technical field while rendering the sensor whose only Number is the radio metric', () => {
    const { container } = renderTile(
      sensorTile(
        [
          toggleCap('sensor.motionDetected', 'Motion', false),
          readingCap('sensor.linkQuality', 'Link quality', 'lqi'),
        ],
        {
          'sensor.motionDetected': toggleState(false),
          'sensor.linkQuality': numberState(RAW_LQI),
        },
      ),
    )

    const rendered = renderedSurface(container)
    for (const banned of BANNED_STRINGS) {
      expect(rendered).not.toContain(banned)
    }
    expectNoLinkQualityAnywhere(container)
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Clear')
  })
})

describe('unreported primary control', () => {
  function singleGangSwitch(gangState: CanonicalCapabilityStateValue | null | undefined) {
    const canonicalState: Record<string, CanonicalCapabilityStateValue | null> = {
      'switch.batteryLevel': numberState(84),
    }
    if (gangState !== undefined) canonicalState['switch.channels[1].isOn'] = gangState
    return buildDevice({
      deviceType: 'Switch',
      availabilityDescriptor: {
        deviceType: 'Switch',
        capabilities: [
          channelCap('switch.channels', 'State', [{ index: 1, label: 'State' }]),
          readingCap('switch.batteryLevel', 'Battery', 'percent'),
        ],
      },
      canonicalState,
    })
  }

  it('DISABLES the quick action of a single declared gang whose canonical key never arrived', async () => {
    const user = setupUser({ pointerEventsCheck: 0 })
    renderTile(singleGangSwitch(undefined))

    const quickAction = await screen.findByRole('switch')
    expect(quickAction).toBeDisabled()
    expect(quickAction).not.toBeChecked()

    await user.click(quickAction)
    expect(sendCanonicalCommand).not.toHaveBeenCalled()
  })

  it('DISABLES the quick action of a single declared gang reported as present-but-unset', async () => {
    const user = setupUser({ pointerEventsCheck: 0 })
    renderTile(singleGangSwitch(null))

    const quickAction = await screen.findByRole('switch')
    expect(quickAction).toBeDisabled()

    await user.click(quickAction)
    expect(sendCanonicalCommand).not.toHaveBeenCalled()
  })

  it('does not NAME the unreported quick action after a state the device never reported', async () => {
    renderTile(singleGangSwitch(undefined))

    expect(screen.queryByRole('switch', { name: /Turn on/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('switch', { name: /Turn off/ })).not.toBeInTheDocument()
    expect(await screen.findByRole('switch', { name: 'Channel 1: Lampa w salonie' })).toBeInTheDocument()
  })

  it('keeps the tile LIVE and says Online, not "Unavailable"', () => {
    renderTile(singleGangSwitch(undefined))

    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
    const state = screen.getByTestId('basic-device-state')
    expect(state).not.toHaveTextContent('Unavailable')
    expect(state).not.toHaveTextContent('Off')
    expect(state).toHaveTextContent('Online')
    expect(state).not.toHaveTextContent(formatCanonicalNumber(84, 'percent').replace(/\u00a0/g, ' '))
  })

  it('leaves a single gang that DID report live, enabled and commandable', async () => {
    const user = setupUser()
    renderTile(singleGangSwitch(toggleState(false)))

    const quickAction = await screen.findByRole('switch', { name: 'Turn on: Lampa w salonie' })
    expect(quickAction).toBeEnabled()
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Off')

    await user.click(quickAction)
    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledWith(DEVICE_ID, {
        deviceType: 'Switch',
        values: [{ key: 'switch.channels[1].isOn', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  it('DISABLES the quick action of a light whose light.isOn is present-but-unset', async () => {
    const user = setupUser({ pointerEventsCheck: 0 })
    const device = buildDevice({
      availabilityDescriptor: descriptor([
        toggleCap('light.isOn', 'Power'),
        numberCap('light.brightness', 'Brightness', 'percent', false),
      ]),
      canonicalState: { 'light.isOn': null, 'light.brightness': numberState(40) },
    })
    renderTile(device)

    const quickAction = await screen.findByRole('switch')
    expect(quickAction).toBeDisabled()
    expect(quickAction).not.toBeChecked()
    expect(screen.queryByRole('switch', { name: /Turn on/ })).not.toBeInTheDocument()

    await user.click(quickAction)
    expect(sendCanonicalCommand).not.toHaveBeenCalled()
  })

  it('does NOT extend the gate to the level arm — an unreported setpoint stays commandable', async () => {
    const user = setupUser()
    const device = buildDevice({
      deviceType: 'Climate',
      availabilityDescriptor: {
        deviceType: 'Climate',
        capabilities: [
          numberCap('climate.targetTemperature', 'Target', 'celsius', true, {
            min: 5,
            max: 30,
            step: 0.5,
          }),
          readingCap('sensor.batteryLevel', 'Battery', 'percent'),
        ],
      },
      canonicalState: {
        'climate.targetTemperature': null,
        'sensor.batteryLevel': numberState(84),
      },
    })
    renderTile(device)

    const slider = await screen.findByRole('slider')
    expect(slider).toBeEnabled()
    expect(slider).toHaveAttribute('aria-valuenow', '5')
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')

    slider.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledWith(DEVICE_ID, {
        deviceType: 'Climate',
        values: [
          { key: 'climate.targetTemperature', kind: CapabilityKind.Number, numberValue: 5.5 },
        ],
      })
    })
  })
})


describe('on/off words come from ONE source', () => {
  it('renders the shared word on the tile, not a local copy of it', async () => {
    renderTile(buildLight(true, null))
    expect(await screen.findByTestId('basic-device-state')).toHaveTextContent(ON_LABEL)

    cleanup()

    renderTile(buildLight(false, null))
    expect(await screen.findByTestId('basic-device-state')).toHaveTextContent(OFF_LABEL)
    expect(ON_LABEL).not.toBe(OFF_LABEL)
  })
})

describe('favourite star', () => {
  function renderTwoTiles() {
    const other = buildDevice({
      id: OTHER_DEVICE_ID,
      friendlyName: 'Lampa w kuchni',
      effectiveAccess: {
        deviceId: OTHER_DEVICE_ID,
        canView: true,
        canControl: true,
        resolutionSource: 'RolePermissions',
        overrideMode: null,
      },
      availabilityDescriptor: descriptor([toggleCap('light.isOn', 'Power')]),
      canonicalState: { 'light.isOn': toggleState(true) },
    })
    return render(
      <QueryClientProvider client={createClient()}>
        <DeviceTile device={buildLight(true, null)} onOpen={noop} />
        <DeviceTile device={other} onOpen={noop} />
      </QueryClientProvider>,
    )
  }

  const addName = (device: string) => `Add to favourites: ${device}`
  const removeName = (device: string) => `Remove from favourites: ${device}`

  it('names the star by its ACTION, QUALIFIED with the device (variants 2 and 3)', async () => {
    renderTwoTiles()

    expect(await screen.findByRole('button', { name: addName('Lampa w salonie') })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: addName('Lampa w kuchni') })).toBeInTheDocument()
    expect(screen.getAllByRole('button', { name: /favourites/ })).toHaveLength(2)

    cleanup()

    vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
      favoriteDeviceIds: [DEVICE_ID],
      customProperties: {},
    })
    renderTwoTiles()

    expect(
      await screen.findByRole('button', { name: removeName('Lampa w salonie') }),
    ).toBeInTheDocument()
    expect(screen.getByRole('button', { name: addName('Lampa w kuchni') })).toBeInTheDocument()
  })

  it('is disabled and neutrally named while the preferences baseline is unknown (variant 1)', async () => {
    vi.spyOn(apiClient.users, 'getMyPreferences').mockRejectedValue(new Error('nope') as never)

    renderTwoTiles()

    const star = await screen.findByRole('button', { name: 'Favourites unavailable: Lampa w salonie' })
    expect(star).toBeDisabled()
    expect(screen.queryByRole('button', { name: addName('Lampa w salonie') })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: removeName('Lampa w salonie') })).not.toBeInTheDocument()
  })

  it("disables a SIBLING star while another star's write is unacknowledged, without renaming it (variant 4)", async () => {
    const user = setupUser()
    const write = createDeferred<unknown>()
    const addMyFavourite = vi
      .spyOn(apiClient.users, 'addMyFavourite')
      .mockReturnValue(write.promise as never)

    renderTwoTiles()

    const target = await screen.findByRole('button', { name: addName('Lampa w salonie') })
    const sibling = screen.getByRole('button', { name: addName('Lampa w kuchni') })
    expect(target).toBeEnabled()
    expect(sibling).toBeEnabled()

    await user.click(target)

    await waitFor(() => expect(sibling).toBeDisabled())
    expect(addMyFavourite).toHaveBeenCalledWith(DEVICE_ID)

    expect(screen.getByRole('button', { name: addName('Lampa w kuchni') })).toBe(sibling)
    expect(sibling).toHaveAccessibleName(addName('Lampa w kuchni'))
    expect(screen.queryByText(/saving/i)).not.toBeInTheDocument()
    expect(screen.queryByRole('progressbar')).not.toBeInTheDocument()

    const optimistic = screen.getByRole('button', { name: removeName('Lampa w salonie') })
    expect(optimistic).toBeDisabled()

    await act(async () => {
      write.resolve({ favoriteDeviceIds: [DEVICE_ID], customProperties: {} })
    })
    await waitFor(() => expect(screen.getByRole('button', { name: addName('Lampa w kuchni') })).toBeEnabled())
  })

  it('reports a REJECTED favourites write and rolls the optimistic state back (variant 5)', async () => {
    const user = setupUser()
    const captured = captureNotifications()
    vi.spyOn(apiClient.users, 'addMyFavourite').mockRejectedValue(
      new ApiError('forbidden', 403, undefined) as never,
    )

    try {
      renderTwoTiles()

      const target = await screen.findByRole('button', { name: addName('Lampa w salonie') })
      await user.click(target)

      await waitFor(() => expect(captured.events.map((event) => event.title)).toContain('Command failed'))

      await waitFor(() =>
        expect(screen.getByRole('button', { name: addName('Lampa w salonie') })).toBeEnabled(),
      )
      expect(
        screen.queryByRole('button', { name: removeName('Lampa w salonie') }),
        'the star kept the optimistic "favourite" state after the write was rejected',
      ).not.toBeInTheDocument()
    } finally {
      captured.stop()
    }
  })

  it('is reachable and activatable from the keyboard alone', async () => {
    const user = setupUser()
    const addMyFavourite = vi
      .spyOn(apiClient.users, 'addMyFavourite')
      .mockResolvedValue({ favoriteDeviceIds: [DEVICE_ID], customProperties: {} } as never)

    renderTwoTiles()

    const star = await screen.findByRole('button', { name: addName('Lampa w salonie') })
    star.focus()
    expect(star).toHaveFocus()
    await user.keyboard(' ')

    await waitFor(() =>
      expect(addMyFavourite).toHaveBeenCalledWith(DEVICE_ID),
    )
  })
})

describe('a device-state push that lands while the post-command read is in flight', () => {
  function RealtimeHousehold({ queryFn }: { queryFn: () => Promise<TypedDeviceSummary[]> }) {
    useDeviceRealtimeSync()
    return <HouseholdTile queryFn={queryFn} />
  }

  beforeEach(() => {
    appQueryClient.clear()
    useAuthStore.setState({
      status: 'authenticated',
      user: {
        id: '77777777-7777-4777-8777-777777777777',
        userName: 'tile',
        displayName: 'Tile User',
        email: null,
        mustChangePassword: false,
        roles: [],
        permissions: [],
      },
    })
  })

  afterEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
    appQueryClient.clear()
  })

  async function tapWithReadHeld(device: TypedDeviceSummary, cachedDetail?: TypedDeviceSummary) {
    const user = setupUser()
    const read = createDeferred<TypedDeviceSummary>()
    getTypedDevice.mockReturnValue(read.promise as never)
    if (cachedDetail) {
      appQueryClient.setQueryData(queryKeys.typedDevice(DEVICE_ID), cachedDetail as never, { updatedAt: 0 })
    }
    render(
      <QueryClientProvider client={appQueryClient}>
        <RealtimeHousehold queryFn={() => Promise.resolve([device])} />
      </QueryClientProvider>,
    )
    await user.click(await screen.findByRole('switch'))
    await waitFor(() => expect(getTypedDevice).toHaveBeenCalledTimes(1))
    const conn = (globalThis as Record<string, unknown>).__lastSignalRConn as {
      on: ReturnType<typeof vi.fn>
    }
    const push = conn.on.mock.calls.find((c) => c[0] === 'deviceStateChanged')![1] as (e: unknown) => void
    return { read, push }
  }

  const pushOn = (capturedAtUtc: string) => ({
    deviceId: DEVICE_ID,
    state: {},
    capturedAtUtc,
    lastSeenAtUtc: capturedAtUtc,
    freshness: 'Fresh',
    deviceType: 'Light',
    canonicalState: { 'light.isOn': toggleState(true), 'light.brightness': numberState(40) },
  })

  it('keeps the pushed state when the read answers with the older one', async () => {
    const device = buildLight(false, null)
    const { read, push } = await tapWithReadHeld(device)

    act(() => push(pushOn(device.capturedAtUtc as string)))
    const pushed = appQueryClient.getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)?.[0]
    expect(pushed?.canonicalState?.['light.brightness']).toEqual(numberState(40))
    expect(screen.getByRole('switch')).toBeChecked()
    expect(appQueryClient.getQueryState(queryKeys.typedDevice(DEVICE_ID))?.fetchStatus).toBe('fetching')

    await act(async () => read.resolve(buildLight(false, null)))
    await waitFor(() =>
      expect(appQueryClient.getQueryState(queryKeys.typedDevice(DEVICE_ID))?.fetchStatus).toBe('idle'),
    )

    const cached = appQueryClient.getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)
    expect(cached?.[0]?.canonicalState?.['light.isOn']).toEqual({ kind: CapabilityKind.Toggle, toggle: true })
    expect(screen.getByRole('switch')).toBeChecked()
  })

  it('folds the read when an older push lands during a fetch with no cached detail', async () => {
    const device = buildLight(false, null)
    const { read, push } = await tapWithReadHeld(device)

    act(() => push(pushOn(hoursAgo(3))))
    expect(appQueryClient.getQueryState(queryKeys.typedDevice(DEVICE_ID))?.fetchStatus).toBe('fetching')

    await act(async () =>
      read.resolve({ ...buildLight(true, 40), capturedAtUtc: hoursAgo(0.01) }),
    )
    await waitFor(() =>
      expect(appQueryClient.getQueryState(queryKeys.typedDevice(DEVICE_ID))?.fetchStatus).toBe('idle'),
    )

    const cached = appQueryClient.getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)
    expect(cached?.[0]?.canonicalState?.['light.brightness']).toEqual(numberState(40))
    expect(cached?.[0]?.canonicalState?.['light.isOn']).toEqual(toggleState(true))
    expect(screen.getByRole('switch')).toBeChecked()
  })

  it('keeps an equal-time push when detail is cached during the read', async () => {
    const pushedAt = hoursAgo(0.01)
    const device = buildLight(false, null)
    const cachedDetail = { ...buildLight(false, null), capturedAtUtc: pushedAt }
    const { read, push } = await tapWithReadHeld(device, cachedDetail)

    act(() => push(pushOn(pushedAt)))
    await act(async () =>
      read.resolve({ ...buildLight(false, null), capturedAtUtc: hoursAgo(0.005) }),
    )
    await waitFor(() =>
      expect(appQueryClient.getQueryState(queryKeys.typedDevice(DEVICE_ID))?.fetchStatus).toBe('idle'),
    )

    const cached = appQueryClient.getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)
    expect(cached?.[0]?.canonicalState?.['light.brightness']).toEqual(numberState(40))
  })

  it('folds a newer read when a strictly older push arrives against cached detail', async () => {
    const device = buildLight(false, null)
    const cachedDetail = { ...buildLight(false, null), capturedAtUtc: hoursAgo(0.01) }
    const { read, push } = await tapWithReadHeld(device, cachedDetail)

    act(() =>
      push({
        ...pushOn(hoursAgo(0.03)),
        canonicalState: { 'light.isOn': toggleState(true), 'light.brightness': numberState(15) },
      }),
    )
    await act(async () =>
      read.resolve({ ...buildLight(true, 40), capturedAtUtc: hoursAgo(0.005) }),
    )
    await waitFor(() =>
      expect(appQueryClient.getQueryState(queryKeys.typedDevice(DEVICE_ID))?.fetchStatus).toBe('idle'),
    )

    const cached = appQueryClient.getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)
    expect(cached?.[0]?.canonicalState?.['light.brightness']).toEqual(numberState(40))
  })

  it('folds the read when the list rejects a push newer than cached detail', async () => {
    const device = { ...buildLight(false, null), capturedAtUtc: hoursAgo(0.05) }
    const cachedDetail = { ...buildLight(false, null), capturedAtUtc: hoursAgo(0.1) }
    const { read, push } = await tapWithReadHeld(device, cachedDetail)

    act(() => push(pushOn(hoursAgo(0.07))))
    await act(async () =>
      read.resolve({ ...buildLight(true, 40), capturedAtUtc: hoursAgo(0.01) }),
    )
    await waitFor(() =>
      expect(appQueryClient.getQueryState(queryKeys.typedDevice(DEVICE_ID))?.fetchStatus).toBe('idle'),
    )

    const cached = appQueryClient.getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)
    expect(cached?.[0]?.canonicalState?.['light.brightness']).toEqual(numberState(40))
  })

  it('never moves the reading backwards in time, even with no push seen', async () => {
    const user = setupUser()
    const device = buildLight(false, null)
    const older = { ...buildLight(false, null), capturedAtUtc: hoursAgo(3) }
    getTypedDevice.mockResolvedValue(older as never)
    render(
      <QueryClientProvider client={appQueryClient}>
        <HouseholdTile queryFn={() => Promise.resolve([device])} />
      </QueryClientProvider>,
    )

    await user.click(await screen.findByRole('switch'))
    await waitFor(() => expect(getTypedDevice).toHaveBeenCalledTimes(1))
    await act(async () => {
      await Promise.resolve()
    })

    const cached = appQueryClient.getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)
    expect(cached?.[0]?.capturedAtUtc).toBe(device.capturedAtUtc)
  })
})

describe('a tile shows what the device is for, never a setting (eit.2)', () => {
  const quickActionPresent = () =>
    screen.queryByRole('slider') !== null || screen.queryByRole('switch') !== null

  it.each([
    {
      name: 'a camera whose pan, tilt, zoom and frame rate are controllable Numbers',
      deviceType: 'Camera',
      caps: [
        numberCap('camera.pan', 'Pan', 'degree', true, { min: -180, max: 180 }),
        numberCap('camera.tilt', 'Tilt', 'degree', true, { min: -90, max: 90 }),
        numberCap('camera.zoom', 'Zoom', 'percent', true),
        numberCap('camera.frameRate', 'Frame rate', 'fps', true, { min: 1, max: 30 }),
      ],
      state: {
        'camera.pan': numberState(22.61),
        'camera.tilt': numberState(10),
        'camera.zoom': numberState(40),
        'camera.frameRate': numberState(0),
      },
    },
    {
      name: 'a light that only exposes a transition time',
      deviceType: 'Light',
      caps: [numberCap('light.transition', 'Transition', 'second', true, { min: 0, max: 10 })],
      state: { 'light.transition': numberState(3) },
    },
    {
      name: 'a media player whose only controllable Number is its volume',
      deviceType: 'MediaPlayer',
      caps: [numberCap('mediaplayer.volume', 'Volume', 'percent', true)],
      state: { 'mediaplayer.volume': numberState(35) },
    },
    {
      name: 'a siren whose only controllable Number is its volume',
      deviceType: 'Siren',
      caps: [numberCap('siren.volume', 'Volume', 'percent', true)],
      state: { 'siren.volume': numberState(50) },
    },
    {
      name: 'a thermostat whose only controllable Number is its valve position',
      deviceType: 'Climate',
      caps: [numberCap('climate.position', 'Position', 'percent', true)],
      state: { 'climate.position': numberState(40) },
    },
  ])('picks no quick action and no reading for $name', ({ deviceType, caps, state }) => {
    renderTile(buildDevice({ deviceType, availabilityDescriptor: { deviceType, capabilities: caps }, canonicalState: state }))

    expect(quickActionPresent()).toBe(false)
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('Online')
  })

  it('keeps a setting out of the state line of a light that is on', () => {
    renderTile(
      buildDevice({
        availabilityDescriptor: descriptor([
          toggleCap('light.isOn', 'Power'),
          numberCap('light.colorTemperature', 'Colour temperature', 'kelvin', true, { min: 2000, max: 6500 }),
        ]),
        canonicalState: { 'light.isOn': toggleState(true), 'light.colorTemperature': numberState(2700) },
      }),
    )

    expect(screen.getByTestId('basic-device-state').textContent).toBe(ON_LABEL)
  })

  it('still reads a thermometer by its temperature', () => {
    renderTile(
      buildDevice({
        deviceType: 'Sensor',
        availabilityDescriptor: {
          deviceType: 'Sensor',
          capabilities: [numberCap('sensor.temperature', 'Temperature', 'celsius')],
        },
        canonicalState: { 'sensor.temperature': numberState(21) },
      }),
    )

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('21 °C')
    expect(quickActionPresent()).toBe(false)
  })

  it('prefers the power toggle to brightness for a light, whichever is declared first', async () => {
    renderTile(
      buildDevice({
        availabilityDescriptor: descriptor([
          numberCap('light.brightness', 'Brightness', 'percent', true),
          toggleCap('light.isOn', 'Power'),
        ]),
        canonicalState: { 'light.isOn': toggleState(true), 'light.brightness': numberState(40) },
      }),
    )

    expect(await screen.findByRole('switch')).toBeChecked()
    expect(screen.queryByRole('slider')).not.toBeInTheDocument()
  })
})

describe('a camera tile says what the camera is doing (eit.2)', () => {
  const cameraWith = (overrides: Partial<Record<string, unknown>> = {}) =>
    buildDevice({
      deviceType: 'Camera',
      friendlyName: 'Kamera przy bramie',
      availabilityDescriptor: {
        deviceType: 'Camera',
        capabilities: [
          enumCap('camera.streamState', 'Stream state', ['idle', 'streaming', 'unavailable']),
          toggleCap('camera.privacyShutter', 'Privacy shutter'),
          numberCap('camera.pan', 'Pan', 'degree', true, { min: -180, max: 180 }),
        ],
      },
      canonicalState: {
        'camera.streamState': enumState('streaming'),
        'camera.privacyShutter': toggleState(false),
        'camera.pan': numberState(22.61),
      },
      ...overrides,
    })

  it('reads Online while nothing needs saying, with no control and no number', () => {
    renderTile(cameraWith())

    expect(screen.getByTestId('basic-device-state').textContent).toBe('Online')
    expect(screen.queryByRole('slider')).not.toBeInTheDocument()
    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
  })

  it('never speaks the transport state, whatever the camera reports for it', () => {
    renderTile(
      cameraWith({
        canonicalState: {
          'camera.streamState': enumState('streaming'),
          'camera.privacyShutter': toggleState(false),
          'camera.pan': numberState(22.61),
        },
      }),
    )

    expect(screen.getByTestId('basic-device-state').textContent).not.toMatch(/stream/i)
  })

  it('says Motion while the camera reports motion, once', () => {
    renderTile(
      cameraWith({
        availabilityDescriptor: {
          deviceType: 'Camera',
          capabilities: [toggleCap('camera.motion', 'Motion', false)],
        },
        canonicalState: { 'camera.motion': toggleState(true) },
      }),
    )

    expect(screen.getByTestId('basic-device-state').textContent).toBe('Motion')
    expect(screen.getAllByText('Motion')).toHaveLength(1)
  })

  it('says Privacy on once when the picture is hidden, not again on the placeholder', () => {
    renderTile(cameraWith({ canonicalState: { 'camera.privacyShutter': toggleState(true) } }))

    expect(screen.getAllByText(/Privacy on|Picture hidden/)).toHaveLength(1)
  })

  it('puts the real reason behind an unreachable camera on its placeholder', () => {
    renderTile(cameraWith({ availability: 'Offline' }))

    expect(screen.getByText('Offline')).toBeInTheDocument()
    expect(screen.queryByText('No snapshot')).not.toBeInTheDocument()
  })

  it('says Privacy on when the picture is hidden', () => {
    renderTile(
      cameraWith({
        canonicalState: {
          'camera.streamState': enumState('idle'),
          'camera.privacyShutter': toggleState(true),
          'camera.pan': numberState(22.61),
        },
      }),
    )

    expect(screen.getByTestId('basic-device-state').textContent).toMatch(/^Privacy on/)
  })

  it('says Unavailable for a camera that is offline', () => {
    renderTile(cameraWith({ availability: 'Offline' }))

    expect(screen.getByTestId('basic-device-state').textContent).toBe('Unavailable')
  })

  it('opens the tile, not a control, when a camera that declares nothing is tapped', async () => {
    const user = setupUser()
    const device = buildDevice({
      deviceType: 'Camera',
      friendlyName: 'Kamera przy bramie',
      availabilityDescriptor: null,
      canonicalState: null,
    })
    const { onOpen } = renderTile(device)

    expect(screen.queryByRole('slider')).not.toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Kamera przy bramie' }))
    expect(onOpen).toHaveBeenCalledWith(device)
  })

  it('says Online for an available camera that declares nothing and reports no stream state', () => {
    renderTile(
      buildDevice({
        deviceType: 'Camera',
        friendlyName: 'Kamera Aqara G5',
        availabilityDescriptor: null,
        canonicalState: null,
      }),
    )

    expect(screen.getByTestId('basic-device-state').textContent).toBe('Online')
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-unavailable', 'false')
  })
})

const plainSensor = () =>
  buildDevice({
    deviceType: 'Sensor',
    friendlyName: 'Termometr Rack',
    availabilityDescriptor: {
      deviceType: 'Sensor',
      capabilities: [numberCap('sensor.temperature', 'Temperature', 'celsius')],
    },
    canonicalState: { 'sensor.temperature': numberState(21) },
  })

describe('one tile layout for every tile (eit.2)', () => {
  it('lays the control over the icon row rather than adding a row, so a tile without one is as tall', async () => {
    const { unmount } = renderTile(plainSensor())
    expect(screen.queryByTestId('basic-device-control-slot')).not.toBeInTheDocument()
    unmount()

    renderTile(buildLight(true, 40))
    await screen.findByRole('switch')
    const slot = screen.getByTestId('basic-device-control-slot')
    expect(slot).toContainElement(screen.getByRole('switch'))
  })

  it('shows a name of thirty characters in full and names the tile by it', () => {
    const name = 'Gniazdko Kamera Salon Wejście1'
    expect(name).toHaveLength(30)
    renderTile(buildDevice({ ...plainSensor(), friendlyName: name }))

    expect(screen.getByRole('button', { name })).toBeInTheDocument()
    expect(screen.getByText(name)).toBeInTheDocument()
    expect(getComputedStyle(screen.getByText(name)).whiteSpace).not.toBe('nowrap')
  })
})

describe('an on tile shows it by colour (eit.2)', () => {
  const iconColour = () => getComputedStyle(screen.getByTestId('basic-device-icon')).color

  it('colours a light that is on differently from the same light off', () => {
    const { unmount } = renderTile(buildLight(true, 40))
    const onColour = iconColour()
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-on', 'true')
    unmount()

    renderTile(buildLight(false, 40))
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-on', 'false')
    expect(iconColour()).not.toBe(onColour)
  })

  it('colours an outlet or switch gang that is on, and not a sensor', () => {
    const gang = (deviceType: 'Outlet' | 'Switch', on: boolean) =>
      buildDevice({
        deviceType,
        availabilityDescriptor: {
          deviceType,
          capabilities: [channelCap(`${deviceType.toLowerCase()}.channels`, 'State', [{ index: 1, label: 'State' }])],
        },
        canonicalState: { [`${deviceType.toLowerCase()}.channels[1].isOn`]: toggleState(on) },
      })

    for (const [deviceType, on, expected] of [
      ['Outlet', true, 'true'],
      ['Outlet', false, 'false'],
      ['Switch', true, 'true'],
    ] as const) {
      const { unmount } = renderTile(gang(deviceType, on))
      expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-on', expected)
      unmount()
    }

    renderTile(plainSensor())
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-on', 'false')
  })

  it('does not present an unavailable light as on', () => {
    renderTile({ ...buildLight(true, 40), availability: 'Offline' } as TypedDeviceSummary)

    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-on', 'false')
  })
})

describe('household override of the tile', () => {
  type Prefs = NonNullable<TypedDeviceSummary['basicTilePreferences']>
  const prefs = (overrides: Partial<Prefs>): Prefs => ({
    quickAction: 'auto',
    stateLine: 'auto',
    visibility: 'auto',
    ...overrides,
  })

  function twoGangOutlet(basicTilePreferences?: Prefs): TypedDeviceSummary {
    return buildDevice({
      deviceType: 'Outlet',
      availabilityDescriptor: {
        deviceType: 'Outlet',
        capabilities: [
          channelCap('outlet.channels', 'State', [
            { index: 1, label: 'Lampki balkon' },
            { index: 2, label: 'Choinka' },
          ]),
        ],
      },
      canonicalState: {
        'outlet.channels[1].isOn': toggleState(true),
        'outlet.channels[2].isOn': toggleState(false),
      },
      basicTilePreferences,
    })
  }

  function oneGangOutlet(basicTilePreferences?: Prefs): TypedDeviceSummary {
    return buildDevice({
      deviceType: 'Outlet',
      availabilityDescriptor: {
        deviceType: 'Outlet',
        capabilities: [channelCap('outlet.channels', 'State', [{ index: 1, label: 'Lampki balkon' }])],
      },
      canonicalState: { 'outlet.channels[1].isOn': toggleState(true) },
      basicTilePreferences,
    })
  }

  it('lets a chosen gang of a multi-gang outlet become the quick action, and commands that gang', async () => {
    const user = setupUser()
    renderTile(twoGangOutlet())
    expect(screen.getByRole('switch', { name: /all channels/ })).toBeInTheDocument()
    cleanup()

    renderTile(twoGangOutlet(prefs({ quickAction: 'outlet.channels[2].isOn' })))

    const gang = await screen.findByRole('switch', { name: /Choinka/ })
    expect(gang).not.toBeChecked()
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent('1 of 2 on')

    await user.click(gang)
    await waitFor(() => {
      expect(sendCanonicalCommand).toHaveBeenCalledWith(DEVICE_ID, {
        deviceType: 'Outlet',
        values: [{ key: 'outlet.channels[2].isOn', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  it('draws no switch when the household chose none, or chose a gang the device no longer has', () => {
    renderTile(twoGangOutlet(prefs({ quickAction: 'none' })))
    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
    cleanup()

    renderTile(twoGangOutlet(prefs({ quickAction: 'outlet.channels[7].isOn' })))
    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
  })

  it('names the chosen gang beside its switch, so the tap is not read as switching the whole device', () => {
    renderTile(twoGangOutlet(prefs({ quickAction: 'outlet.channels[2].isOn' })))

    expect(screen.getByTestId('basic-device-control-slot')).toHaveTextContent('Choinka')
  })

  it('shows no gang name for the single switch of a one-gang device', () => {
    renderTile(oneGangOutlet(prefs({ quickAction: 'outlet.channels[1].isOn' })))

    expect(screen.getByRole('switch')).toBeInTheDocument()
    expect(screen.getByTestId('basic-device-control-slot')).not.toHaveTextContent(/\w/)
  })

  it('keeps a cover that reports only its position leading with its openness under a chosen state line', () => {
    const device = reachableTile(
      'Cover',
      [
        numberCap('cover.position', 'Position', 'percent', true),
        enumCap('cover.deviceClass', 'Device class', ['garage', 'gate', 'blind']),
      ],
      { 'cover.position': numberState(30), 'cover.deviceClass': enumState('blind') },
    )
    renderTile({ ...device, basicTilePreferences: prefs({ stateLine: ['cover.deviceClass'] }) } as TypedDeviceSummary)

    const text = screen.getByTestId('basic-device-state').textContent ?? ''
    expect(text.startsWith(describeCoverPosition({ position: 30, positionUnit: '%', deviceClass: 'blind' }) ?? '?')).toBe(true)
    expect(text).toContain(formatCanonicalToken('blind'))
  })

  it('keeps the openness beside the motion of a moving cover under a chosen state line', () => {
    const device = reachableTile(
      'Cover',
      [
        enumCap('cover.state', 'State', ['open', 'close', 'stop', 'opening', 'closing']),
        numberCap('cover.position', 'Position', 'percent', true),
        toggleCap('cover.moving', 'Moving', false),
        enumCap('cover.deviceClass', 'Device class', ['garage', 'gate', 'blind']),
      ],
      {
        'cover.state': enumState('close'),
        'cover.position': numberState(60),
        'cover.moving': toggleState(true),
        'cover.deviceClass': enumState('blind'),
      },
    )
    renderTile({ ...device, basicTilePreferences: prefs({ stateLine: ['cover.deviceClass'] }) } as TypedDeviceSummary)

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent(`Closing · 60 % open · ${formatCanonicalToken('blind')}`)
  })

  it('removes the quick action when the household chose none', () => {
    renderTile(buildLight(true, 40))
    expect(screen.getByRole('switch')).toBeInTheDocument()
    cleanup()

    renderTile({ ...buildLight(true, 40), basicTilePreferences: prefs({ quickAction: 'none' }) } as TypedDeviceSummary)

    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
    expect(screen.queryByRole('slider')).not.toBeInTheDocument()
    expect(screen.getByTestId('basic-device-state')).toHaveTextContent(ON_LABEL)
  })

  it('replaces the automatic quick action with a chosen ranged Number', () => {
    renderTile({
      ...buildLight(true, 40),
      basicTilePreferences: prefs({ quickAction: 'light.brightness' }),
    } as TypedDeviceSummary)

    expect(screen.getByRole('slider')).toBeInTheDocument()
    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
  })

  it.each([
    ['a key the device no longer declares', 'light.gone'],
    ['a toggle that is not a power toggle', 'light.nightMode'],
    ['a toggle the device only reports', 'light.status'],
  ])('draws no quick action for %s, and falls back to nothing', (_label, key) => {
    const device = buildDevice({
      availabilityDescriptor: descriptor([
        toggleCap('light.isOn', 'Power'),
        toggleCap('light.nightMode', 'Night mode'),
        toggleCap('light.status', 'Status', false),
      ]),
      canonicalState: {
        'light.isOn': toggleState(true),
        'light.nightMode': toggleState(false),
        'light.status': toggleState(false),
      },
      basicTilePreferences: prefs({ quickAction: key }),
    })
    renderTile(device)

    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
    expect(screen.queryByRole('slider')).not.toBeInTheDocument()
  })

  function climate(basicTilePreferences?: Prefs): TypedDeviceSummary {
    return buildDevice({
      deviceType: 'Climate',
      availabilityDescriptor: {
        deviceType: 'Climate',
        capabilities: [
          numberCap('climate.currentTemperature', 'Room temperature', 'celsius'),
          numberCap('climate.targetTemperature', 'Setpoint', 'celsius', true, { min: 5, max: 30, step: 0.5 }),
          enumCap('climate.runningState', 'Running state', ['idle', 'heat']),
          enumCap('climate.mode', 'Mode', ['heat', 'off']),
        ],
      },
      canonicalState: {
        'climate.currentTemperature': numberState(19),
        'climate.targetTemperature': numberState(23),
        'climate.runningState': enumState('heat'),
        'climate.mode': enumState('heat'),
      },
      basicTilePreferences,
    })
  }

  it('speaks the chosen readings after the state word, in the order chosen', () => {
    renderTile(climate(prefs({ stateLine: ['climate.targetTemperature', 'climate.currentTemperature'] })))

    const text = screen.getByTestId('basic-device-state').textContent ?? ''
    expect(text.startsWith('Heat')).toBe(true)
    expect(text.indexOf(formatCanonicalNumber(23, 'celsius'))).toBeGreaterThan(0)
    expect(text.indexOf(formatCanonicalNumber(23, 'celsius'))).toBeLessThan(
      text.indexOf(formatCanonicalNumber(19, 'celsius')),
    )
  })

  it('lets a chosen enum follow a chosen number, which the automatic line never does', () => {
    renderTile(climate(prefs({ stateLine: ['climate.currentTemperature', 'climate.mode'] })))

    const text = screen.getByTestId('basic-device-state').textContent ?? ''
    expect(text.indexOf(formatCanonicalNumber(19, 'celsius'))).toBeLessThan(
      text.indexOf(formatCanonicalToken('heat'), 5),
    )
  })

  it('leaves the slot of a chosen reading the device no longer has empty', () => {
    renderTile(climate(prefs({ stateLine: ['climate.gone', 'climate.currentTemperature'] })))

    const text = screen.getByTestId('basic-device-state').textContent ?? ''
    expect(text).toContain(formatCanonicalNumber(19, 'celsius'))
    expect(text).not.toContain(formatCanonicalNumber(23, 'celsius'))
  })

  it.each([
    [1830, 'Running · 31 min'],
    [0, 'Running'],
  ])('speaks a chosen time left of %s seconds only while time is left', (seconds, line) => {
    renderTile(
      buildDevice({
        deviceType: 'Appliance',
        availabilityDescriptor: descriptor([
          enumCap('appliance.operationalState', 'Operational state', ['stopped', 'running', 'paused', 'error']),
          readingCap('appliance.remainingTime', 'Remaining time', 'second'),
        ]),
        canonicalState: {
          'appliance.operationalState': enumState('running'),
          'appliance.remainingTime': numberState(seconds),
        },
        basicTilePreferences: prefs({ stateLine: ['appliance.remainingTime'] }),
      }),
    )

    expect(screen.getByTestId('basic-device-state')).toHaveTextContent(new RegExp(`^${line}$`))
  })

  it('keeps the automatic state line when the household chose none', () => {
    const automatic = (() => {
      renderTile(climate())
      const text = screen.getByTestId('basic-device-state').textContent
      cleanup()
      return text
    })()
    renderTile(climate(prefs({ quickAction: 'none' })))

    expect(screen.getByTestId('basic-device-state').textContent).toBe(automatic)
  })
})

function chipColour(): string {
  return getComputedStyle(screen.getByTestId('basic-device-icon')).backgroundColor
}

describe('what a switch drives is the household\'s call', () => {
  function wallSwitch(basicTilePreferences?: Record<string, unknown>): TypedDeviceSummary {
    return buildDevice({
      deviceType: 'Switch',
      availabilityDescriptor: {
        deviceType: 'Switch',
        capabilities: [channelCap('switch.channels', 'State', [{ index: 1, label: 'State' }])],
      },
      canonicalState: { 'switch.channels[1].isOn': toggleState(true) },
      basicTilePreferences,
    })
  }
  const asLight = { quickAction: 'auto', stateLine: 'auto', visibility: 'auto', presentsAs: 'light' }

  it('draws a bulb for a switch shown as a light, and the switch glyph otherwise', () => {
    const shown = renderTile(wallSwitch(asLight))
    expect(shown.container.querySelector('[data-testid="LightbulbOutlinedIcon"]')).not.toBeNull()
    expect(shown.container.querySelector('[data-testid="ToggleOnOutlinedIcon"]')).toBeNull()
    shown.unmount()

    const plain = renderTile(wallSwitch())
    expect(plain.container.querySelector('[data-testid="ToggleOnOutlinedIcon"]')).not.toBeNull()
    expect(plain.container.querySelector('[data-testid="LightbulbOutlinedIcon"]')).toBeNull()
  })

  it('takes the light tone, not the switch tone, while on', () => {
    const light = renderTile(wallSwitch(asLight))
    const lightChip = chipColour()
    light.unmount()
    renderTile(wallSwitch())

    expect(lightChip).not.toBe(chipColour())
  })

  it('ignores the choice on a device that is neither a switch nor an outlet', () => {
    const withChoice = buildDevice({
      deviceType: 'Fan',
      availabilityDescriptor: { deviceType: 'Fan', capabilities: [toggleCap('fan.isOn', 'Power')] },
      canonicalState: { 'fan.isOn': toggleState(true) },
      basicTilePreferences: asLight,
    })
    expect(renderTile(withChoice).container.querySelector('[data-testid="LightbulbOutlinedIcon"]')).toBeNull()
  })
})

describe('a thermostat says what it is doing, with the number that goes with it', () => {
  function thermostat(mode: string | null, runningState: string | null, current: number, target: number) {
    const caps = [
      numberCap('climate.currentTemperature', 'Room temperature', 'celsius'),
      numberCap('climate.targetTemperature', 'Setpoint', 'celsius', true, { min: 5, max: 30, step: 0.5 }),
      ...(mode === null ? [] : [enumCap('climate.mode', 'Mode', ['system_off', 'heat', 'cool', 'auto'])]),
      ...(runningState === null ? [] : [enumCap('climate.runningState', 'Running state', ['idle', 'heat', 'cool'])]),
    ]
    return reachableTile('Climate', caps, {
      'climate.currentTemperature': numberState(current),
      'climate.targetTemperature': numberState(target),
      ...(mode === null ? {} : { 'climate.mode': enumState(mode) }),
      ...(runningState === null ? {} : { 'climate.runningState': enumState(runningState) }),
    })
  }
  const line = () => screen.getByTestId('basic-device-state').textContent

  it('reads Idle with the room temperature when a running state says it is idle', () => {
    renderTile(thermostat('heat', 'idle', 26, 19))
    expect(line()).toBe(`Idle · ${formatCanonicalNumber(26, 'celsius')}`)
  })

  it('reads Heating to the target while the device reports it is heating', () => {
    renderTile(thermostat('heat', 'heat', 18, 21))
    expect(line()).toBe(`Heating to ${formatCanonicalNumber(21, 'celsius')}`)
  })

  it('reads Cooling to the cooling setpoint when the device declares one, and Off for a system that is off', () => {
    const caps = [
      numberCap('climate.currentTemperature', 'Room temperature', 'celsius'),
      numberCap('climate.targetTemperature', 'Setpoint', 'celsius', true, { min: 5, max: 30, step: 0.5 }),
      numberCap('climate.coolingSetpoint', 'Cooling setpoint', 'celsius', true, { min: 16, max: 30, step: 0.5 }),
      enumCap('climate.mode', 'Mode', ['system_off', 'heat', 'cool', 'auto']),
      enumCap('climate.runningState', 'Running state', ['idle', 'heat', 'cool']),
    ]
    const { unmount } = renderTile(
      reachableTile('Climate', caps, {
        'climate.currentTemperature': numberState(27),
        'climate.targetTemperature': numberState(21),
        'climate.coolingSetpoint': numberState(24),
        'climate.mode': enumState('cool'),
        'climate.runningState': enumState('cool'),
      }),
    )
    expect(line()).toBe(`Cooling to ${formatCanonicalNumber(24, 'celsius')}`)
    unmount()
    renderTile(thermostat('system_off', null, 20, 24))
    expect(line()).toBe('Off')
  })

  it('does not claim the thermostat is heating or idle from the temperatures alone', () => {
    const { unmount } = renderTile(thermostat('heat', null, 18, 21))
    expect(line()).not.toMatch(/Heating|Idle/)
    unmount()
    renderTile(thermostat('heat', null, 26, 19))
    expect(line()).not.toMatch(/Heating|Idle/)
  })

  it('names the setpoint, never a bare room reading, when no running state is reported', () => {
    renderTile(thermostat('heat', null, 26, 19))
    expect(line()).toBe(
      `Heat · set to ${formatCanonicalNumber(19, 'celsius')} · room ${formatCanonicalNumber(26, 'celsius')}`,
    )
  })

  function rangeThermostat(mode: string, range: { low: number; high: number } | null) {
    const caps = [
      numberCap('climate.currentTemperature', 'Room temperature', 'celsius'),
      numberCap('climate.targetTemperature', 'Setpoint', 'celsius', true, { min: 5, max: 30, step: 0.5 }),
      ...(range === null
        ? []
        : [
            numberCap('climate.heatingSetpoint', 'Heating setpoint', 'celsius', true, { min: 5, max: 30, step: 0.5 }),
            numberCap('climate.coolingSetpoint', 'Cooling setpoint', 'celsius', true, { min: 16, max: 30, step: 0.5 }),
          ]),
      enumCap('climate.mode', 'Mode', ['system_off', 'heat', 'cool', 'auto']),
    ]
    return reachableTile('Climate', caps, {
      'climate.currentTemperature': numberState(22),
      'climate.targetTemperature': numberState(21),
      ...(range === null ? {} : { 'climate.heatingSetpoint': numberState(range.low), 'climate.coolingSetpoint': numberState(range.high) }),
      'climate.mode': enumState(mode),
    })
  }

  it('shows the declared range in auto mode, never the single target as if it were set', () => {
    renderTile(rangeThermostat('auto', { low: 19, high: 24 }))
    expect(line()).toContain(`range ${formatCanonicalNumber(19, 'celsius')} – ${formatCanonicalNumber(24, 'celsius')}`)
    expect(line()).not.toContain('set to')
  })

  it('names no setpoint in auto mode when the device declares no range', () => {
    renderTile(rangeThermostat('auto', null))
    expect(line()).toBe(`Auto · room ${formatCanonicalNumber(22, 'celsius')}`)
  })

  it('colours the tile by the reported running state', () => {
    const idle = renderTile(thermostat('heat', 'idle', 26, 19))
    const idleChip = chipColour()
    idle.unmount()
    renderTile(thermostat('heat', 'heat', 18, 21))

    expect(chipColour()).not.toBe(idleChip)
  })
})

describe('a reading that is not the device\'s main quantity is named', () => {
  it('does not headline a diagnostic reading such as a battery voltage', () => {
    renderTile(
      reachableTile('Sensor', [readingCap('sensor.voltage', 'Voltage', 'volt')], { 'sensor.voltage': numberState(3) }),
    )
    expect(screen.getByTestId('basic-device-state').textContent).toBe('Online')
  })

  it('names a soil moisture percentage', () => {
    renderTile(
      reachableTile(
        'Sensor',
        [readingCap('sensor.soilMoisture', 'Soil Moisture', 'percent'), readingCap('sensor.temperature', 'Temperature', 'celsius')],
        { 'sensor.soilMoisture': numberState(100), 'sensor.temperature': numberState(21) },
      ),
    )
    expect(screen.getByTestId('basic-device-state').textContent).toBe(`Soil moisture ${formatCanonicalNumber(100, 'percent')}`)
  })

  it('leaves the temperature of a thermometer bare', () => {
    renderTile(
      reachableTile('Sensor', [readingCap('sensor.temperature', 'Temperature', 'celsius')], {
        'sensor.temperature': numberState(21),
      }),
    )
    expect(screen.getByTestId('basic-device-state').textContent).toBe(formatCanonicalNumber(21, 'celsius'))
  })
})

describe('a button or scene tile says its last press', () => {
  function remote(lastEvent?: Record<string, unknown>, lastRotation?: Record<string, unknown>): TypedDeviceSummary {
    return buildDevice({
      deviceType: 'SceneController',
      availabilityDescriptor: {
        deviceType: 'SceneController',
        capabilities: [channelCap('scenecontroller.channels', 'Buttons', [{ index: 0, label: 'Movie' }])],
      },
      canonicalState: {},
      lastEvent,
      lastRotation,
    })
  }
  const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()
  const line = () => screen.getByTestId('basic-device-state').textContent

  it('says No recent presses for a device with no stored press', () => {
    renderTile(remote())
    expect(line()).toBe('No recent presses')
  })

  it('says its last press for a reachable remote that declares nothing and holds no state', () => {
    renderTile(
      buildDevice({
        deviceType: 'SceneController',
        availabilityDescriptor: null,
        canonicalState: null,
        lastEvent: { occurredAtUtc: minutesAgo(5), buttonIndex: 1 },
      }),
    )
    expect(line()).toBe('Button 2 pressed · 5 min ago')
    expect(screen.getByTestId('basic-device-tile').getAttribute('data-unavailable')).toBe('false')
  })

  it('names the button and how long ago from the stored press', () => {
    renderTile(remote({ occurredAtUtc: minutesAgo(5), buttonIndex: 0 }))
    expect(line()).toBe('Movie pressed · 5 min ago')
  })

  it('falls back to the button\'s position when the descriptor does not name it', () => {
    renderTile(remote({ occurredAtUtc: minutesAgo(5), buttonIndex: 3 }))
    expect(line()).toBe('Button 4 pressed · 5 min ago')
  })

  it('picks up a press that arrives while the tile is on screen', async () => {
    renderTile(remote())
    act(() => {
      window.dispatchEvent(
        new CustomEvent(`reeve:deviceEvent:${DEVICE_ID}`, {
          detail: { deviceId: DEVICE_ID, eventType: 'button', payload: { buttonIndex: 0 }, occurredAtUtc: new Date().toISOString() },
        }),
      )
    })
    await waitFor(() => expect(line()).toBe('Movie pressed · just now'))
  })

  it('says which way and how far a dial turned from the stored rotation', () => {
    renderTile(remote(undefined, { occurredAtUtc: minutesAgo(5), buttonIndex: 0, steps: -2 }))
    expect(line()).toBe('Movie rotated -2 · 5 min ago')
  })

  it.each([
    [2, 5, 'Movie pressed · 2 min ago'],
    [5, 2, 'Movie rotated +1 · 2 min ago'],
  ])('shows whichever of the press and the rotation is newer', (pressed, turned, expected) => {
    renderTile(remote(
      { occurredAtUtc: minutesAgo(pressed), buttonIndex: 0 },
      { occurredAtUtc: minutesAgo(turned), buttonIndex: 0, steps: 1 },
    ))
    expect(line()).toBe(expected)
  })

  it('takes the type and steps of a rotation that arrives while the tile is on screen', async () => {
    renderTile(remote())
    act(() => {
      window.dispatchEvent(
        new CustomEvent(`reeve:deviceEvent:${DEVICE_ID}`, {
          detail: { deviceId: DEVICE_ID, eventType: 'dial.rotated', payload: { buttonIndex: 3, steps: 3 }, occurredAtUtc: new Date().toISOString() },
        }),
      )
    })
    await waitFor(() => expect(line()).toBe('Dial 4 rotated +3 · just now'))
  })

  it('does not take a dial rotation for a press', () => {
    renderTile(remote({ occurredAtUtc: minutesAgo(5), buttonIndex: 0 }))
    act(() => {
      window.dispatchEvent(
        new CustomEvent(`reeve:deviceEvent:${DEVICE_ID}`, {
          detail: { deviceId: DEVICE_ID, eventType: 'dial.rotated', payload: { buttonIndex: 0, steps: 1 }, occurredAtUtc: new Date().toISOString() },
        }),
      )
    })
    expect(line()).toBe('Movie rotated +1 · just now')
  })
})

describe('a lifetime energy counter never heads a tile', () => {
  it('speaks the power reading, not the counter, even when the counter is declared first', () => {
    renderTile(
      sensorTile(
        [readingCap('sensor.energy', 'Energy', 'watt_hour'), readingCap('sensor.power', 'Power', 'watt')],
        { 'sensor.energy': numberState(1_376_760), 'sensor.power': numberState(40) },
      ),
    )

    const state = screen.getByTestId('basic-device-state')
    expect(state).toHaveTextContent('40 W')
    expect(state).not.toHaveTextContent(/kWh|1,376|1 376/)
  })

  it('says nothing about energy for a meter that reports only its counter', () => {
    renderTile(sensorTile([readingCap('sensor.energy', 'Energy', 'watt_hour')], { 'sensor.energy': numberState(1_376_760) }))

    expect(screen.getByTestId('basic-device-state')).not.toHaveTextContent(/kWh|Wh/)
  })
})

describe('DeviceTile alarms of smoke, carbon monoxide and gas detectors', () => {
  const alarmStateCap: CapabilityAvailability = {
    key: 'smokecodetector.alarmState',
    kind: CapabilityKind.Enum,
    controllable: false,
    label: 'Alarm state',
    isCritical: false,
    allowedTokens: ['normal', 'warning', 'critical'],
  }

  function smokeCo(smoke: boolean, co: boolean, alarm: string | null, chosen: boolean): TypedDeviceSummary {
    return buildDevice({
      deviceType: 'SmokeCoDetector',
      basicTilePreferences: chosen
        ? { quickAction: 'auto', stateLine: ['smokecodetector.batteryLevel'], visibility: 'auto' }
        : null,
      availabilityDescriptor: {
        deviceType: 'SmokeCoDetector',
        capabilities: [
          toggleCap('smokecodetector.smokeDetected', 'Smoke detected', false),
          toggleCap('smokecodetector.coDetected', 'CO detected', false),
          numberCap('smokecodetector.batteryLevel', 'Battery', 'percent'),
          ...(alarm === null ? [] : [alarmStateCap]),
        ],
      },
      canonicalState: {
        'smokecodetector.smokeDetected': toggleState(smoke),
        'smokecodetector.coDetected': toggleState(co),
        'smokecodetector.batteryLevel': numberState(90),
        ...(alarm === null ? {} : { 'smokecodetector.alarmState': { kind: CapabilityKind.Enum, text: alarm } }),
      },
    })
  }

  const cases = [
    { name: 'carbon monoxide without an alarm state', smoke: false, co: true, alarm: null, line: 'CO' },
    { name: 'carbon monoxide with a normal alarm state', smoke: false, co: true, alarm: 'normal', line: 'CO' },
    { name: 'carbon monoxide with a warning alarm state', smoke: false, co: true, alarm: 'warning', line: 'CO · Warning' },
    { name: 'a warning alarm state with no detection', smoke: false, co: false, alarm: 'warning', line: 'Warning' },
    { name: 'a critical alarm state with no detection', smoke: false, co: false, alarm: 'critical', line: 'Critical' },
    { name: 'smoke and carbon monoxide', smoke: true, co: true, alarm: null, line: 'Smoke · CO' },
    { name: 'all clear', smoke: false, co: false, alarm: null, line: 'Clear' },
  ]

  it.each(cases)('reads $name', ({ smoke, co, alarm, line }) => {
    renderTile(smokeCo(smoke, co, alarm, false))

    expect(screen.getByTestId('basic-device-state').textContent).toBe(line)
  })

  it.each(cases)('keeps $name before a chosen battery', ({ smoke, co, alarm, line }) => {
    renderTile(smokeCo(smoke, co, alarm, true))

    expect(screen.getByTestId('basic-device-state').textContent).toMatch(new RegExp(`^${line} · Battery 90`))
  })

  it.each([
    { co: true, alarm: 'normal', line: 'CO' },
    { co: true, alarm: 'critical', line: 'CO · Critical' },
    { co: false, alarm: 'normal', line: 'Clear · Normal' },
  ])('reads a chosen $alarm alarm state with carbon monoxide $co', ({ co, alarm, line }) => {
    const device = smokeCo(false, co, alarm, false)

    renderTile({
      ...device,
      basicTilePreferences: { quickAction: 'auto', stateLine: ['smokecodetector.alarmState'], visibility: 'auto' },
    })

    expect(screen.getByTestId('basic-device-state').textContent).toBe(line)
  })

  function sensorWith(toggles: Record<string, boolean>, chosen: string[]): TypedDeviceSummary {
    return buildDevice({
      deviceType: 'Sensor',
      basicTilePreferences: { quickAction: 'auto', stateLine: chosen, visibility: 'auto' },
      availabilityDescriptor: {
        deviceType: 'Sensor',
        capabilities: Object.keys(toggles).map((key) => toggleCap(key, key, false)),
      },
      canonicalState: Object.fromEntries(Object.entries(toggles).map(([key, value]) => [key, toggleState(value)])),
    })
  }

  it.each(['sensor.tamperDetected', 'sensor.batteryLow'])('does not speak a chosen false %s beside a leak', (chosen) => {
    renderTile(sensorWith({ 'sensor.leakDetected': true, [chosen]: false }, [chosen]))

    expect(screen.getByTestId('basic-device-state').textContent).toBe('Wet')
  })

  it('keeps a chosen false reading beside an open contact', () => {
    renderTile(sensorWith({ 'sensor.contactOpen': true, 'sensor.motionDetected': false }, ['sensor.motionDetected']))

    expect(screen.getByTestId('basic-device-state').textContent).toBe('Open · Clear')
  })

  function tamperedSensor(chosen: boolean): TypedDeviceSummary {
    return buildDevice({
      deviceType: 'Sensor',
      basicTilePreferences: chosen
        ? { quickAction: 'auto', stateLine: ['sensor.motionDetected'], visibility: 'auto' }
        : null,
      availabilityDescriptor: {
        deviceType: 'Sensor',
        capabilities: [
          toggleCap('sensor.motionDetected', 'Motion', false),
          toggleCap('sensor.tamperDetected', 'Tamper', false),
        ],
      },
      canonicalState: { 'sensor.motionDetected': toggleState(false), 'sensor.tamperDetected': toggleState(true) },
    })
  }

  it('names the sensor detection that is true, without the one that is false', () => {
    renderTile(tamperedSensor(false))

    expect(screen.getByTestId('basic-device-state').textContent).toBe('Tamper')
  })

  it('keeps a false detection the household chose', () => {
    renderTile(tamperedSensor(true))

    expect(screen.getByTestId('basic-device-state').textContent).toBe('Tamper · Clear')
  })
})
