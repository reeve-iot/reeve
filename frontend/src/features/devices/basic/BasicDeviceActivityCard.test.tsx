import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import type React from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'

import type { DeviceHistoryResponse, DeviceStateEventResponse } from '../../../contracts/generated/devices'
import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { CapabilityKind, type CapabilityAvailability } from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { formatCanonicalNumber, formatCanonicalUnit } from '../controls/capabilityRendering'
import { settleQueries } from '../../../test/settle'
import { BasicDeviceActivityCard } from './BasicDeviceActivityCard'
import { OFF_LABEL, ON_LABEL } from './deviceStateWords'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const DEVICE_ID = '11111111-2222-3333-4444-555555555555'

const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()

const channelsCap: CapabilityAvailability = {
  key: 'switch.channels',
  kind: CapabilityKind.Channel,
  controllable: true,
  label: 'Channels',
  channels: [
    { number: 0, sourceId: null, label: 'Left' , controllable: true },
    { number: 1, sourceId: null, label: 'Right' , controllable: true },
  ],
}

const backlightCap: CapabilityAvailability = {
  key: 'switch.backlight',
  kind: CapabilityKind.Toggle,
  controllable: true,
  label: 'Backlight',
}

const hvacModeCap: CapabilityAvailability = {
  key: 'climate.hvacMode',
  kind: CapabilityKind.Enum,
  controllable: true,
  label: 'Mode',
  allowedTokens: ['heat', 'cool', 'fan_only'],
} as CapabilityAvailability

const targetTemperatureCap: CapabilityAvailability = {
  key: 'climate.targetTemperature',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Target temperature',
  unit: 'celsius',
  min: 5,
  max: 30,
} as CapabilityAvailability

const purifierPresetCap: CapabilityAvailability = {
  key: 'fan.preset',
  kind: CapabilityKind.OpenEnum,
  controllable: true,
  label: 'Preset',
  allowedTokens: ['Auto (silent)', 'Turbo', 'Night mode with humidifier'],
} as CapabilityAvailability

