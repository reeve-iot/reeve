import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import type React from 'react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { typedDeviceSummarySchema, type TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../contracts/capabilityAvailability'
import { canonicalCapabilityCatalog } from '../../contracts/generated/canonicalDevices'
import type {
  HomeElectricityCount,
  HomeUseResponse,
} from '../../contracts/generated/dashboards'
import { apiClient } from '../../lib/api'
import { api as axiosInstance } from '../../lib/http'
import { AppThemeProvider } from '../../lib/theme-provider'
import { BasicEnergyOverview } from './BasicEnergyOverview'
import { useAuthStore } from '../auth/authStore'
import { buildUser } from '../../test/fixtures'
import { APPROXIMATE, HOME_LAYOUTS, layoutDevice } from '../../test/homeLayouts'

const CURRENT_DRAW_LABEL = 'Current draw'
const USED_TODAY_LABEL = 'Used today'
const NO_POWER_LABEL = 'No power reporting yet.'
const NO_ENERGY_LABEL = 'No energy use recorded today.'
const NO_READINGS_LABEL = 'No energy readings yet.'
const CURRENT_DRAW_ERROR_LABEL = 'Current draw could not be loaded.'
const USED_TODAY_ERROR_LABEL = 'Energy use for today could not be loaded.'
const PAGE_ERROR_LABEL = 'Energy data could not be loaded.'

interface CatalogDescriptor {
  key: string
  kind: string
  unit?: string
}

function catalogNumberKeysWithUnit(unit: string): string[] {
  const catalog = canonicalCapabilityCatalog as unknown as Record<string, readonly CatalogDescriptor[]>
  const keys = new Set<string>()
  for (const descriptors of Object.values(catalog)) {
    for (const descriptor of descriptors) {
      if (descriptor.kind === 'Number' && descriptor.unit === unit) keys.add(descriptor.key)
    }
  }
  return [...keys]
}

const WATT_KEYS = catalogNumberKeysWithUnit('watt')

function deviceTypeForKey(key: string): string {
  const catalog = canonicalCapabilityCatalog as unknown as Record<string, readonly CatalogDescriptor[]>
  const type = Object.keys(catalog).find((candidate) => catalog[candidate]?.some((descriptor) => descriptor.key === key))
  if (type === undefined) throw new Error(`No device type lists ${key}`)
  return type
}

let nextDeviceOrdinal = 0

function deviceId(): string {
  nextDeviceOrdinal += 1
  return `3f2504e0-4f89-11d3-9a0c-0305e82c${String(3300 + nextDeviceOrdinal).padStart(4, '0')}`
}

function numberCapability(key: string, unit: string) {
  return {
    key,
    label: key,
    kind: CapabilityKind.Number,
    present: true,
    controllable: false,
    unit,
  }
}

