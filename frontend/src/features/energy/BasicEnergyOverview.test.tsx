import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import type React from 'react'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { typedDeviceSummarySchema, type TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../contracts/capabilityAvailability'
import { canonicalCapabilityCatalog } from '../../contracts/generated/canonicalDevices'
import {
  numericDevicePropertyResponseSchema,
  statisticsResponseSchema,
  statisticsRowResultSchema,
  type HomeElectricityCount,
  type MainMeterDevicesResponse,
  type NumericDevicePropertyResponse,
  type StatisticsRequest,
  type StatisticsResponse,
  type StatisticsRowResult,
} from '../../contracts/generated/dashboards'
import { apiClient } from '../../lib/api'
import { api as axiosInstance } from '../../lib/http'
import { AppThemeProvider } from '../../lib/theme-provider'
import { BasicEnergyOverview } from './BasicEnergyOverview'
import { useAuthStore } from '../auth/authStore'
import { buildUser } from '../../test/fixtures'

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
const WATT_HOUR_KEYS = catalogNumberKeysWithUnit('watt_hour')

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

function energyProperty(
  device: TypedDeviceSummary,
  metricName: string = WATT_HOUR_KEYS[0] ?? 'sensor.energy',
  unit: string | null = 'watt_hour',
): NumericDevicePropertyResponse {
  return numericDevicePropertyResponseSchema.parse({
    deviceId: device.id,
    deviceFriendlyName: device.friendlyName,
    metricName,
    displayName: 'Energy',
    unit,
  })
}

function buildRow(options: {
  property: NumericDevicePropertyResponse
  use: number | null
  unit?: string | null
  count?: number
}): StatisticsRowResult {
  return statisticsRowResultSchema.parse({
    deviceId: options.property.deviceId,
    deviceFriendlyName: options.property.deviceFriendlyName,
    metricName: options.property.metricName,
    displayName: options.property.displayName,
    unit: options.unit === undefined ? options.property.unit : options.unit,
    count: options.count ?? 4,
    min: null,
    max: null,
    avg: null,
    stddev: null,
    median: null,
    p95: null,
    sum: null,
    first: null,
    last: null,
    range: null,
    use: options.use,
  })
}

function statisticsResponse(request: StatisticsRequest, rows: StatisticsRowResult[]): StatisticsResponse {
  const wanted = new Set(request.series.map((series) => `${series.deviceId}:${series.metricName}`))
  return statisticsResponseSchema.parse({
    fromUtc: request.fromUtc,
    toUtc: request.toUtc,
    metrics: request.metrics,
    rows: rows.filter((row) => wanted.has(`${row.deviceId}:${row.metricName}`)),
  })
}

let transportLog: string[] = []
let statisticsRequests: StatisticsRequest[] = []

interface Stubs {
  devices?: () => Promise<TypedDeviceSummary[]>
  properties?: () => Promise<NumericDevicePropertyResponse[]>
  rows?: StatisticsRowResult[]
  statistics?: (request: StatisticsRequest, callIndex: number) => Promise<StatisticsResponse>
  homeTimeZone?: string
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

function everyUse(properties: readonly NumericDevicePropertyResponse[]): HomeElectricityCount {
  return counted(
    properties
      .filter((property) => WATT_HOUR_KEYS.includes(property.metricName))
      .map((property) => ({
        deviceId: property.deviceId,
        deviceName: property.deviceFriendlyName,
        property: property.metricName,
      })),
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
    const properties = await (stubs.properties ?? (() => Promise.resolve([])))()
    const settled = loadDevices()
    const devices = await Promise.race([settled, Promise.resolve<TypedDeviceSummary[]>([])]).catch(() => [])
    return { mains: [], draw: everyDraw(devices), use: everyUse(properties) }
  })
  useAuthStore.setState({ user: buildUser(['devices.view']), status: 'authenticated' })
  vi.spyOn(apiClient.analytics, 'getStatistics').mockImplementation(((request: StatisticsRequest) => {
    const callIndex = statisticsRequests.length
    statisticsRequests.push(request)
    if (stubs.statistics) return stubs.statistics(request, callIndex)
    return Promise.resolve(statisticsResponse(request, stubs.rows ?? []))
  }) as never)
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
  statisticsRequests = []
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
    const property = energyProperty(devices[0])
    stubApi({
      devices: () => Promise.resolve(devices),
      properties: () => Promise.resolve([property]),
      rows: [buildRow({ property, use: 500 })],
    })

    renderOverview()

    expect(await screen.findByText(CURRENT_DRAW_LABEL)).toBeInTheDocument()
    expect(screen.getByText(USED_TODAY_LABEL)).toBeInTheDocument()

    expect(await currentDrawText('97 W')).toBeInTheDocument()
    await waitFor(() => {
      expect(within(usedTodayBlock()).getByText(/\d/)).toBeInTheDocument()
    })
    expect(within(usedTodayBlock()).queryByText(NO_ENERGY_LABEL)).not.toBeInTheDocument()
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

  it('renders the contracted string for each energy state', async () => {
    {
      const meter = powerDevice('Meter', 60)
      const property = energyProperty(meter)
      stubApi({
        devices: () => Promise.resolve([nonPowerDevice('Thermometer')]),
        properties: () => Promise.resolve([property]),
        rows: [buildRow({ property, use: 800 })],
      })
      renderOverview()
      expect(await currentDrawText(NO_POWER_LABEL)).toBeInTheDocument()
      expect(screen.queryByText(NO_READINGS_LABEL)).not.toBeInTheDocument()
      cleanup()
      vi.restoreAllMocks()
    }

    {
      stubApi({
        devices: () => Promise.resolve([powerDevice('Oven', 60)]),
        properties: () => Promise.resolve([]),
      })
      renderOverview()
      expect(await usedTodayText(NO_ENERGY_LABEL)).toBeInTheDocument()
      expect(screen.queryByText(NO_READINGS_LABEL)).not.toBeInTheDocument()
      expect(screen.queryByText(/0\s*kWh/)).not.toBeInTheDocument()
      cleanup()
      vi.restoreAllMocks()
    }

    {
      stubApi({
        devices: () => Promise.resolve([nonPowerDevice('Thermometer')]),
        properties: () => Promise.resolve([]),
      })
      renderOverview()
      await waitFor(() => {
        expect(screen.getAllByText(NO_READINGS_LABEL)).toHaveLength(1)
      })
      expect(screen.queryByText(/0\s*kWh/)).not.toBeInTheDocument()
      expect(screen.queryByText(/0\s*Wh/)).not.toBeInTheDocument()
      cleanup()
      vi.restoreAllMocks()
    }

    {
      const solar = powerDevice('Solar inverter', -30)
      stubApi({
        devices: () => Promise.resolve([powerDevice('Oven', 60), solar]),
        properties: () => Promise.resolve([]),
      })
      renderOverview()
      expect(await currentDrawText('60 W')).toBeInTheDocument()
      expect(consumerNames().join(' ')).not.toContain('Solar inverter')
      cleanup()
      vi.restoreAllMocks()
    }

    {
      const good = powerDevice('Plug A', 10)
      const reset = powerDevice('Plug B', 10)
      const goodProperty = energyProperty(good)
      const resetProperty = energyProperty(reset)
      stubApi({
        devices: () => Promise.resolve([good, reset]),
        properties: () => Promise.resolve([goodProperty, resetProperty]),
        rows: [
          buildRow({ property: goodProperty, use: 100 }),
          buildRow({ property: resetProperty, use: 10 }),
        ],
      })
      renderOverview()
      expect(await usedTodayText('110 Wh')).toBeInTheDocument()
      expect(within(usedTodayBlock()).queryByText(NO_ENERGY_LABEL)).not.toBeInTheDocument()
      cleanup()
      vi.restoreAllMocks()
    }

    {
      const good = powerDevice('Plug A', 10)
      const partial = powerDevice('Plug B', 10)
      const goodProperty = energyProperty(good)
      const partialProperty = energyProperty(partial)
      stubApi({
        devices: () => Promise.resolve([good, partial]),
        properties: () => Promise.resolve([goodProperty, partialProperty]),
        rows: [
          buildRow({ property: goodProperty, use: 100 }),
          buildRow({ property: partialProperty, use: null }),
        ],
      })
      renderOverview()
      expect(await usedTodayText('100 Wh')).toBeInTheDocument()
      expect(within(usedTodayBlock()).queryByText(NO_ENERGY_LABEL)).not.toBeInTheDocument()
      cleanup()
      vi.restoreAllMocks()
    }

    {
      const silent = powerDevice('Plug B', 10)
      const silentProperty = energyProperty(silent)
      stubApi({
        devices: () => Promise.resolve([silent]),
        properties: () => Promise.resolve([silentProperty]),
        rows: [buildRow({ property: silentProperty, use: null })],
      })
      renderOverview()
      expect(await usedTodayText(NO_ENERGY_LABEL)).toBeInTheDocument()
      expect(within(usedTodayBlock()).queryByText(/0\s*Wh/)).not.toBeInTheDocument()
    }
  })

  it('renders every reachable combination of the two sources', async () => {
    {
      stubApi({
        devices: () => Promise.resolve([powerDevice('Oven', 97)]),
        properties: () => Promise.resolve([]),
      })
      renderOverview()
      expect(await currentDrawText('97 W')).toBeInTheDocument()
      expect(within(usedTodayBlock()).getByText(NO_ENERGY_LABEL)).toBeInTheDocument()
      expect(screen.queryByText(NO_READINGS_LABEL)).not.toBeInTheDocument()
      cleanup()
      vi.restoreAllMocks()
    }

    {
      const meter = powerDevice('Meter', 5)
      const property = energyProperty(meter)
      stubApi({
        devices: () => Promise.resolve([nonPowerDevice('Thermometer')]),
        properties: () => Promise.resolve([property]),
        rows: [buildRow({ property, use: 250 })],
      })
      renderOverview()
      expect(await usedTodayText('250 Wh')).toBeInTheDocument()
      expect(within(currentDrawBlock()).getByText(NO_POWER_LABEL)).toBeInTheDocument()
      expect(screen.queryByTestId('basic-energy-top-consumers')).not.toBeInTheDocument()
      expect(screen.queryByText(NO_READINGS_LABEL)).not.toBeInTheDocument()
      cleanup()
      vi.restoreAllMocks()
    }

    {
      stubApi({
        devices: () => Promise.resolve([nonPowerDevice('Thermometer')]),
        properties: () => Promise.resolve([]),
      })
      renderOverview()
      await waitFor(() => {
        expect(screen.getAllByText(NO_READINGS_LABEL)).toHaveLength(1)
      })
      expect(screen.queryByText(NO_POWER_LABEL)).not.toBeInTheDocument()
      expect(screen.queryByText(NO_ENERGY_LABEL)).not.toBeInTheDocument()
      cleanup()
      vi.restoreAllMocks()
    }

    {
      const meter = powerDevice('Oven', 97)
      const property = energyProperty(meter)
      stubApi({
        devices: () => Promise.resolve([meter]),
        properties: () => Promise.resolve([property]),
        statistics: () => new Promise<StatisticsResponse>(() => {}),
      })
      renderOverview()
      expect(await currentDrawText('97 W')).toBeInTheDocument()
      expect(within(usedTodayBlock()).getByLabelText('Loading energy use')).toBeInTheDocument()
      expect(screen.queryByLabelText('Loading energy')).not.toBeInTheDocument()
      expect(within(currentDrawBlock()).queryByLabelText('Loading current draw')).not.toBeInTheDocument()
      cleanup()
      vi.restoreAllMocks()
    }

    {
      const meter = powerDevice('Oven', 97)
      const property = energyProperty(meter)
      stubApi({
        devices: () => new Promise<TypedDeviceSummary[]>(() => {}),
        properties: () => Promise.resolve([property]),
        rows: [buildRow({ property, use: 250 })],
      })
      renderOverview()
      expect(await usedTodayText('250 Wh')).toBeInTheDocument()
      expect(within(currentDrawBlock()).getByLabelText('Loading current draw')).toBeInTheDocument()
      expect(screen.queryByLabelText('Loading energy')).not.toBeInTheDocument()
      cleanup()
      vi.restoreAllMocks()
    }

    {
      const meter = powerDevice('Oven', 97)
      const property = energyProperty(meter)
      stubApi({
        devices: () => Promise.resolve([meter]),
        properties: () => Promise.resolve([property]),
        statistics: () => Promise.reject(new Error('statistics unavailable')),
      })
      renderOverview()
      expect(await usedTodayText(USED_TODAY_ERROR_LABEL)).toBeInTheDocument()
      expect(within(currentDrawBlock()).getByText('97 W')).toBeInTheDocument()
      expect(screen.queryByText(PAGE_ERROR_LABEL)).not.toBeInTheDocument()
      cleanup()
      vi.restoreAllMocks()
    }

    {
      const meter = powerDevice('Oven', 97)
      const property = energyProperty(meter)
      stubApi({
        devices: () => Promise.reject(new Error('devices unavailable')),
        properties: () => Promise.resolve([property]),
        rows: [buildRow({ property, use: 250 })],
      })
      renderOverview()
      expect(await currentDrawText(CURRENT_DRAW_ERROR_LABEL)).toBeInTheDocument()
      expect(within(usedTodayBlock()).getByText('250 Wh')).toBeInTheDocument()
      expect(screen.queryByText(PAGE_ERROR_LABEL)).not.toBeInTheDocument()
      cleanup()
      vi.restoreAllMocks()
    }

    {
      stubApi({
        devices: () => Promise.reject(new Error('devices unavailable')),
        properties: () => Promise.reject(new Error('properties unavailable')),
      })
      renderOverview()
      expect(await screen.findByText(PAGE_ERROR_LABEL)).toBeInTheDocument()
      expect(screen.queryByText(CURRENT_DRAW_ERROR_LABEL)).not.toBeInTheDocument()
      expect(screen.queryByText(USED_TODAY_ERROR_LABEL)).not.toBeInTheDocument()
    }
  })

  it('derives from device readings and calls nothing of the utility feed but the list of what to add up', async () => {
    expect(WATT_KEYS.length).toBeGreaterThan(0)

    const devices = WATT_KEYS.map((key, index) => powerDevice(`Watt source ${index}`, 11, key))
    stubApi({ devices: () => Promise.resolve(devices), properties: () => Promise.resolve([]) })

    renderOverview()

    const expected = `${11 * WATT_KEYS.length} W`
    expect(await currentDrawText(expected)).toBeInTheDocument()
    expect(consumerNames()).toHaveLength(WATT_KEYS.length)

    expect(transportLog.filter((url) => url.includes('/api/utility'))).toEqual([])
    expect(transportLog).toEqual([])
  })

  describe('what the page says it counted', () => {
    function arrange(answer: (mains: TypedDeviceSummary, kettle: TypedDeviceSummary) => MainMeterDevicesResponse) {
      const mains = powerDevice('Mains', 1400)
      const kettle = powerDevice('Kettle', 900, 'outlet.power.power')
      const mainsEnergy = energyProperty(mains, 'sensor.energy')
      const kettleEnergy = energyProperty(kettle, 'outlet.power.energy')
      stubApi({
        devices: () => Promise.resolve([mains, kettle]),
        rows: [buildRow({ property: mainsEnergy, use: 5000 }), buildRow({ property: kettleEnergy, use: 1200 })],
      })
      vi.spyOn(apiClient.utility.meters, 'mainDevices').mockResolvedValue(answer(mains, kettle))
    }

    const measuredByMains = (mains: TypedDeviceSummary, kettle: TypedDeviceSummary) => ({
      mains: [{ deviceId: mains.id, sourceProperty: 'sensor.energy', subMeterDeviceIds: [kettle.id] }],
      draw: counted([reading(mains, 'sensor.power')], { basis: 'MainMeters' }),
      use: counted([reading(mains, 'sensor.energy')], { basis: 'MainMeters' }),
    })

    it('adds up exactly the listed readings and says once who measured them', async () => {
      arrange(measuredByMains)

      renderOverview()

      expect(await currentDrawText('1,400 W')).toBeInTheDocument()
      expect(await usedTodayText('5 kWh')).toBeInTheDocument()
      expect(screen.getAllByText('Measured by Mains.')).toHaveLength(1)
      expect(consumerNames()).toHaveLength(1)
      expect(consumerNames()[0]).toContain('Kettle')
    })

    it('says under each figure what entered it when the two differ', async () => {
      arrange((mains, kettle) => ({
        ...measuredByMains(mains, kettle),
        draw: counted([reading(kettle, 'outlet.power.power')], {
          basis: 'SubMeters',
          silentMains: [{ deviceId: mains.id, deviceName: 'Mains' }],
        }),
      }))

      renderOverview()

      const incomplete = await screen.findByText(
        'Mains does not say what the home draws, so the meters behind it are counted instead. The result is incomplete.',
      )
      expect(currentDrawBlock().parentElement).toContainElement(incomplete)
      expect(usedTodayBlock().parentElement).toContainElement(await screen.findByText('Measured by Mains.'))
    })

    it.each([
      [
        'no main meter',
        [],
        'No main meter is counted. This adds up every device that measures electricity, so it is approximate.',
      ],
      [
        'silent main meters',
        ['Cellar', 'Garage'],
        'Neither Cellar nor Garage nor the meters behind them say what the home draws. This adds up every device with a reading, so it is approximate.',
      ],
    ])('calls a sum of every device approximate with %s', async (_name, silent, sentence) => {
      arrange((mains, kettle) => {
        const all = counted([reading(mains, 'sensor.power'), reading(kettle, 'outlet.power.power')], {
          silentMains: silent.map((deviceName) => ({ deviceId: mains.id, deviceName })),
        })
        return { mains: [], draw: all, use: null }
      })

      renderOverview()

      expect(await screen.findByText(sentence)).toBeInTheDocument()
    })

    it.each([
      [['utility.manage'], true],
      [[], false],
    ])('advises attaching the plugs, linking to the meters for %j', async (extra, linked) => {
      arrange((mains, kettle) => ({
        mains: [],
        draw: counted([reading(mains, 'sensor.power'), reading(kettle, 'outlet.power.power')], {
          loneMeters: ['Mains', 'Kettle', 'Oven', 'Dryer'].map((deviceName) => ({
            deviceId: mains.id,
            deviceName,
          })),
        }),
        use: null,
      }))
      useAuthStore.setState({ user: buildUser(['devices.view', ...extra]), status: 'authenticated' })

      renderOverview()

      expect(await screen.findByText(/If Mains, Kettle, Oven and 1 more measures the whole home/)).toBeInTheDocument()
      expect(screen.queryByRole('link', { name: 'Open Utility meters' }) !== null).toBe(linked)
    })

    it('leaves both figures out and says they could not be loaded when the server does not say what to add up', async () => {
      arrange(measuredByMains)
      vi.spyOn(apiClient.utility.meters, 'mainDevices').mockRejectedValue(new Error('unavailable'))

      renderOverview()

      expect(await screen.findByText(PAGE_ERROR_LABEL)).toBeInTheDocument()
      expect(statisticsRequests).toHaveLength(0)
    })
  })

  it('adds the server use as watt-hours whatever unit the row carries', async () => {
    const rendered: string[] = []
    for (const unit of ['watt_hour', 'kilowatt_hour', 'kWh'] as const) {
      const meter = powerDevice('Meter', 5)
      const property = energyProperty(meter, WATT_HOUR_KEYS[0], unit)
      stubApi({
        devices: () => Promise.resolve([meter]),
        properties: () => Promise.resolve([property]),
        rows: [buildRow({ property, use: 3400, unit })],
      })
      renderOverview()
      const value = await usedTodayText('3.4 kWh')
      rendered.push(value.textContent ?? '')
      cleanup()
      vi.restoreAllMocks()
    }
    expect(new Set(rendered).size).toBe(1)
  })

  it('a measured zero renders as a number, not as an empty state', async () => {
    const cases: { name: string; rows: (property: NumericDevicePropertyResponse) => StatisticsRowResult[] }[] = [
      {
        name: 'a single sample in the window',
        rows: (property) => [buildRow({ property, use: 0, count: 1 })],
      },
      {
        name: 'readings that never rose across several samples',
        rows: (property) => [buildRow({ property, use: 0, count: 9 })],
      },
      {
        name: 'the use across rows sums to zero',
        rows: (property) => [
          buildRow({ property, use: 0 }),
          buildRow({ property, use: 0 }),
        ],
      },
    ]

    for (const testCase of cases) {
      const meter = powerDevice('Meter', 5)
      const property = energyProperty(meter)
      stubApi({
        devices: () => Promise.resolve([meter]),
        properties: () => Promise.resolve([property]),
        rows: testCase.rows(property),
      })
      renderOverview()

      expect(
        await usedTodayText('0 Wh'),
        `measured zero from ${testCase.name}`,
      ).toBeInTheDocument()
      expect(within(usedTodayBlock()).queryByText(/0\s*kWh/)).not.toBeInTheDocument()
      expect(within(usedTodayBlock()).queryByText(NO_ENERGY_LABEL)).not.toBeInTheDocument()
      expect(screen.queryByText(NO_READINGS_LABEL)).not.toBeInTheDocument()

      cleanup()
      vi.restoreAllMocks()
    }
  })

  it('batches the statistics request and never sums a partial batch', async () => {
    {
      const devices = Array.from({ length: 21 }, (_, index) => powerDevice(`Plug ${index}`, 1))
      const properties = devices.map((device) => energyProperty(device))
      stubApi({
        devices: () => Promise.resolve(devices),
        properties: () => Promise.resolve(properties),
        rows: properties.map((property) => buildRow({ property, use: 10 })),
      })
      renderOverview()

      expect(await usedTodayText('210 Wh')).toBeInTheDocument()
      expect(statisticsRequests).toHaveLength(2)
      expect(statisticsRequests[0].series).toHaveLength(20)
      expect(statisticsRequests[1].series).toHaveLength(1)
      for (const request of statisticsRequests) expect(request.series.length).toBeLessThanOrEqual(20)

      cleanup()
      vi.restoreAllMocks()
    }

    {
      statisticsRequests = []
      const devices = Array.from({ length: 41 }, (_, index) => powerDevice(`Plug ${index}`, 1))
      const properties = devices.map((device) => energyProperty(device))
      const rows = properties.map((property) => buildRow({ property, use: 10 }))
      stubApi({
        devices: () => Promise.resolve(devices),
        properties: () => Promise.resolve(properties),
        statistics: (request, callIndex) =>
          callIndex === 1
            ? Promise.reject(new Error('batch rejected'))
            : Promise.resolve(statisticsResponse(request, rows)),
      })
      renderOverview()

      expect(await usedTodayText(USED_TODAY_ERROR_LABEL)).toBeInTheDocument()
      expect(statisticsRequests).toHaveLength(3)
      expect(within(usedTodayBlock()).queryByText(/\d/)).not.toBeInTheDocument()
    }
  })

  it('asks for [local midnight → now] when the home has no time zone', async () => {
    const clocks: { name: string; at: Date }[] = [
      { name: 'five minutes after local midnight', at: new Date(2026, 7, 4, 0, 5, 0, 0) },
      { name: 'mid-evening', at: new Date(2026, 7, 4, 21, 42, 0, 0) },
    ]

    for (const clock of clocks) {
      vi.useFakeTimers({ shouldAdvanceTime: true })
      vi.setSystemTime(clock.at)
      statisticsRequests = []

      const meter = powerDevice('Meter', 5)
      const property = energyProperty(meter)
      stubApi({
        devices: () => Promise.resolve([meter]),
        properties: () => Promise.resolve([property]),
        rows: [buildRow({ property, use: 250 })],
      })
      renderOverview()

      await waitFor(() => {
        expect(statisticsRequests).toHaveLength(1)
      })
      const request = statisticsRequests[0]
      const expectedMidnight = new Date(
        clock.at.getFullYear(),
        clock.at.getMonth(),
        clock.at.getDate(),
        0,
        0,
        0,
        0,
      )

      expect(request.fromUtc, `fromUtc ${clock.name}`).toBe(expectedMidnight.toISOString())
      const span = Date.parse(request.toUtc) - Date.parse(request.fromUtc)
      const expectedSpan = clock.at.getTime() - expectedMidnight.getTime()
      expect(span, `window span ${clock.name}`).toBeGreaterThanOrEqual(expectedSpan)
      expect(span, `window span ${clock.name}`).toBeLessThan(expectedSpan + 60_000)

      cleanup()
      vi.restoreAllMocks()
      vi.useRealTimers()
    }
  })

  it('starts today at midnight of the home time zone, not the browser\'s', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    vi.setSystemTime(new Date('2026-08-04T09:30:00Z'))
    statisticsRequests = []
    const meter = powerDevice('Meter', 5)
    const property = energyProperty(meter)
    stubApi({
      devices: () => Promise.resolve([meter]),
      properties: () => Promise.resolve([property]),
      rows: [buildRow({ property, use: 250 })],
      homeTimeZone: 'Pacific/Kiritimati',
    })

    renderOverview()

    await waitFor(() => expect(statisticsRequests).toHaveLength(1))
    expect(statisticsRequests[0].fromUtc).toBe('2026-08-03T10:00:00.000Z')
    vi.useRealTimers()
  })

  it('excludes unavailable devices with the shared verdict', async () => {
    const nowIso = new Date().toISOString()
    const staleIso = new Date(Date.now() - 25 * 60 * 60 * 1000).toISOString()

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
        properties: () => Promise.resolve([]),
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
      const silent = powerDevice('Silent meter', 50, 'sensor.power', {
        availability: 'Orphaned',
        capturedAtUtc: staleIso,
        lastSeenAtUtc: staleIso,
      })
      const healthy = powerDevice('Healthy plug', 50, 'sensor.power', {
        capturedAtUtc: nowIso,
        lastSeenAtUtc: nowIso,
      })
      const silentProperty = energyProperty(silent)
      stubApi({
        devices: () => Promise.resolve([healthy, silent]),
        properties: () => Promise.resolve([silentProperty]),
        rows: [buildRow({ property: silentProperty, use: 300 })],
      })
      renderOverview()

      expect(await usedTodayText('300 Wh')).toBeInTheDocument()
      expect(within(usedTodayBlock()).queryByText(NO_ENERGY_LABEL)).not.toBeInTheDocument()
      expect(within(currentDrawBlock()).getByText('50 W')).toBeInTheDocument()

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
        properties: () => Promise.resolve([]),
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
        const meter = buildDevice({ friendlyName: 'Meter' })
        stubApi({
          devices: () => Promise.resolve([nonPowerDevice('Thermometer')]),
          properties: () => Promise.resolve([energyProperty(meter)]),
          rows: [buildRow({ property: energyProperty(meter), use: 96_100 })],
        })
      },
    },
    {
      name: 'no energy series exists',
      copy: NO_ENERGY_LABEL,
      heading: USED_TODAY_LABEL,
      testid: 'basic-energy-absence-line',
      arrange: () => {
        stubApi({
          devices: () => Promise.resolve([powerDevice('Kettle', 97)]),
          properties: () => Promise.resolve([]),
        })
      },
    },
    {
      name: 'both sources are empty',
      copy: NO_READINGS_LABEL,
      heading: 'No energy data',
      testid: 'basic-energy-absence',
      arrange: () => {
        stubApi({ devices: () => Promise.resolve([nonPowerDevice('Thermometer')]), properties: () => Promise.resolve([]) })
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
      properties: () => Promise.resolve([]),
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
      properties: () => Promise.resolve([]),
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