function makeDevice(overrides: Partial<TypedDeviceSummary> = {}): TypedDeviceSummary {
  return {
    id: DEVICE_ID,
    deviceType: 'Switch',
    sourceId: '0x00124b0022aa55bb',
    friendlyName: 'Kitchen switch',
    roomId: null,
    roomName: 'Kitchen',
    availability: 'Online',
    capturedAtUtc: minutesAgo(1),
    lastSeenAtUtc: minutesAgo(1),
    freshness: 'Stale',
    isControllable: true,
    effectiveAccess: {
      deviceId: DEVICE_ID,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    availabilityDescriptor: { deviceType: 'Switch', capabilities: [channelsCap, backlightCap] },
    canonicalState: {
      'switch.channels[0].isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'switch.channels[1].isOn': { kind: CapabilityKind.Toggle, toggle: false },
    },
    pluginTypeId: 'reeve.zigbee2mqtt',
    pluginDisplayName: 'Zigbee2MQTT',
    unmappedProperties: [],
    ...overrides,
  } as unknown as TypedDeviceSummary
}

function event(overrides: Partial<DeviceStateEventResponse> & { id: string }): DeviceStateEventResponse {
  return {
    occurredAtUtc: minutesAgo(5),
    stateProperty: 'switch.channels[0].isOn',
    previousValue: 'false',
    newValue: 'true',
    eventSource: 'reeve.zigbee2mqtt',
    ...overrides,
  } as DeviceStateEventResponse
}

function stubHistory(
  stateEvents: DeviceStateEventResponse[],
  window: { fromUtc?: string | null; toUtc?: string | null } = {},
) {
  return vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue({
    deviceId: DEVICE_ID,
    fromUtc: window.fromUtc === undefined ? minutesAgo(1440) : window.fromUtc,
    toUtc: window.toUtc === undefined ? new Date().toISOString() : window.toUtc,
    telemetry: [],
    stateEvents,
  } as unknown as DeviceHistoryResponse as never)
}

let activeClient: QueryClient | null = null
function renderCard(ui: React.ReactElement) {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  activeClient = client
  return render(
    <QueryClientProvider client={client}>
      <AppThemeProvider>{ui}</AppThemeProvider>
    </QueryClientProvider>,
  )
}

async function settled(request: ReturnType<typeof stubHistory>) {
  await waitFor(() => expect(request).toHaveBeenCalled())
  if (!activeClient) throw new Error('settled() needs a card rendered through renderCard')
  await settleQueries(activeClient)
}

describe('rows', () => {
  it('lists state events newest-first even when the server does not', async () => {
    stubHistory([
      event({ id: 'aaaaaaa1-0000-0000-0000-000000000001', occurredAtUtc: minutesAgo(600), newValue: 'false' }),
      event({ id: 'aaaaaaa1-0000-0000-0000-000000000002', occurredAtUtc: minutesAgo(3), newValue: 'true' }),
      event({
        id: 'aaaaaaa1-0000-0000-0000-000000000003',
        occurredAtUtc: minutesAgo(90),
        stateProperty: 'switch.backlight',
        newValue: 'false',
      }),
    ])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    const rows = await screen.findAllByTestId('basic-activity-row')
    expect(rows).toHaveLength(3)
    expect(rows.map((row) => row.textContent)).toEqual([
      'Left · Turned on3 min ago',
      'Backlight · Off1 hr ago',
      'Left · Turned off10 hr ago',
    ])
  })

  it('names a gang the way the tile names it, from the descriptor', async () => {
    stubHistory([
      event({ id: 'bbbbbbb1-0000-0000-0000-000000000001', stateProperty: 'switch.channels[1].isOn', newValue: 'true' }),
    ])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    const row = await screen.findByTestId('basic-activity-row')
    expect(row).toHaveTextContent('Right · Turned on')
    expect(row, 'the raw canonical key reached a resident surface').not.toHaveTextContent('channels[1]')
  })

  it('renders an enum token in the same words as every other surface', async () => {
    stubHistory([
      event({
        id: 'ddddddd1-0000-0000-0000-000000000001',
        stateProperty: 'climate.hvacMode',
        newValue: 'fan_only',
      }),
    ])
    renderCard(
      <BasicDeviceActivityCard
        device={makeDevice({
          availabilityDescriptor: {
            deviceType: 'Switch',
            capabilities: [channelsCap, backlightCap, hvacModeCap],
          },
        } as Partial<TypedDeviceSummary>)}
      />,
    )

    const row = await screen.findByTestId('basic-activity-row')
    expect(row).toHaveTextContent('Mode · Fan only')
    expect(row, 'the raw snake_case token reached a resident surface').not.toHaveTextContent('fan_only')
    expect(row, 'the key was humanised instead of the declared label being used').not.toHaveTextContent(
      'Hvac',
    )
  })

  it('renders the label alone when the event reports no new value', async () => {
    stubHistory([
      event({ id: 'eeeeeee1-0000-0000-0000-000000000001', stateProperty: 'switch.backlight', newValue: null }),
    ])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    const row = await screen.findByTestId('basic-activity-row')
    expect(row).toHaveTextContent('Backlight')
    expect(row, 'a dangling separator was rendered for a value-less event').not.toHaveTextContent('·')
  })

  it('bounds the list and SAYS it did', async () => {
    stubHistory(
      Array.from({ length: 14 }, (_unused, index) =>
        event({
          id: `fffffff1-0000-0000-0000-0000000000${String(index).padStart(2, '0')}`,
          occurredAtUtc: minutesAgo(index + 1),
        }),
      ),
    )
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    const rows = await screen.findAllByTestId('basic-activity-row')
    expect(rows).toHaveLength(10)
    expect(screen.getByText('Showing the 10 most recent changes.')).toBeInTheDocument()
  })

  it('keeps an event with no timestamp last, and still renders it', async () => {
    stubHistory([
      event({ id: 'iiiiiii1-0000-0000-0000-000000000001', occurredAtUtc: null, stateProperty: 'switch.backlight' }),
      event({ id: 'iiiiiii1-0000-0000-0000-000000000002', occurredAtUtc: minutesAgo(400), newValue: 'false' }),
      event({ id: 'iiiiiii1-0000-0000-0000-000000000003', occurredAtUtc: minutesAgo(2) }),
    ])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    const rows = await screen.findAllByTestId('basic-activity-row')
    expect(rows.map((row) => row.textContent)).toEqual([
      'Left · Turned on2 min ago',
      'Left · Turned off6 hr ago',
      'Backlight · Onnever',
    ])
  })

  it('never stamps a row with a negative span when the device clock is behind the server', async () => {
    stubHistory([
      event({ id: 'jjjjjjj1-0000-0000-0000-000000000001', occurredAtUtc: minutesAgo(-0.75), newValue: 'true' }),
      event({
        id: 'jjjjjjj1-0000-0000-0000-000000000002',
        occurredAtUtc: minutesAgo(-120),
        stateProperty: 'switch.backlight',
        newValue: 'false',
      }),
      event({ id: 'jjjjjjj1-0000-0000-0000-000000000003', occurredAtUtc: minutesAgo(4), newValue: 'false' }),
    ])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    const rows = await screen.findAllByTestId('basic-activity-row')
    expect(rows.map((row) => row.textContent)).toEqual([
      'Backlight · Offjust now',
      'Left · Turned onjust now',
      'Left · Turned off4 min ago',
    ])
    expect(
      document.body.textContent ?? '',
      'a negative relative timestamp reached the Recent activity card',
    ).not.toMatch(/-\d+\s*(min|hr|days?)/)
  })

  it('says nothing about truncation when nothing was truncated', async () => {
    stubHistory([event({ id: 'ggggggg1-0000-0000-0000-000000000001' })])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    await screen.findByTestId('basic-activity-row')
    expect(screen.queryByText(/Showing the/)).not.toBeInTheDocument()
  })
})

describe('power changes read as what happened', () => {
  const lightCap: CapabilityAvailability = {
    key: 'light.isOn',
    kind: CapabilityKind.Toggle,
    controllable: true,
    label: 'Power',
  }
  const motionCap: CapabilityAvailability = {
    key: 'camera.motion',
    kind: CapabilityKind.Toggle,
    controllable: false,
    label: 'Motion',
  }
  const singleSocketCap: CapabilityAvailability = {
    key: 'outlet.channels',
    kind: CapabilityKind.Channel,
    controllable: true,
    label: 'Socket',
    channels: [{ number: 0, sourceId: null, label: 'Socket', controllable: true }],
  }
  const gangsCap: CapabilityAvailability = {
    key: 'outlet.channels',
    kind: CapabilityKind.Channel,
    controllable: true,
    label: 'Socket',
    channels: [
      { number: 1, sourceId: null, label: '', controllable: true },
      { number: 2, sourceId: null, label: '', controllable: true },
    ],
  }

  const withCapabilities = (capabilities: CapabilityAvailability[]) =>
    makeDevice({
      availabilityDescriptor: { deviceType: 'Light', capabilities },
    } as Partial<TypedDeviceSummary>)

  it.each([
    ['true', 'Turned on'],
    ['false', 'Turned off'],
  ])('a device with one power key says only %s', async (newValue, expected) => {
    stubHistory([event({ id: 'p0000001-0000-0000-0000-000000000001', stateProperty: 'light.isOn', newValue, occurredAtUtc: minutesAgo(10) })])
    renderCard(<BasicDeviceActivityCard device={withCapabilities([lightCap])} />)

    const row = await screen.findByTestId('basic-activity-row')
    expect(row.textContent).toBe(`${expected}10 min ago`)
  })

  it('a single socket gang is the lone power key, so it says only Turned on', async () => {
    stubHistory([event({ id: 'p0000002-0000-0000-0000-000000000001', stateProperty: 'outlet.channels[0].isOn' })])
    renderCard(<BasicDeviceActivityCard device={withCapabilities([singleSocketCap])} />)

    const row = await screen.findByTestId('basic-activity-row')
    expect(row).toHaveTextContent(/^Turned on/)
    expect(row).not.toHaveTextContent('·')
  })

  it('one of several gangs keeps its own position beside the action', async () => {
    stubHistory([event({ id: 'p0000003-0000-0000-0000-000000000001', stateProperty: 'outlet.channels[2].isOn' })])
    renderCard(<BasicDeviceActivityCard device={withCapabilities([gangsCap])} />)

    const row = await screen.findByTestId('basic-activity-row')
    expect(row).toHaveTextContent('Channel 2 · Turned on')
    expect(row, 'the raw gang key reached a resident surface').not.toHaveTextContent('channels[')
  })

  it('a toggle that is not a power key keeps its state wording', async () => {
    stubHistory([
      event({ id: 'p0000004-0000-0000-0000-000000000001', stateProperty: 'camera.motion', newValue: 'true' }),
    ])
    renderCard(<BasicDeviceActivityCard device={withCapabilities([motionCap])} />)

    expect((await screen.findByTestId('basic-activity-row')).textContent).toMatch(/^Motion · On/)
  })

  it('a motion toggle beside a lone power key does not turn the power row into a gang row', async () => {
    stubHistory([event({ id: 'p0000005-0000-0000-0000-000000000001', stateProperty: 'light.isOn', newValue: 'false' })])
    renderCard(<BasicDeviceActivityCard device={withCapabilities([lightCap, motionCap])} />)

    expect((await screen.findByTestId('basic-activity-row')).textContent).toMatch(/^Turned off/)
  })
})

describe('producer-shaped keys are withheld, not humanised', () => {
  const RAW_KEYS = ['presence', 'state', 'linkquality'] as const

  it('shows no card when the descriptor declares none of the keys, and prints none of them', async () => {
    const request = stubHistory(
      RAW_KEYS.map((stateProperty, index) =>
        event({
          id: `ccccccc1-0000-0000-0000-00000000000${index + 1}`,
          stateProperty,
          newValue: index === 2 ? '84' : 'true',
        }),
      ),
    )
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)
    await settled(request)

    expect(screen.queryByTestId('basic-activity-card')).not.toBeInTheDocument()
    const rendered = document.body.textContent ?? ''
    for (const banned of [...RAW_KEYS, 'Presence', 'State', 'Linkquality', 'Link Quality']) {
      expect(rendered, `a producer-supplied property name reached the Basic card: ${banned}`).not.toContain(
        banned,
      )
    }
  })

  it('withholds only the unnamed rows and still renders the named ones', async () => {
    stubHistory([
      event({ id: 'ccccccc2-0000-0000-0000-000000000001', stateProperty: 'linkquality', newValue: '72' }),
      event({
        id: 'ccccccc2-0000-0000-0000-000000000002',
        stateProperty: 'switch.backlight',
        newValue: 'false',
      }),
    ])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    const rows = await screen.findAllByTestId('basic-activity-row')
    expect(rows).toHaveLength(1)
    expect(rows[0]).toHaveTextContent('Backlight · Off')
    expect(screen.getByTestId('basic-activity-unnamed')).toHaveTextContent(
      '1 more change was reported that this device does not name.',
    )
  })

  it('keeps saying "more" while named rows are rendered above the counter', async () => {
    stubHistory([
      event({ id: 'ccccccc7-0000-0000-0000-000000000001', stateProperty: 'presence', newValue: 'home' }),
      event({
        id: 'ccccccc7-0000-0000-0000-000000000002',
        stateProperty: 'switch.backlight',
        newValue: 'true',
      }),
    ])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    await screen.findByTestId('basic-activity-row')
    expect(screen.getByTestId('basic-activity-unnamed')).toHaveTextContent(
      '1 more change was reported that this device does not name.',
    )
  })

  it('bounds the named rows only, and counts the unnamed separately', async () => {
    stubHistory([
      ...Array.from({ length: 12 }, (_unused, index) =>
        event({
          id: `ccccccc4-0000-0000-0000-0000000000${String(index).padStart(2, '0')}`,
          occurredAtUtc: minutesAgo(index + 1),
        }),
      ),
      event({ id: 'ccccccc4-0000-0000-0000-000000000090', stateProperty: 'state', newValue: 'ON' }),
      event({ id: 'ccccccc4-0000-0000-0000-000000000091', stateProperty: 'battery', newValue: '91' }),
    ])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    const rows = await screen.findAllByTestId('basic-activity-row')
    expect(rows).toHaveLength(10)
    expect(screen.getByText('Showing the 10 most recent changes.')).toBeInTheDocument()
    expect(screen.getByTestId('basic-activity-unnamed')).toHaveTextContent(
      '2 more changes were reported that this device does not name.',
    )
  })
})