function buildDevice(overrides: Record<string, unknown>): TypedDeviceSummary {
  const nowIso = new Date().toISOString()
  const id = (overrides.id as string | undefined) ?? deviceId()
  return typedDeviceSummarySchema.parse({
    id,
    deviceType: 'Sensor',
    sourceId: `0x${id.slice(0, 12)}`,
    friendlyName: 'A device',
    roomId: null,
    roomName: 'Kitchen',
    availability: 'Online',
    capturedAtUtc: nowIso,
    lastSeenAtUtc: nowIso,
    freshness: 'fresh',
    isControllable: false,
    effectiveAccess: {
      deviceId: id,
      canView: true,
      canControl: false,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    unmappedProperties: [],
    ...overrides,
    id,
  })
}

function powerDevice(
  friendlyName: string,
  watts: number,
  key: string = 'sensor.power',
  overrides: Record<string, unknown> = {},
): TypedDeviceSummary {
  const deviceType = deviceTypeForKey(key)
  return buildDevice({
    friendlyName,
    deviceType,
    availabilityDescriptor: { deviceType, capabilities: [numberCapability(key, 'watt')] },
    canonicalState: { [key]: { kind: CapabilityKind.Number, number: watts } },
    ...overrides,
  })
}

function nonPowerDevice(friendlyName: string): TypedDeviceSummary {
  return buildDevice({
    friendlyName,
    deviceType: 'Sensor',
    availabilityDescriptor: {
      deviceType: 'Sensor',
      capabilities: [numberCapability('sensor.temperature', 'celsius')],
    },
    canonicalState: { 'sensor.temperature': { kind: CapabilityKind.Number, number: 21 } },
  })
}

let transportLog: string[] = []
let homeUseRequests: { fromUtc: string; toUtc: string }[] = []

interface Stubs {
  devices?: () => Promise<TypedDeviceSummary[]>
  use?: () => Promise<HomeUseResponse>
  homeTimeZone?: string
}

function used(wattHours: number | null, overrides: Partial<HomeUseResponse> = {}): () => Promise<HomeUseResponse> {
  return () =>
    Promise.resolve({
      kilowattHours: wattHours === null ? null : wattHours / 1000,
      basis: 'AllDevices',
      counted: [],
      silentMains: [],
      loneMeters: [],
      ...overrides,
    })
}

function counted(
  readings: HomeElectricityCount['readings'],
  overrides: Partial<HomeElectricityCount> = {},
): HomeElectricityCount {
  return { basis: 'AllDevices', readings, silentMains: [], loneMeters: [], ...overrides }
}

function reading(device: TypedDeviceSummary, property: string) {
  return { deviceId: device.id, deviceName: device.friendlyName, property }
}

function everyDraw(devices: readonly TypedDeviceSummary[]): HomeElectricityCount {
  return counted(
    devices.flatMap((device) =>
      Object.keys(device.canonicalState ?? {})
        .filter((key) => WATT_KEYS.includes(key))
        .map((key) => reading(device, key)),
    ),
  )
}

function stubApi(stubs: Stubs): void {
  vi.spyOn(apiClient.home, 'get').mockResolvedValue({
    id: 'cccccccc-3333-4333-8333-cccccccccccc',
    name: 'Home',
    latitude: null,
    longitude: null,
    radiusMeters: 100,
    timeZoneId: stubs.homeTimeZone ?? '',
    createdAtUtc: '2026-01-01T00:00:00Z',
  } as never)
  let loaded: Promise<TypedDeviceSummary[]> | undefined
  const loadDevices = () => (loaded ??= stubs.devices?.() ?? Promise.resolve([]))
  vi.spyOn(apiClient.devices, 'getTypedDevices').mockImplementation(loadDevices as never)
  vi.spyOn(apiClient.utility.meters, 'mainDevices').mockImplementation(async () => {
    const settled = loadDevices()
    const devices = await Promise.race([settled, Promise.resolve<TypedDeviceSummary[]>([])]).catch(() => [])
    return { mains: [], draw: everyDraw(devices) }
  })
  vi.spyOn(apiClient.utility.aggregation, 'homeUse').mockImplementation((request) => {
    homeUseRequests.push(request)
    return (stubs.use ?? used(null))()
  })
  useAuthStore.setState({ user: buildUser(['devices.view']), status: 'authenticated' })
}

function renderOverview(): void {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  const tree: React.ReactElement = (
    <QueryClientProvider client={client}>
      <AppThemeProvider>
        <MemoryRouter>
          <BasicEnergyOverview />
        </MemoryRouter>
      </AppThemeProvider>
    </QueryClientProvider>
  )
  render(tree)
}

const currentDrawBlock = () => screen.getByTestId('basic-energy-current-draw')
const usedTodayBlock = () => screen.getByTestId('basic-energy-used-today')

async function currentDrawText(text: string | RegExp): Promise<HTMLElement> {
  await screen.findByTestId('basic-energy-current-draw')
  return within(currentDrawBlock()).findByText(text)
}

async function usedTodayText(text: string | RegExp): Promise<HTMLElement> {
  await screen.findByTestId('basic-energy-used-today')
  return within(usedTodayBlock()).findByText(text)
}

function consumerNames(): string[] {
  return screen
    .queryAllByTestId('basic-energy-consumer')
    .map((row) => row.textContent ?? '')
}

beforeEach(() => {
  nextDeviceOrdinal = 0
  transportLog = []
  homeUseRequests = []
  vi.spyOn(axiosInstance, 'request').mockImplementation((async (config: { url?: string }) => {
    transportLog.push(config.url ?? '')
    throw new Error(`unexpected request reached the transport: ${config.url ?? '(no url)'}`)
  }) as never)
})

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.useRealTimers()
})

