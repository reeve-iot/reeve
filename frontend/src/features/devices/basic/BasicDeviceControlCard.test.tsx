import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import type React from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { server } from '../../../test/server'

import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { createGlobalMutationCache } from '../../../lib/queryClient'
import { AppThemeProvider } from '../../../lib/theme-provider'
import type { AutomationNotification } from '../../realtime/useDataHub'
import * as cameraMedia from '../camera/useCameraMedia'
import { DeviceControlPanel } from '../DeviceControlPanel'
import { DeviceCategory } from '../deviceCategory'
import { DrawerPresentationContext } from '../controls/drawerPresentation'
import { BasicDeviceControlCard } from './BasicDeviceControlCard'
import { COMMAND_FAILURE_COPY } from './commandFailureCopy'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

beforeEach(() => {
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

const DEVICE_ID = '11111111-2222-3333-4444-555555555555'

const FRESH_ISO = () => new Date(Date.now() - 60_000).toISOString()
const STALE_ISO = () => new Date(Date.now() - 48 * 60 * 60 * 1000).toISOString()
const ORPHANED = { availability: 'Orphaned' } as const

const switchChannelsCap: CapabilityAvailability = {
  key: 'switch.channels',
  kind: CapabilityKind.Channel,
  controllable: true,
  label: 'Channels',
  channels: [{ number: 0, sourceId: null, label: 'Left' , controllable: true }],
}

const lightIsOnCap: CapabilityAvailability = {
  key: 'light.isOn',
  kind: CapabilityKind.Toggle,
  controllable: true,
  label: 'On',
}

const coverPositionCap: CapabilityAvailability = {
  key: 'cover.position',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Position',
  unit: 'percent',
  min: 0,
  max: 100,
}

const coverDeviceClassCap: CapabilityAvailability = {
  key: 'cover.deviceClass',
  kind: CapabilityKind.Enum,
  controllable: false,
  label: 'Device Class',
  allowedTokens: ['garage'],
}

const coverState: Record<string, CanonicalCapabilityStateValue | null> = {
  'cover.position': { kind: CapabilityKind.Number, number: 0 },
  'cover.deviceClass': { kind: CapabilityKind.Enum, text: 'garage' },
}

const switchState: Record<string, CanonicalCapabilityStateValue | null> = {
  'switch.channels[0].isOn': { kind: CapabilityKind.Toggle, toggle: false },
}

const lightColorCap: CapabilityAvailability = {
  key: 'light.color',
  kind: CapabilityKind.Color,
  controllable: true,
  label: 'Colour',
}

const lightState: Record<string, CanonicalCapabilityStateValue | null> = {
  'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
  'light.color': { kind: CapabilityKind.Color, color: { red: 255, green: 128, blue: 0, model: 0 } },
}

const sensorTemperatureCap: CapabilityAvailability = {
  key: 'sensor.temperature',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'Temperature',
  unit: 'celsius',
}

const sensorState: Record<string, CanonicalCapabilityStateValue | null> = {
  'sensor.temperature': { kind: CapabilityKind.Number, number: 21.5 },
}

const gasConcentrationCap: CapabilityAvailability = {
  key: 'gasdetector.gasConcentration',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'Gas concentration',
  unit: 'ppm',
}

const gasDetectorState: Record<string, CanonicalCapabilityStateValue | null> = {
  'gasdetector.gasConcentration': { kind: CapabilityKind.Number, number: 12 },
}

const sceneControllerBatteryCap: CapabilityAvailability = {
  key: 'scenecontroller.batteryLevel',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'Battery',
  unit: 'percent',
}

const sceneControllerState: Record<string, CanonicalCapabilityStateValue | null> = {
  'scenecontroller.batteryLevel': { kind: CapabilityKind.Number, number: 42 },
}

function makeDevice(overrides: Partial<TypedDeviceSummary> = {}): TypedDeviceSummary {
  return {
    id: DEVICE_ID,
    deviceType: 'Switch',
    sourceId: '0x00124b0022aa55bb',
    friendlyName: 'Kitchen switch',
    roomId: '99999999-8888-7777-6666-555555555555',
    roomName: 'Larder',
    availability: 'Online',
    capturedAtUtc: FRESH_ISO(),
    lastSeenAtUtc: FRESH_ISO(),
    freshness: 'Stale',
    isControllable: true,
    effectiveAccess: {
      deviceId: DEVICE_ID,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    availabilityDescriptor: { deviceType: 'Switch', capabilities: [switchChannelsCap] },
    canonicalState: switchState,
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
    ...overrides,
  } as unknown as TypedDeviceSummary
}

function renderCard(ui: React.ReactElement) {
  const client = new QueryClient({
    mutationCache: createGlobalMutationCache(),
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(
    <QueryClientProvider client={client}>
      <AppThemeProvider>{ui}</AppThemeProvider>
    </QueryClientProvider>,
  )
}

function captureNotifications(): { events: AutomationNotification[]; stop: () => void } {
  const events: AutomationNotification[] = []
  const listener = (event: Event) => {
    events.push((event as CustomEvent<AutomationNotification>).detail)
  }
  window.addEventListener('reeve:notification', listener)
  return { events, stop: () => window.removeEventListener('reeve:notification', listener) }
}

describe('reuse of the existing capability controls', () => {
  it('composes the existing switch control, wired to the canonical command path', async () => {
    const user = setupUser()
    renderCard(<BasicDeviceControlCard device={makeDevice()} />)

    expect(screen.getByRole('heading', { name: 'Control' })).toBeInTheDocument()

    const toggle = screen.getByTestId('device-toggle-input')
    expect(toggle).toBeEnabled()

    await user.click(toggle)
    expect(apiClient.devices.sendCanonicalCommand).toHaveBeenCalledTimes(1)
  })

  it('composes the existing light control, with the device id in the ONE recorded attribute only', () => {
    renderCard(
      <BasicDeviceControlCard
        device={makeDevice({
          deviceType: 'Light',
          availabilityDescriptor: { deviceType: 'Light', capabilities: [lightIsOnCap, lightColorCap] },
          canonicalState: lightState,
        } as Partial<TypedDeviceSummary>)}
      />,
    )

    expect(screen.getByTestId(`device-control-${DEVICE_ID}`)).toBeInTheDocument()
    expect(screen.getByTestId('device-toggle-input')).toBeEnabled()

    const picker = screen.getByTestId('color-picker-input')
    expect(screen.getByLabelText('Colour')).toBe(picker)
    expect(picker.getAttribute('id') ?? '', 'the label association id interpolates the device id').not.toContain(
      DEVICE_ID,
    )

    expectNoneRendered(TECHNICAL_FIELDS, 'technical field')
  })

  it("speaks no raw canonical deviceClass token in the cover chip's accessible name", () => {
    renderCard(
      <BasicDeviceControlCard
        device={makeDevice({
          deviceType: 'Cover',
          availabilityDescriptor: {
            deviceType: 'Cover',
            capabilities: [coverPositionCap, coverDeviceClassCap],
          },
          canonicalState: coverState,
        } as Partial<TypedDeviceSummary>)}
      />,
    )

    expect(screen.getByText('Garage door')).toBeInTheDocument()
    expect(screen.getByLabelText('Device class: Garage door')).toBeInTheDocument()
    expect(screen.queryByLabelText('Device class: garage')).toBeNull()

    expect(document.body.innerHTML, 'the raw cover.deviceClass token reached a Basic surface').not.toContain(
      'garage',
    )
  })

  it('renders no raw/unmapped properties even though the summary carries one', () => {
    renderCard(<BasicDeviceControlCard device={makeDevice()} />)

    expect(screen.queryByText(/Unmapped Properties/i)).not.toBeInTheDocument()
    expect(screen.queryByText('Link quality')).not.toBeInTheDocument()
    expect(document.body.textContent ?? '').not.toContain('linkquality')
  })

  it('leaks no technical field', () => {
    renderCard(<BasicDeviceControlCard device={makeDevice()} />)

    expectNoneRendered(TECHNICAL_FIELDS, 'technical field')
  })
})

const TECHNICAL_FIELDS = [
  DEVICE_ID,
  '0x00124b0022aa55bb',
  'reeve.zigbee2mqtt',
  'Zigbee2MQTT',
  'linkquality',
  'Larder',
  '99999999-8888-7777-6666-555555555555',
] as const

const UNAVAILABILITY_VOCABULARY = [
  'Stale',
  'stale',
  'Fresh',
  'fresh',
  'Offline',
  'offline',
  'Orphaned',
  'orphaned',
  'Last state shown',
  'unreachable',
] as const

const STATE_VALUE_NOT_FRESHNESS_TOKEN = ['Unknown', 'unknown'] as const

function expectNoFreshnessTokenInTheAvailabilityRegion() {
  const region = screen.queryByTestId('basic-control-unavailable')
  if (region === null) return
  const scoped = [region.textContent ?? '', ...Array.from(region.querySelectorAll('*')).flatMap((el) =>
    Array.from(el.attributes).map((a) => a.value),
  )].join('\n')
  for (const token of STATE_VALUE_NOT_FRESHNESS_TOKEN) {
    expect(scoped, `a freshness token reached the unavailability region: ${token}`).not.toContain(token)
  }
}

const EXPECTED_ID_ATTRIBUTES: { attribute: string; value: string }[] = [
  { attribute: 'data-testid', value: `device-control-${DEVICE_ID}` },
]

function sweptSurface(): string {
  const parts: string[] = [document.body.textContent ?? '']
  for (const element of document.body.querySelectorAll('*')) {
    for (const { name, value } of Array.from(element.attributes)) {
      const excepted = EXPECTED_ID_ATTRIBUTES.some(
        (allowed) => allowed.attribute === name && allowed.value === value,
      )
      if (!excepted) parts.push(value)
    }
  }
  return parts.join('\n')
}

function expectNoneRendered(banned: readonly string[], what: string) {
  const rendered = sweptSurface()
  for (const token of banned) {
    expect(rendered, `${what} leaked into the Control card: ${token}`).not.toContain(token)
  }
}

function expectOneNeutralUnavailabilityLabel() {
  expect(screen.getByTestId('basic-control-unavailable')).toHaveTextContent('Unavailable')

  const text = document.body.textContent ?? ''
  expect(text.split('Unavailable').length - 1, 'the card renders more than one unavailability label').toBe(1)

  expect(screen.queryByTestId('offline-badge')).not.toBeInTheDocument()
  expectNoneRendered(TECHNICAL_FIELDS, 'technical field')
  expectNoneRendered(UNAVAILABILITY_VOCABULARY, 'operator availability vocabulary')
}

describe('unavailability', () => {
  it('renders an inert control for an Orphaned device, with the neutral label and no freshness token', () => {
    renderCard(<BasicDeviceControlCard device={makeDevice({ ...ORPHANED })} />)

    expect(screen.getByTestId('device-toggle-input')).toBeDisabled()

    expectOneNeutralUnavailabilityLabel()
  })

  it('keeps an Unknown-availability device with a state live', () => {
    renderCard(<BasicDeviceControlCard device={makeDevice({ availability: 'Unknown' })} />)

    expect(screen.queryByTestId('basic-control-unavailable')).not.toBeInTheDocument()
  })

  it('keeps a quiet Online switch live however old its last report is', () => {
    renderCard(
      <BasicDeviceControlCard
        device={makeDevice({ availability: 'Online', capturedAtUtc: STALE_ISO(), lastSeenAtUtc: STALE_ISO() })}
      />,
    )

    expect(screen.queryByTestId('basic-control-unavailable')).not.toBeInTheDocument()
  })

  it.each([
    ['availability Offline', { availability: 'Offline' }],
    ['availability Orphaned', { availability: 'Orphaned' }],
  ])('treats %s as unavailable, with one neutral label and no operator chrome', (_name, overrides) => {
    renderCard(<BasicDeviceControlCard device={makeDevice(overrides as Partial<TypedDeviceSummary>)} />)

    expect(screen.getByTestId('device-toggle-input')).toBeDisabled()
    expectOneNeutralUnavailabilityLabel()
  })

  it('treats a device with no canonical state as unavailable', () => {
    renderCard(<BasicDeviceControlCard device={makeDevice({ canonicalState: null })} />)

    expectOneNeutralUnavailabilityLabel()
  })

  it.each(['SmokeCoDetector', 'GasDetector'])('gives an unavailable %s one unavailability label, and no safe verdict', (deviceType) => {
    renderCard(
      <BasicDeviceControlCard
        device={makeDevice({ deviceType, availability: 'Offline', availabilityDescriptor: null, canonicalState: null } as Partial<TypedDeviceSummary>)}
      />,
    )

    expectOneNeutralUnavailabilityLabel()
    expect(screen.queryByText('Safe')).not.toBeInTheDocument()
  })

  it('explains an unavailable control without naming which arm fired', () => {
    renderCard(<BasicDeviceControlCard device={makeDevice({ availability: 'Offline' })} />)

    expect(screen.getByText('Controls are turned off until this device reports again.')).toBeInTheDocument()
    expect(document.body.textContent ?? '').not.toContain('The last reading is not current')
  })

  it("an unavailable device's control commands nothing when clicked", async () => {
    const user = setupUser({ pointerEventsCheck: 0 })
    renderCard(<BasicDeviceControlCard device={makeDevice({ ...ORPHANED })} />)

    await user.click(screen.getByTestId('device-toggle-input'))

    expect(apiClient.devices.sendCanonicalCommand).not.toHaveBeenCalled()
  })

  it('renders no unavailability label for a live device', () => {
    renderCard(<BasicDeviceControlCard device={makeDevice()} />)

    expect(screen.queryByTestId('basic-control-unavailable')).not.toBeInTheDocument()
    expect(screen.queryByText('Unavailable')).not.toBeInTheDocument()
  })

  it('keeps a view-only device inert even while it is perfectly available', () => {
    renderCard(
      <BasicDeviceControlCard
        device={makeDevice({
          effectiveAccess: {
            deviceId: DEVICE_ID,
            canView: true,
            canControl: false,
            resolutionSource: 'RolePermissions',
            overrideMode: null,
          },
        } as Partial<TypedDeviceSummary>)}
      />,
    )

    expect(screen.queryByTestId('basic-control-unavailable')).not.toBeInTheDocument()
    expect(screen.getByTestId('device-toggle-input')).toBeDisabled()
  })
})

describe('the unavailable dim on a device with no affordance to disable', () => {
  function dimmedElements(): Element[] {
    const card = screen.getByTestId('basic-control-card')
    return [...card.querySelectorAll('*')].filter(
      (element) => window.getComputedStyle(element).opacity === '0.5',
    )
  }

  const READ_ONLY_SHAPES: [string, Partial<TypedDeviceSummary>, string][] = [
    [
      'a Sensor',
      {
        deviceType: 'Sensor',
        availabilityDescriptor: { deviceType: 'Sensor', capabilities: [sensorTemperatureCap] },
        canonicalState: sensorState,
        ...ORPHANED,
      } as Partial<TypedDeviceSummary>,
      'sensor-temperature',
    ],
    [
      'a GasDetector',
      {
        deviceType: 'GasDetector',
        availabilityDescriptor: { deviceType: 'GasDetector', capabilities: [gasConcentrationCap] },
        canonicalState: gasDetectorState,
        ...ORPHANED,
      } as Partial<TypedDeviceSummary>,
      'gas-concentration',
    ],
    [
      'a SceneController',
      {
        deviceType: 'SceneController',
        availabilityDescriptor: {
          deviceType: 'SceneController',
          capabilities: [sceneControllerBatteryCap],
        },
        canonicalState: sceneControllerState,
        ...ORPHANED,
      } as Partial<TypedDeviceSummary>,
      'basic-control-card',
    ],
  ]

  it.each(READ_ONLY_SHAPES)(
    'dims the reading of %s whose source binding is gone',
    (_name, shape, readingTestId) => {
      renderCard(
        <BasicDeviceControlCard
          device={makeDevice({ ...shape } as Partial<TypedDeviceSummary>)}
        />,
      )

      expect(screen.getByTestId(readingTestId)).toBeInTheDocument()

      expect(screen.getByTestId('basic-control-unavailable')).toHaveTextContent('Unavailable')

      const panel = screen.getByTestId('basic-control-panel')

      expect(dimmedElements(), 'more than one layer of dimming for one verdict').toEqual([panel])
    },
  )

  it.each([{ silent: true }, { availability: 'Offline' }, { canonicalState: null }])(
    'says Unavailable once above a leak sensor that makes no claim: %o',
    (state) => {
      const leakCap: CapabilityAvailability = { key: 'sensor.leakDetected', kind: CapabilityKind.Toggle, controllable: false, label: 'Leak' }
      renderCard(
        <DrawerPresentationContext.Provider value={{ settingsTarget: null }}>
          <BasicDeviceControlCard
            device={makeDevice({
              deviceType: 'Sensor',
              availabilityDescriptor: { deviceType: 'Sensor', capabilities: [leakCap] },
              canonicalState: { 'sensor.leakDetected': { kind: CapabilityKind.Toggle, toggle: false } },
              ...state,
            } as Partial<TypedDeviceSummary>)}
          />
        </DrawerPresentationContext.Provider>,
      )

      expect(screen.getAllByText('Unavailable')).toHaveLength(1)
      expect(screen.getByTestId('sensor-leakDetected')).toHaveTextContent('Unknown')
    },
  )

  it('adds no dim of its own for an Offline device, because the panel already dims that subtree', () => {
    renderCard(
      <BasicDeviceControlCard
        device={makeDevice({
          deviceType: 'Sensor',
          availability: 'Offline',
          availabilityDescriptor: { deviceType: 'Sensor', capabilities: [sensorTemperatureCap] },
          canonicalState: sensorState,
        } as Partial<TypedDeviceSummary>)}
      />,
    )

    expect(screen.getByTestId('sensor-temperature')).toBeInTheDocument()
    expect(screen.getByTestId('basic-control-unavailable')).toHaveTextContent('Unavailable')

    const panel = screen.getByTestId('basic-control-panel')

    const dimmed = dimmedElements()
    expect(dimmed, 'the offline reading is not dimmed at all, or is dimmed twice').toHaveLength(1)
    expect(dimmed[0]).not.toBe(panel)
    expect(panel.contains(dimmed[0]), "the surviving dim is not inside the card's panel wrapper").toBe(
      true,
    )
  })
})

describe('no operator fallback copy on a Basic surface', () => {
  const CATEGORIES = [...Object.values(DeviceCategory), 'SomePluginSpecificType', ''] as const

  it.each(CATEGORIES.map((category) => [category === '' ? '<empty>' : category, category]))(
    'renders resident copy rather than the panel fallback for %s',
    (_name, deviceType) => {
      renderCard(<BasicDeviceControlCard device={makeDevice({ deviceType })} />)

      const rendered = document.body.textContent ?? ''
      expect(rendered).not.toContain('No specialized UI')
      expect(rendered).toContain('Control')
      if (deviceType !== '') {
        if (!['Light', 'Switch', 'Fan', 'Valve', 'Siren', 'Lock', 'Cover', 'Sensor'].includes(deviceType)) {
          expect(rendered, `raw device type leaked for ${deviceType}`).not.toContain(deviceType)
        }
      }
    },
  )
})

describe('the Control card never renders a heading over an empty body', () => {
  function bodyBesidesTheHeading(): string {
    const card = screen.getByTestId('basic-control-card')
    const heading = screen.getByRole('heading', { name: 'Control' })
    return (card.textContent ?? '').replace(heading.textContent ?? '', '').trim()
  }

  it.each([['Phone'], ['Car'], ['Wearable'], ['GpsTracker'], ['Presence']])(
    'answers with resident copy for a %s device whose location subject is missing',
    (deviceType) => {
      renderCard(
        <BasicDeviceControlCard
          device={makeDevice({ deviceType, locationSubject: null } as Partial<TypedDeviceSummary>)}
        />,
      )

      expect(bodyBesidesTheHeading(), 'the card rendered "Control" and nothing under it').not.toBe('')
      expect(screen.getByText('This device has no controls to show.')).toBeInTheDocument()
    },
  )

  it('still takes the control arm when the location subject is present', () => {
    renderCard(
      <BasicDeviceControlCard
        device={
          makeDevice({
            deviceType: 'Phone',
            locationSubject: {
              userId: '77777777-6666-5555-4444-333333333333',
              deviceKind: 'Phone',
              reporterLabel: null,
            },
          } as unknown as Partial<TypedDeviceSummary>)
        }
      />,
    )

    expect(screen.getByTestId('basic-control-panel')).toBeInTheDocument()
    expect(screen.queryByText('This device has no controls to show.')).not.toBeInTheDocument()
  })
})

describe('the presence map renders no freshness token on a Basic surface', () => {
  const SUBJECT_USER_ID = '80e29995-64c4-4fe1-b954-784b262c663a'

  function stubFix() {
    server.use(
      http.get('/api/locations/me/latest', () =>
        HttpResponse.json({
          userId: SUBJECT_USER_ID,
          latitude: 55.1111111,
          longitude: 18.111111,
          altitude: null,
          accuracy: 100,
          speed: null,
          heading: null,
          recordedAtUtc: '2026-08-03T08:21:54Z',
          deviceKind: 0,
          reporterLabel: null,
        }),
      ),
      http.get('/api/locations/me/history', () => HttpResponse.json([])),
      http.get('/api/locations/user/:userId/latest', () => HttpResponse.json([], { status: 403 })),
      http.get('/api/locations/user/:userId/history', () => HttpResponse.json([])),
    )
  }

  function presenceDevice() {
    return makeDevice({
      deviceType: 'Phone',
      freshness: 'stale',
      availability: 'Online',
      locationSubject: {
        userId: SUBJECT_USER_ID,
        deviceKind: 'Phone',
        reporterLabel: null,
      },
    } as unknown as Partial<TypedDeviceSummary>)
  }

  it('renders the map but not the raw freshness token', async () => {
    stubFix()

    renderCard(<BasicDeviceControlCard device={presenceDevice()} />)

    expect(await screen.findByText(/±100 m/)).toBeInTheDocument()
    expect(screen.queryByText('stale')).not.toBeInTheDocument()
  })

  it('leaves no availability vocabulary anywhere in the card, text or attribute', async () => {
    stubFix()

    renderCard(<BasicDeviceControlCard device={presenceDevice()} />)
    await screen.findByText(/±100 m/)

    expect(sweptSurface().trim().length).toBeGreaterThan(0)
    expectNoneRendered(UNAVAILABILITY_VOCABULARY, 'operator availability vocabulary')
  })
})

describe('a failed command reports in resident words', () => {
  const BACKEND_DETAIL =
    "Plugin 'reeve.zigbee2mqtt' rejected switch.channels[0].isOn for device " +
    '11111111-2222-3333-4444-555555555555: adapter session timed out'

  it('substitutes the shared resident copy for the backend detail, per status', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockRejectedValue(
      new ApiError(BACKEND_DETAIL, 403) as never,
    )

    const notifications = captureNotifications()
    try {
      renderCard(<BasicDeviceControlCard device={makeDevice()} />)
      await user.click(screen.getByTestId('device-toggle-input'))

      await waitFor(() => {
        expect(notifications.events).toHaveLength(1)
      })

      expect(notifications.events[0]?.level).toBe('error')
      expect(notifications.events[0]?.title).toBe(COMMAND_FAILURE_COPY.title)

      expect(notifications.events[0]?.message).toBe(COMMAND_FAILURE_COPY.byStatus?.[403])

      const payload = JSON.stringify(notifications.events[0])
      expect(payload, 'the backend detail reached the resident').not.toContain(BACKEND_DETAIL)
      for (const token of TECHNICAL_FIELDS) {
        expect(payload, `technical field leaked into the failure snackbar: ${token}`).not.toContain(token)
      }
    } finally {
      notifications.stop()
    }
  })

  it('leaves an Advanced-mounted control reporting the backend wording', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockRejectedValue(
      new ApiError(BACKEND_DETAIL, 403) as never,
    )

    const notifications = captureNotifications()
    try {
      const client = new QueryClient({
        mutationCache: createGlobalMutationCache(),
        defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
      })
      render(
        <QueryClientProvider client={client}>
          <AppThemeProvider>
            <DeviceControlPanel device={makeDevice()} canControl />
          </AppThemeProvider>
        </QueryClientProvider>,
      )

      await user.click(screen.getByTestId('device-toggle-input'))

      await waitFor(() => {
        expect(notifications.events).toHaveLength(1)
      })
      expect(
        notifications.events[0]?.message,
        'the resident copy became the app-wide default — every Advanced surface now hides the detail',
      ).toBe(BACKEND_DETAIL)
    } finally {
      notifications.stop()
    }
  })
})

it('bans no token the fixture legitimately renders (guards the sweeps)', () => {
  const device = makeDevice()
  const rendered = [device.friendlyName, 'Control', 'Unavailable', 'Colour', 'Garage door']

  for (const token of [...TECHNICAL_FIELDS, ...UNAVAILABILITY_VOCABULARY]) {
    for (const legitimate of rendered) {
      expect(
        legitimate ?? '',
        `the sweeps ban "${token}", which is part of "${legitimate}" — something the card is supposed ` +
          'to render. Rename the fixture field, not the copy',
      ).not.toContain(token)
    }
  }
})

const CATEGORIES_LEAKING_BANNED_VOCABULARY: readonly string[] = [
]

describe('the banned vocabulary is banned for every control category', () => {
  it('leaks nothing beyond the recorded, measured set of offenders', () => {
    const categories = Object.values(DeviceCategory)
    const offenders: string[] = []
    const rendered: string[] = []
    const silent: string[] = []

    for (const category of categories) {
      renderCard(
        <BasicDeviceControlCard
          device={makeDevice({
            deviceType: category,
            availabilityDescriptor: { deviceType: category, capabilities: [] },
          } as Partial<TypedDeviceSummary>)}
        />,
      )

      expectNoFreshnessTokenInTheAvailabilityRegion()

      const surface = sweptSurface()
      const leaked = [...TECHNICAL_FIELDS, ...UNAVAILABILITY_VOCABULARY].filter((token) =>
        surface.includes(token),
      )
      if (leaked.length > 0) offenders.push(`${category}: ${leaked.join('/')}`)

      ;(document.querySelector('[data-testid^="device-control-"]') ? rendered : silent).push(category)
      cleanup()
    }

    expect(categories.length, 'DeviceCategory is empty — this loop proves nothing').toBeGreaterThan(10)
    expect(
      rendered.length,
      `only ${rendered.length}/${categories.length} categories rendered a control, so the sweep is mostly ` +
        `the empty branch. Rendered nothing: ${silent.join(', ')}`,
    ).toBeGreaterThan(0)

    expect(offenders.map((entry) => entry.split(':')[0]).sort()).toEqual(
      [...CATEGORIES_LEAKING_BANNED_VOCABULARY].sort(),
    )
  })
})

describe('a camera in the Basic control card', () => {
  const cameraOverrides = (overrides: Partial<TypedDeviceSummary> = {}): Partial<TypedDeviceSummary> =>
    ({
      deviceType: 'Camera',
      friendlyName: 'Gate camera',
      availabilityDescriptor: null,
      canonicalState: null,
      ...overrides,
    }) as Partial<TypedDeviceSummary>

  beforeEach(() => {
    vi.spyOn(cameraMedia, 'useCameraMedia').mockReturnValue({
      kind: 'snapshot',
      webRtcUrl: null,
      socketUrl: null,
      streamUrl: null,
      snapshotUrl: '/media/snapshot',
      notice: null,
      maxViewers: 4,
      webRtcDeadlineMs: 20_000,
      streamGeneration: 0,
      onMediaError: vi.fn(),
      onMediaPlaying: vi.fn(),
      onStillLoaded: vi.fn(),
      onWebRtcFailed: vi.fn(),
    })
  })

  function insideDim(element: Element | null): boolean {
    for (let node = element; node !== null; node = node.parentElement) {
      const style = window.getComputedStyle(node)
      if (style.opacity === '0.5' || style.pointerEvents === 'none') return true
    }
    return false
  }

  const picture = () => screen.getByTestId('basic-control-card').querySelector('img')

  it('is not unavailable and leaves its picture clickable when Online with nothing declared', () => {
    renderCard(<BasicDeviceControlCard device={makeDevice(cameraOverrides())} />)

    expect(screen.queryByTestId('basic-control-unavailable')).not.toBeInTheDocument()
    expect(picture(), 'the camera rendered no picture').not.toBeNull()
    expect(insideDim(picture())).toBe(false)
  })

  it('dims the commands of an orphaned camera and leaves its picture undimmed', () => {
    renderCard(
      <BasicDeviceControlCard
        device={makeDevice(
          cameraOverrides({
            ...ORPHANED,
            availabilityDescriptor: {
              deviceType: 'Camera',
              capabilities: [{ key: 'camera.livestreamPrivacy', kind: CapabilityKind.Toggle, controllable: true, label: 'Livestream privacy' }],
            },
            canonicalState: { 'camera.livestreamPrivacy': { kind: CapabilityKind.Toggle, toggle: false } },
          } as Partial<TypedDeviceSummary>),
        )}
      />,
    )

    expect(insideDim(screen.getByTestId('capability-camera.livestreamPrivacy'))).toBe(true)
    expect(insideDim(picture())).toBe(false)
  })

  it('says Unavailable for an orphaned camera without dimming over its picture', () => {
    renderCard(<BasicDeviceControlCard device={makeDevice(cameraOverrides({ ...ORPHANED }))} />)

    expect(screen.getByTestId('basic-control-unavailable')).toHaveTextContent('Unavailable')
    expect(insideDim(picture())).toBe(false)
  })
})