describe('raw values are withheld too', () => {
  it.each([
    ['a JSON blob', '{"r":255,"g":128,"b":0}'],
    ['an MQTT topic', 'zigbee2mqtt/0x00124b0022aa55bb/set'],
    ['a hex address', '0x00124b0022aa55bb'],
    ['a vendor sentence', 'Device reported an unexpected payload'],
  ])('renders the label alone rather than %s', async (_name, newValue) => {
    stubHistory([
      event({ id: 'ddddddd2-0000-0000-0000-000000000001', stateProperty: 'switch.backlight', newValue }),
    ])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    const row = await screen.findByTestId('basic-activity-row')
    expect(row).toHaveTextContent('Backlight')
    expect(row, 'a raw producer value reached the Basic card').not.toHaveTextContent(newValue)
    expect(row, 'a dangling separator was rendered for a withheld value').not.toHaveTextContent('·')
  })

  it.each([
    ['ON', 'Backlight · On'],
    ['OFF', 'Backlight · Off'],
    ['91', 'Backlight · 91'],
    ['21.5', 'Backlight · 21.5'],
    ['heat', 'Backlight · Heat'],
  ])('still shows %s, which a resident can read', async (newValue, expected) => {
    stubHistory([
      event({ id: 'ddddddd3-0000-0000-0000-000000000001', stateProperty: 'switch.backlight', newValue }),
    ])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    expect(await screen.findByTestId('basic-activity-row')).toHaveTextContent(expected)
  })
})