describe('BasicEnergyOverview', () => {
  it('renders both mandatory numbers, top-5 descending, and no cost', async () => {
    const devices = [
      powerDevice('Oven', 40),
      powerDevice('Washing machine', 25),
      powerDevice('Fridge', 17),
      powerDevice('Router', 9),
      powerDevice('Lamp', 5),
      powerDevice('Doorbell', 1),
    ]
    stubApi({ devices: () => Promise.resolve(devices), use: used(500) })

    renderOverview()

    expect(await screen.findByText(CURRENT_DRAW_LABEL)).toBeInTheDocument()
    expect(screen.getByText(USED_TODAY_LABEL)).toBeInTheDocument()

    expect(await currentDrawText('97 W')).toBeInTheDocument()
    expect(await usedTodayText('500 Wh')).toBeInTheDocument()
    expect(screen.queryByText(NO_READINGS_LABEL)).not.toBeInTheDocument()

    const names = consumerNames()
    expect(names).toHaveLength(5)
    expect(names[0]).toContain('Oven')
    expect(names[1]).toContain('Washing machine')
    expect(names[2]).toContain('Fridge')
    expect(names[3]).toContain('Router')
    expect(names[4]).toContain('Lamp')
    expect(names.join(' ')).not.toContain('Doorbell')

    const page = document.body.textContent ?? ''
    expect(page).not.toMatch(/[$€£¥]/)
    expect(page).not.toMatch(/\b(PLN|USD|EUR|GBP)\b/)
    expect(page).not.toMatch(/cost/i)
  })

  it.each([
    ['nothing measured', null, NO_ENERGY_LABEL],
    ['a measured zero', 0, '0 Wh'],
    ['a small use', 250, '250 Wh'],
    ['a large use', 3400, '3.4 kWh'],
  ])('prints the use the server states with %s', async (_name, wattHours, text) => {
    stubApi({ devices: () => Promise.resolve([powerDevice('Oven', 60)]), use: used(wattHours) })

    renderOverview()

    expect(await usedTodayText(text)).toBeInTheDocument()
    expect(within(usedTodayBlock()).queryByText(NO_ENERGY_LABEL) !== null).toBe(wattHours === null)
    expect(screen.queryByText(NO_READINGS_LABEL)).not.toBeInTheDocument()
  })

  it('says there is no power and no data where nothing measures', async () => {
    stubApi({ devices: () => Promise.resolve([nonPowerDevice('Thermometer')]), use: used(800) })
    renderOverview()
    expect(await currentDrawText(NO_POWER_LABEL)).toBeInTheDocument()
    expect(screen.queryByText(NO_READINGS_LABEL)).not.toBeInTheDocument()
    cleanup()
    vi.restoreAllMocks()

    stubApi({ devices: () => Promise.resolve([nonPowerDevice('Thermometer')]) })
    renderOverview()
    await waitFor(() => expect(screen.getAllByText(NO_READINGS_LABEL)).toHaveLength(1))
    expect(screen.queryByText(NO_POWER_LABEL)).not.toBeInTheDocument()
    expect(screen.queryByText(NO_ENERGY_LABEL)).not.toBeInTheDocument()
    expect(screen.queryByText(/0\s*k?Wh/)).not.toBeInTheDocument()
  })

  it('leaves a device whose draw is negative out of the draw and the consumers', async () => {
    stubApi({ devices: () => Promise.resolve([powerDevice('Oven', 60), powerDevice('Solar inverter', -30)]) })

    renderOverview()

    expect(await currentDrawText('60 W')).toBeInTheDocument()
    expect(consumerNames().join(' ')).not.toContain('Solar inverter')
  })

  it('shows each figure while the other is still loading', async () => {
    stubApi({
      devices: () => Promise.resolve([powerDevice('Oven', 97)]),
      use: () => new Promise<HomeUseResponse>(() => {}),
    })
    renderOverview()
    expect(await currentDrawText('97 W')).toBeInTheDocument()
    expect(within(usedTodayBlock()).getByLabelText('Loading energy use')).toBeInTheDocument()
    expect(screen.queryByLabelText('Loading energy')).not.toBeInTheDocument()
    cleanup()
    vi.restoreAllMocks()

    stubApi({ devices: () => new Promise<TypedDeviceSummary[]>(() => {}), use: used(250) })
    renderOverview()
    expect(await usedTodayText('250 Wh')).toBeInTheDocument()
    expect(within(currentDrawBlock()).getByLabelText('Loading current draw')).toBeInTheDocument()
    expect(screen.queryByLabelText('Loading energy')).not.toBeInTheDocument()
  })

  it('shows the error of one figure beside the other, and one error when both fail', async () => {
    const failed = () => Promise.reject<HomeUseResponse>(new Error('use unavailable'))
    stubApi({ devices: () => Promise.resolve([powerDevice('Oven', 97)]), use: failed })
    renderOverview()
    expect(await usedTodayText(USED_TODAY_ERROR_LABEL)).toBeInTheDocument()
    expect(within(currentDrawBlock()).getByText('97 W')).toBeInTheDocument()
    expect(screen.queryByText(PAGE_ERROR_LABEL)).not.toBeInTheDocument()
    cleanup()
    vi.restoreAllMocks()

    stubApi({ devices: () => Promise.reject(new Error('devices unavailable')), use: used(250) })
    renderOverview()
    expect(await currentDrawText(CURRENT_DRAW_ERROR_LABEL)).toBeInTheDocument()
    expect(within(usedTodayBlock()).getByText('250 Wh')).toBeInTheDocument()
    expect(screen.queryByText(PAGE_ERROR_LABEL)).not.toBeInTheDocument()
    cleanup()
    vi.restoreAllMocks()

    stubApi({ devices: () => Promise.reject(new Error('devices unavailable')), use: failed })
    renderOverview()
    expect(await screen.findByText(PAGE_ERROR_LABEL)).toBeInTheDocument()
    expect(screen.queryByText(CURRENT_DRAW_ERROR_LABEL)).not.toBeInTheDocument()
    expect(screen.queryByText(USED_TODAY_ERROR_LABEL)).not.toBeInTheDocument()
  })

  it('adds up every power reading the server lists and reads nothing else from the utility feed', async () => {
    expect(WATT_KEYS.length).toBeGreaterThan(0)
    const devices = WATT_KEYS.map((key, index) => powerDevice(`Watt source ${index}`, 11, key))
    const statistics = vi.spyOn(apiClient.analytics, 'getStatistics')
    stubApi({ devices: () => Promise.resolve(devices) })

    renderOverview()

    expect(await currentDrawText(`${11 * WATT_KEYS.length} W`)).toBeInTheDocument()
    expect(consumerNames()).toHaveLength(WATT_KEYS.length)
    expect(statistics).not.toHaveBeenCalled()
    expect(transportLog).toEqual([])
  })

  describe('what the page says it counted', () => {
    function arrange(layout: (typeof HOME_LAYOUTS)[number], drawReadings = layout.counted) {
      const devices = layout.present.map((letter) =>
        powerDevice(layoutDevice(letter).name, layoutDevice(letter).amount, 'sensor.power', { id: layoutDevice(letter).id }),
      )
      stubApi({
        devices: () => Promise.resolve(devices),
        use: used(layout.total * 1000, {
          basis: layout.basis,
          counted: [...layout.counted],
          silentMains: [...layout.silent],
          loneMeters: [...layout.lone],
        }),
      })
      vi.spyOn(apiClient.utility.meters, 'mainDevices').mockResolvedValue({
        mains: [],
        draw: counted(
          drawReadings.map((device) => ({ ...device, property: 'sensor.power' })),
          { basis: layout.basis, silentMains: [...layout.silent], loneMeters: [...layout.lone] },
        ),
      })
    }

    it.each(HOME_LAYOUTS)('shows both figures of $name and says once what they are', async (layout) => {
      arrange(layout)

      renderOverview()

      expect(await currentDrawText(`${layout.total} W`)).toBeInTheDocument()
      expect(await usedTodayText(`${layout.total} kWh`)).toBeInTheDocument()
      expect(screen.getAllByText(layout.energy)).toHaveLength(1)
      expect(screen.queryByText(/measures the whole supply, mark it/) !== null).toBe(layout.advice !== null)
      if (layout.advice !== null) expect(screen.getByTestId('basic-energy-counted')).toHaveTextContent(layout.advice)
    })

    it('says under each figure what entered it when the two differ', async () => {
      const house = HOME_LAYOUTS[2]
      const silent = HOME_LAYOUTS[4]
      arrange(silent)
      vi.spyOn(apiClient.utility.aggregation, 'homeUse').mockImplementation(
        used(10_000, { basis: 'MainMeters', counted: [...house.counted] }),
      )

      renderOverview()

      const incomplete = await screen.findByText(silent.energy)
      expect(currentDrawBlock().parentElement).toContainElement(incomplete)
      expect(usedTodayBlock().parentElement).toContainElement(await screen.findByText(house.energy))
    })

    it('names every silent meter of an approximate sum', async () => {
      const layout = HOME_LAYOUTS[0]
      arrange(layout)
      vi.spyOn(apiClient.utility.aggregation, 'homeUse').mockImplementation(
        used(1000, { silentMains: ['Cellar', 'Garage'].map((deviceName) => ({ deviceId: deviceName, deviceName })) }),
      )

      renderOverview()

      expect(
        await screen.findByText(
          'Cellar and Garage give no reading for this figure. This adds up every device that measures electricity, so it is approximate.',
        ),
      ).toBeInTheDocument()
      expect(screen.getByText(APPROXIMATE)).toBeInTheDocument()
    })

    it.each([
      [['utility.manage'], true],
      [[], false],
    ])('advises marking a meter, linking to the meters for %j', async (extra, linked) => {
      arrange(HOME_LAYOUTS[0])
      useAuthStore.setState({ user: buildUser(['devices.view', ...extra]), status: 'authenticated' })

      renderOverview()

      expect(await screen.findByText(/measures the whole supply, mark it in Utility meters/)).toBeInTheDocument()
      expect(screen.queryByRole('link', { name: 'Open Utility meters' }) !== null).toBe(linked)
    })

    it('shortens a long list of names', async () => {
      arrange(HOME_LAYOUTS[0])
      vi.spyOn(apiClient.utility.aggregation, 'homeUse').mockImplementation(
        used(1000, {
          loneMeters: ['Mains', 'Kettle', 'Oven', 'Dryer'].map((deviceName) => ({ deviceId: deviceName, deviceName })),
        }),
      )

      renderOverview()

      expect(await screen.findByText(/If Mains, Kettle, Oven and 1 more measures the whole supply/)).toBeInTheDocument()
    })

    it('leaves the draw out and says it could not be loaded when the server does not say what to add up', async () => {
      arrange(HOME_LAYOUTS[2])
      vi.spyOn(apiClient.utility.meters, 'mainDevices').mockRejectedValue(new Error('unavailable'))

      renderOverview()

      expect(await currentDrawText(CURRENT_DRAW_ERROR_LABEL)).toBeInTheDocument()
      expect(await usedTodayText('10 kWh')).toBeInTheDocument()
    })
  })

  it.each([
    ['five minutes after local midnight', new Date(2026, 7, 4, 0, 5, 0, 0)],
    ['mid-evening', new Date(2026, 7, 4, 21, 42, 0, 0)],
  ])('asks for [local midnight → now] when the home has no time zone, %s', async (_name, at) => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    vi.setSystemTime(at)
    stubApi({ use: used(250) })

    renderOverview()

    await waitFor(() => expect(homeUseRequests).toHaveLength(1))
    const { fromUtc, toUtc } = homeUseRequests[0]
    const midnight = new Date(at.getFullYear(), at.getMonth(), at.getDate())
    expect(fromUtc).toBe(midnight.toISOString())
    const span = Date.parse(toUtc) - Date.parse(fromUtc)
    expect(span).toBeGreaterThanOrEqual(at.getTime() - midnight.getTime())
    expect(span).toBeLessThan(at.getTime() - midnight.getTime() + 60_000)
  })

  it('starts today at midnight of the home time zone, not the browser\'s', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    vi.setSystemTime(new Date('2026-08-04T09:30:00Z'))
    stubApi({ use: used(250), homeTimeZone: 'Pacific/Kiritimati' })

    renderOverview()

    await waitFor(() => expect(homeUseRequests).toHaveLength(1))
    expect(homeUseRequests[0].fromUtc).toBe('2026-08-03T10:00:00.000Z')
  })

  it('excludes unavailable devices with the shared verdict', async () => {
    const nowIso = new Date().toISOString()

    const verdictInputs: { name: string; overrides: Record<string, unknown> }[] = [
      { name: 'an inert descriptor', overrides: { availabilityDescriptor: null } },
      { name: 'a null canonicalState', overrides: { canonicalState: null } },
      { name: 'availability Orphaned', overrides: { availability: 'Orphaned' } },
      { name: 'availability Offline', overrides: { availability: 'Offline' } },
    ]

    for (const input of verdictInputs) {
      const healthy = powerDevice('Healthy plug', 50, 'sensor.power', {
        capturedAtUtc: nowIso,
        lastSeenAtUtc: nowIso,
      })
      const excluded = powerDevice('Excluded plug', 50, 'sensor.power', input.overrides)
      stubApi({
        devices: () => Promise.resolve([healthy, excluded]),
      })
      renderOverview()

      expect(
        await currentDrawText('50 W'),
        `Current draw with ${input.name}`,
      ).toBeInTheDocument()
      expect(consumerNames().join(' '), `top consumers with ${input.name}`).not.toContain(
        'Excluded plug',
      )
      expect(consumerNames().join(' ')).toContain('Healthy plug')

      cleanup()
      vi.restoreAllMocks()
    }

    {
      const quietIso = new Date(Date.now() - 72 * 60 * 60 * 1000).toISOString()
      const quiet = powerDevice('Quiet plug', 50, 'sensor.power', {
        capturedAtUtc: quietIso,
        lastSeenAtUtc: quietIso,
      })
      const healthy = powerDevice('Healthy plug', 50, 'sensor.power', {
        capturedAtUtc: new Date().toISOString(),
        lastSeenAtUtc: new Date().toISOString(),
      })
      stubApi({
        devices: () => Promise.resolve([healthy, quiet]),
      })
      renderOverview()

      expect(await currentDrawText('100 W')).toBeInTheDocument()
      expect(consumerNames().join(' ')).toContain('Quiet plug')
    }
  })
})

describe('BasicEnergyOverview — every absence line is heading + copy + icon', () => {
  const ABSENCE_STATES = [
    {
      name: 'no device reports power',
      copy: NO_POWER_LABEL,
      heading: CURRENT_DRAW_LABEL,
      testid: 'basic-energy-absence-line',
      arrange: () => {
        stubApi({ devices: () => Promise.resolve([nonPowerDevice('Thermometer')]), use: used(96_100) })
      },
    },
    {
      name: 'no energy series exists',
      copy: NO_ENERGY_LABEL,
      heading: USED_TODAY_LABEL,
      testid: 'basic-energy-absence-line',
      arrange: () => {
        stubApi({ devices: () => Promise.resolve([powerDevice('Kettle', 97)]) })
      },
    },
    {
      name: 'both sources are empty',
      copy: NO_READINGS_LABEL,
      heading: 'No energy data',
      testid: 'basic-energy-absence',
      arrange: () => {
        stubApi({ devices: () => Promise.resolve([nonPowerDevice('Thermometer')]) })
      },
    },
  ]

  it.each(ABSENCE_STATES)('$name → heading + copy + icon, never a bare line', async (state) => {
    state.arrange()
    renderOverview()

    const placeholder = await screen.findByTestId(state.testid)
    expect(within(placeholder).getByText(state.copy)).toBeInTheDocument()
    const icon = placeholder.querySelector('svg')
    expect(icon, `${state.name}: no icon — an empty state needs heading + copy + ICON`).not.toBeNull()
    expect(icon).toHaveAttribute('aria-hidden', 'true')
    expect(await screen.findByRole('status', { name: state.heading })).toBe(placeholder)
  })

  it('proves the icon and accessible-name checks can fail, on the shape that shipped before', () => {
    const bare = document.createElement('div')
    bare.innerHTML = '<p>No power reporting yet.</p>'
    expect(bare.querySelector('svg'), 'the bare line has an icon — the icon check has no teeth').toBeNull()
    expect(bare.getAttribute('role'), 'the bare line has a role — the name check has no teeth').toBeNull()
  })

  it('names the Top consumers list and its rows, so the bars are not five anonymous pairs', async () => {
    stubApi({
      devices: () => Promise.resolve([powerDevice('Kettle', 97), powerDevice('Fridge', 40)]),
    })
    renderOverview()

    const section = await screen.findByRole('region', { name: 'Top consumers' })
    const list = within(section).getByRole('list', { name: 'Top consumers' })
    const rows = within(list).getAllByRole('listitem')
    expect(rows).toHaveLength(2)
    expect(rows[0].textContent).toContain('Kettle')
    expect(rows[0].textContent).toContain('97\u00a0W')
    for (const bar of within(list).queryAllByRole('progressbar', { hidden: true })) {
      expect(bar).toHaveAttribute('aria-hidden', 'true')
    }
  })

  it('leaves nothing focusable without an accessible name — the whole page is keyboard-safe', async () => {
    stubApi({
      devices: () => Promise.resolve([powerDevice('Kettle', 97)]),
    })
    renderOverview()
    await currentDrawText('97 W')

    const focusable = document.body.querySelectorAll(
      'a[href], button, input, select, textarea, [tabindex]:not([tabindex="-1"])',
    )
    for (const element of focusable) {
      const name = element.getAttribute('aria-label') ?? element.textContent ?? ''
      expect(name.trim(), `a focusable element on the energy page has no accessible name`).not.toBe('')
    }
  })
})