describe('the declared capability decides the value', () => {
  const declaring = (...capabilities: CapabilityAvailability[]) =>
    makeDevice({
      availabilityDescriptor: { deviceType: 'Switch', capabilities },
    } as Partial<TypedDeviceSummary>)

  it.each([
    ['7', 'celsius'],
    ['21.5', 'celsius'],
    ['52859.1', 'lux'],
  ])('formats a declared Number (%s) exactly as the shared formatter does', async (newValue, unit) => {
    stubHistory([
      event({
        id: 'kkkkkkk1-0000-0000-0000-000000000001',
        stateProperty: 'climate.targetTemperature',
        newValue,
      }),
    ])
    renderCard(
      <BasicDeviceActivityCard
        device={declaring({ ...targetTemperatureCap, unit } as CapabilityAvailability)}
      />,
    )

    const row = await screen.findByTestId('basic-activity-row')
    const shared = formatCanonicalNumber(Number(newValue), unit).replace(/\u00a0/g, ' ')
    expect(row).toHaveTextContent(`Target temperature · ${shared}`)
    expect(row.textContent, 'a declared unit was dropped from a resident-facing value').toContain(
      formatCanonicalUnit(unit),
    )
  })

  it('withholds a non-numeric value on a declared Number capability', async () => {
    stubHistory([
      event({
        id: 'kkkkkkk2-0000-0000-0000-000000000001',
        stateProperty: 'climate.targetTemperature',
        newValue: 'unavailable',
      }),
    ])
    renderCard(<BasicDeviceActivityCard device={declaring(targetTemperatureCap)} />)

    const row = await screen.findByTestId('basic-activity-row')
    expect(row).toHaveTextContent('Target temperature')
    expect(row).not.toHaveTextContent('·')
    expect(row).not.toHaveTextContent('Unavailable')
  })

  it.each(['Auto (silent)', 'Night mode with humidifier'])(
    'renders the declared OpenEnum option %s verbatim',
    async (newValue) => {
      stubHistory([
        event({ id: 'kkkkkkk3-0000-0000-0000-000000000001', stateProperty: 'fan.preset', newValue }),
      ])
      renderCard(<BasicDeviceActivityCard device={declaring(purifierPresetCap)} />)

      const row = await screen.findByTestId('basic-activity-row')
      expect(row).toHaveTextContent(`Preset · ${newValue}`)
    },
  )

  it.each([
    ['an OpenEnum', 'fan.preset', purifierPresetCap, 'eco_mode'],
    ['an Enum', 'climate.hvacMode', hvacModeCap, 'turbo_boost'],
  ])(
    'withholds a value %s never declared, even though it passes the shape filter',
    async (_name, stateProperty, capability, newValue) => {
      stubHistory([
        event({ id: 'kkkkkkk4-0000-0000-0000-000000000001', stateProperty, newValue }),
      ])
      renderCard(<BasicDeviceActivityCard device={declaring(capability)} />)

      const row = await screen.findByTestId('basic-activity-row')
      expect(row, 'an undeclared token reached the row because it merely looked canonical').not.toHaveTextContent(
        '·',
      )
      expect(document.body.textContent ?? '').not.toContain(newValue)
      expect(document.body.textContent ?? '').not.toContain('Eco mode')
      expect(document.body.textContent ?? '').not.toContain('Turbo boost')
    },
  )

  it.each([undefined, null, []])(
    'falls back to the shape filter when allowedTokens is %s',
    async (allowedTokens) => {
      stubHistory([
        event({ id: 'kkkkkkk5-0000-0000-0000-000000000001', stateProperty: 'fan.preset', newValue: 'turbo' }),
      ])
      renderCard(
        <BasicDeviceActivityCard
          device={declaring({ ...purifierPresetCap, allowedTokens } as CapabilityAvailability)}
        />,
      )

      expect(await screen.findByTestId('basic-activity-row')).toHaveTextContent('Preset · Turbo')
    },
  )

  it.each([
    ['1', 'Left · Turned on'],
    ['0', 'Left · Turned off'],
  ])('reads a digit-encoded boolean %s off a declared Toggle', async (newValue, expected) => {
    stubHistory([
      event({
        id: 'kkkkkkk6-0000-0000-0000-000000000001',
        stateProperty: 'switch.channels[0].isOn',
        newValue,
      }),
    ])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    const row = await screen.findByTestId('basic-activity-row')
    expect(row).toHaveTextContent(expected)
    expect(row, 'a digit was printed where the capability declares a boolean').not.toHaveTextContent(
      `Left · ${newValue}`,
    )
  })

  it('does not turn 0 into "Off" on a declared Number capability', async () => {
    stubHistory([
      event({
        id: 'kkkkkkk7-0000-0000-0000-000000000001',
        stateProperty: 'climate.targetTemperature',
        newValue: '0',
      }),
    ])
    renderCard(
      <BasicDeviceActivityCard
        device={declaring({ ...targetTemperatureCap, unit: 'percent' } as CapabilityAvailability)}
      />,
    )

    const row = await screen.findByTestId('basic-activity-row')
    expect(row).toHaveTextContent(`Target temperature · ${formatCanonicalNumber(0, 'percent').replace(/\u00a0/g, ' ')}`)
    expect(row, 'a numeric reading was rendered with the Toggle vocabulary').not.toHaveTextContent('Off')
  })

  it.each([
    ['true', 'ON_LABEL'],
    ['false', 'OFF_LABEL'],
  ])('states a declared Toggle (%s) with the shared on/off word', async (newValue, which) => {
    stubHistory([
      event({
        id: 'kkkkkkk8-0000-0000-0000-000000000001',
        stateProperty: 'switch.backlight',
        newValue,
      }),
    ])
    renderCard(<BasicDeviceActivityCard device={declaring(backlightCap)} />)

    const row = await screen.findByTestId('basic-activity-row')
    expect(row).toHaveTextContent(which === 'ON_LABEL' ? ON_LABEL : OFF_LABEL)
    expect(ON_LABEL, 'the two words collapsed to one, so the assertion above grades nothing').not.toBe(OFF_LABEL)
  })
})

describe('the freshness and availability vocabulary is withheld as a VALUE', () => {
  it.each([
    ['offline'],
    ['Offline'],
    ['OFFLINE'],
    ['online'],
    ['stale'],
    ['Stale'],
    ['fresh'],
    ['unknown'],
    ['Unknown'],
    ['orphaned'],
  ])('renders the label alone for a declared key whose new value is "%s"', async (newValue) => {
    stubHistory([
      event({ id: 'jjjjjjj1-0000-0000-0000-000000000001', stateProperty: 'switch.backlight', newValue }),
    ])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    const row = await screen.findByTestId('basic-activity-row')
    expect(row).toHaveTextContent('Backlight')
    expect(row, 'a dangling separator was rendered for a withheld value').not.toHaveTextContent('·')

    const rendered = `${document.body.textContent ?? ''} ${document.body.innerHTML}`
    for (const banned of ['Offline', 'offline', 'Online', 'online', 'Stale', 'stale', 'Fresh', 'fresh', 'Unknown', 'unknown', 'Orphaned', 'orphaned']) {
      expect(rendered, `the freshness/availability vocabulary reached the Basic card: ${banned}`).not.toContain(
        banned,
      )
    }
  })

  it('withholds a reserved word even when the capability declares it as an allowed token', async () => {
    const lockStateCap = {
      key: 'lock.lockState',
      kind: CapabilityKind.Enum,
      controllable: true,
      label: 'Lock',
      allowedTokens: ['locked', 'unlocked', 'jammed', 'unknown'],
    } as CapabilityAvailability

    stubHistory([
      event({ id: 'jjjjjjj2-0000-0000-0000-000000000001', stateProperty: 'lock.lockState', newValue: 'unknown' }),
    ])
    renderCard(
      <BasicDeviceActivityCard
        device={makeDevice({
          availabilityDescriptor: {
            deviceType: 'Switch',
            capabilities: [channelsCap, backlightCap, lockStateCap],
          },
        } as Partial<TypedDeviceSummary>)}
      />,
    )

    const row = await screen.findByTestId('basic-activity-row')
    expect(row).toHaveTextContent('Lock')
    expect(row, 'a catalogued value smuggled the banned word onto the row').not.toHaveTextContent('nknown')
    expect(row, 'a dangling separator was rendered for a withheld value').not.toHaveTextContent('·')
  })

  it.each([
    ['offline_since_boot', 'Offline'],
    ['stale_reading', 'Stale'],
    ['sensor_unknown', 'unknown'],
    ['orphaned_node', 'Orphaned'],
  ])('withholds the compound producer value %s, whose rendering carries "%s"', async (newValue, printed) => {
    stubHistory([
      event({ id: 'jjjjjjj4-0000-0000-0000-000000000001', stateProperty: 'switch.backlight', newValue }),
    ])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    const row = await screen.findByTestId('basic-activity-row')
    expect(row).toHaveTextContent('Backlight')
    expect(row, 'a dangling separator was rendered for a withheld value').not.toHaveTextContent('·')

    const rendered = `${document.body.textContent ?? ''} ${document.body.innerHTML}`
    expect(rendered.toLowerCase(), `the availability vocabulary reached the card via ${newValue}`).not.toContain(
      printed.toLowerCase(),
    )
  })

  it('withholds a declared OpenEnum option that carries the reserved vocabulary', async () => {
    const presetCap = {
      key: 'fan.preset',
      kind: CapabilityKind.OpenEnum,
      controllable: true,
      label: 'Preset',
      allowedTokens: ['Turbo', 'Fresh air'],
    } as CapabilityAvailability

    stubHistory([
      event({ id: 'jjjjjjj5-0000-0000-0000-000000000001', stateProperty: 'fan.preset', newValue: 'Fresh air' }),
    ])
    renderCard(
      <BasicDeviceActivityCard
        device={makeDevice({
          availabilityDescriptor: { deviceType: 'Switch', capabilities: [channelsCap, presetCap] },
        } as Partial<TypedDeviceSummary>)}
      />,
    )

    const row = await screen.findByTestId('basic-activity-row')
    expect(row).toHaveTextContent('Preset')
    expect(row, 'a declared option smuggled the reserved vocabulary onto the row').not.toHaveTextContent('resh')
    expect(row, 'a dangling separator was rendered for a withheld value').not.toHaveTextContent('·')
  })

  it('still renders a declared value that is not reserved vocabulary', async () => {
    stubHistory([
      event({ id: 'jjjjjjj3-0000-0000-0000-000000000001', stateProperty: 'climate.hvacMode', newValue: 'cool' }),
    ])
    renderCard(
      <BasicDeviceActivityCard
        device={makeDevice({
          availabilityDescriptor: {
            deviceType: 'Switch',
            capabilities: [channelsCap, backlightCap, hvacModeCap],
          },
        } as Partial<TypedDeviceSummary>)}
      />,
    )

    expect(await screen.findByTestId('basic-activity-row')).toHaveTextContent('Mode · Cool')
  })
})

describe('empty and failure states', () => {
  it('shows no card for a window with no events', async () => {
    const request = stubHistory([])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)
    await settled(request)

    expect(screen.queryByTestId('basic-activity-card')).not.toBeInTheDocument()
    expect(screen.queryByText('Recent activity')).not.toBeInTheDocument()
  })

  it('shows no card while the history is still loading', () => {
    vi.spyOn(apiClient.devices, 'getHistory').mockReturnValue(new Promise(() => undefined))
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    expect(screen.queryByTestId('basic-activity-card')).not.toBeInTheDocument()
  })

  it('tells the resident when the history could not be loaded', async () => {
    vi.spyOn(apiClient.devices, 'getHistory').mockRejectedValue(new Error('boom'))
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    expect(await screen.findByText('Recent changes could not be loaded.')).toBeInTheDocument()
    expect(screen.queryByText(/boom/)).not.toBeInTheDocument()
  })

  it('lists a change the device declares, with how long ago it happened', async () => {
    stubHistory([event({ id: 'dddddddd-0000-0000-0000-000000000001', occurredAtUtc: minutesAgo(10) })])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    const row = await screen.findByTestId('basic-activity-row')
    expect(row).toHaveTextContent('10 min ago')
    expect(screen.getByRole('heading', { name: 'Recent activity' })).toBeInTheDocument()
  })
})

describe('no technical field', () => {
  it('renders neither the reporting source, the ids, nor an absolute timestamp', async () => {
    const occurredAtUtc = minutesAgo(7)
    stubHistory([event({ id: 'hhhhhhh1-0000-0000-0000-000000000001', occurredAtUtc })])
    renderCard(<BasicDeviceActivityCard device={makeDevice()} />)

    await screen.findByTestId('basic-activity-row')
    const rendered = `${document.body.textContent ?? ''} ${document.body.innerHTML}`
    for (const banned of [
      'reeve.zigbee2mqtt',
      'Zigbee2MQTT',
      DEVICE_ID,
      'hhhhhhh1-0000-0000-0000-000000000001',
      '0x00124b0022aa55bb',
      occurredAtUtc,
      'Stale',
    ]) {
      expect(rendered, `technical field leaked into the Recent activity card: ${banned}`).not.toContain(banned)
    }
    expect(screen.getByTestId('basic-activity-row')).toHaveTextContent('7 min ago')
  })
})
