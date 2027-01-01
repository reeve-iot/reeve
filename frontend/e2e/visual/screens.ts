import { randomUUID } from 'node:crypto'
import { expect, type APIRequestContext, type Locator, type Page } from '@playwright/test'
import { loginAs, USERS, type StackWorld } from './stack/world.ts'

export type World = StackWorld

export type ViewMode = 'basic' | 'advanced'
export type ViewportId = 'desktop' | 'wide' | 'phone' | 'own'

export const VIEWPORTS: Record<Exclude<ViewportId, 'own'>, { width: number; height: number }> = {
  desktop: { width: 1440, height: 900 },
  wide: { width: 2560, height: 1440 },
  phone: { width: 390, height: 844 },
}

export interface Screen {
  id: string
  modes: ViewMode[]
  anonymous?: boolean
  route: (world: World, mode: ViewMode) => string
  open?: (page: Page, world: World, mode?: ViewMode) => Promise<void>
  restore?: (world: World) => Promise<void>
  waitForText?: string
  viewports?: ViewportId[]
  fullPage?: boolean
  cleanup?: (request: APIRequestContext) => Promise<void>
  group?: string
  fitContent?: string
  heights?: Partial<Record<ViewportId, number | 'content'>>
  nowOffsetMs?: number
  mockup?: { file: string; width: number }
}

const ACCOUNT_DASHBOARDS = 'account-dashboards'

const both: ViewMode[] = ['basic', 'advanced']

function physical(slug: string) {
  return (world: World) => `/app/devices/sources/${world.devices[slug].sourceId}`
}

function logical(slug: string) {
  return (world: World) => `/app/logical-devices/${world.devices[slug].logicalId}`
}

function drawer(slug: string, waitForText?: string): Pick<Screen, 'route' | 'open' | 'fullPage' | 'fitContent'> {
  return {
    fullPage: false,
    fitContent: '[role=dialog]',
    route: () => '/app',
    open: async (page, world) => {
      const { name } = world.devices[slug]
      await page.getByRole('button', { name, exact: true }).first().click()
      await page.getByRole('dialog').first().waitFor()
      if (waitForText) await page.getByRole('dialog').first().getByText(waitForText).first().waitFor()
      await page.mouse.move(0, 0)
    },
  }
}

async function stubSceneActivation(page: Page): Promise<void> {
  await page.route('**/api/scenes/*/activate', (route) =>
    route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ dispatchedActionCount: 1, skippedActions: [] }) }))
}

async function activateSceneAndWaitForOutcome(page: Page, trigger: Locator): Promise<void> {
  await stubSceneActivation(page)
  await trigger.click()
  await page.getByText('Scene activated').hover()
}

async function openHistoryTab(page: Page): Promise<void> {
  await page.getByRole('tab', { name: 'History' }).click()
  await page.getByTestId('device-history-unit-chart').first().waitFor()
  await page.mouse.move(0, 0)
}

async function createHistoryChartDashboard(page: Page, world: World): Promise<void> {
  const series = (slug: string, metricName: string, color: string) => ({ id: randomUUID(), deviceId: world.devices[slug].logicalId, metricName, color })
  const created = await page.request.post('/api/dashboards/personal', {
    data: {
      name: 'History charts',
      definitionJson: JSON.stringify({
        version: 1,
        rootContainer: {
          id: randomUUID(), layout: 'leaf', sizes: [], children: [],
          widgets: [{
            id: randomUUID(), type: 'historicalChart', label: 'Living room climate and the dryer', timeRangeHours: 24,
            series: [
              series('living-thermostat', 'climate.targetTemperature', '#c8102e'),
              series('living-thermostat', 'climate.currentTemperature', '#165dff'),
              series('laundry-dryer', 'outlet.power.power', '#16a34a'),
            ],
          }],
        },
      }),
    },
  })
  if (!created.ok()) throw new Error(`create dashboard: ${created.status()}`)
  await page.reload()
  await page.getByTestId('device-history-unit-chart').first().waitFor()
  await page.mouse.move(0, 0)
}

const TV_METER = 'TV counter'

async function meterHistoryFilled(request: APIRequestContext, meterId: string): Promise<void> {
  const now = Date.now()
  await expect.poll(async () => {
    const answered = await request.post('/api/utility/aggregation', {
      data: {
        utilityTypes: ['Electricity'], meterIds: [meterId], deviceIds: null, locationIds: null, tariffPlanId: null,
        fromUtc: new Date(now - 86_400_000).toISOString(), toUtc: new Date(now).toISOString(),
        granularity: 'Day', groupBy: 'Meter', includeFixedCosts: false,
      },
    })
    if (!answered.ok()) throw new Error(`read the meter history: ${answered.status()}`)
    return ((await answered.json()) as { historyPending: boolean }).historyPending
  }, { message: 'the meter history is filled', timeout: 60_000 }).toBe(false)
}

async function createTvUtilityDashboard(page: Page, world: World): Promise<void> {
  const meter = await page.request.post('/api/utility/meters', {
    data: {
      name: TV_METER, utilityType: 'Electricity', sourceDeviceId: world.devices['living-tv'].logicalId, sourceProperty: 'outlet.power.energy',
      unit: 'watt_hour', measurementKind: 'CumulativeCounter', locationId: null, parentMeterId: null, includeInCalculations: true, description: null,
    },
  })
  if (!meter.ok()) throw new Error(`create meter: ${meter.status()}`)
  const { id } = (await meter.json()) as { id: string }
  await meterHistoryFilled(page.request, id)
  const created = await page.request.post('/api/dashboards/personal', {
    data: {
      name: 'Utility',
      definitionJson: JSON.stringify({
        version: 1,
        rootContainer: {
          id: randomUUID(), layout: 'leaf', sizes: [], children: [],
          widgets: [{
            id: randomUUID(), type: 'utility', label: null, utilityTypes: ['Electricity'], granularity: 'Day', groupBy: 'Meter',
            includeFixedCosts: false, meterIds: [id], tariffPlanId: null, displayMode: 'both', periodMode: 'month', billingCycleDay: 1,
            currency: 'PLN', showProjection: false, showComparison: false, multiMeter: false, budgetLimit: null,
          }],
        },
      }),
    },
  })
  if (!created.ok()) throw new Error(`create dashboard: ${created.status()}`)
  await page.reload()
  await page.getByRole('tab', { name: 'Table' }).click()
  await page.getByRole('columnheader', { name: 'Usage' }).waitFor()
  await page.mouse.move(0, 0)
}

async function deleteTvUtilityDashboard(request: APIRequestContext): Promise<void> {
  await deleteDashboards(request)
  const listed = await request.get('/api/utility/meters')
  if (!listed.ok()) throw new Error(`list meters: ${listed.status()}`)
  const meters = (await listed.json()) as { id: string; name: string }[]
  await Promise.all(meters.filter(({ name }) => name === TV_METER).map(({ id }) => request.delete(`/api/utility/meters/${id}`)))
}

const VISUAL_TARIFF = 'Visual simple tariff'

async function deleteVisualTariffs(request: APIRequestContext): Promise<void> {
  const listed = await request.get('/api/utility/tariffs')
  if (!listed.ok()) throw new Error(`list tariffs: ${listed.status()}`)
  const tariffs = (await listed.json()) as { id: string; name: string }[]
  await Promise.all(tariffs.filter(({ name }) => name === VISUAL_TARIFF).map(({ id }) => request.delete(`/api/utility/tariffs/${id}`)))
}

async function openSimpleTariff(page: Page): Promise<void> {
  const created = await page.request.post('/api/utility/tariffs', {
    data: { name: VISUAL_TARIFF, utilityType: 'Electricity', currency: 'PLN', validFrom: null, validTo: null, billingPeriodStartDay: 1, mode: 'SimpleComponents' },
  })
  if (!created.ok()) throw new Error(`create tariff: ${created.status()}`)
  const { id } = (await created.json()) as { id: string }
  for (const variable of [
    { name: 'usage_kwh', kind: 'MeasuredUsage', unit: 'kWh', constantValue: null },
    { name: 'energy_rate', kind: 'Constant', unit: 'PLN/kWh', constantValue: 1.1 },
    { name: 'night_rate', kind: 'ScheduledCoefficient', unit: 'PLN/kWh', constantValue: 0.8 },
  ]) {
    const saved = await page.request.put(`/api/utility/tariffs/${id}/variables`, { data: { ...variable, mappingConfigJson: null } })
    if (!saved.ok()) throw new Error(`create variable ${variable.name}: ${saved.status()}`)
  }
  await page.goto(`/app/utility/tariffs/${id}`)
  await page.getByRole('heading', { name: VISUAL_TARIFF }).waitFor()
}

async function roomPanelsLoaded(page: Page): Promise<void> {
  await page.getByText('Living room', { exact: true }).first().waitFor()
  await page.locator('[data-testid="dashboard-widget-room"] .MuiCircularProgress-root').first().waitFor({ state: 'detached', timeout: 15_000 })
  await page.mouse.move(0, 0)
}

async function generateRoomsDashboard(page: Page): Promise<void> {
  await page.getByRole('button', { name: 'Create a dashboard from my rooms' }).click()
  await roomPanelsLoaded(page)
}

async function deleteDashboards(request: APIRequestContext): Promise<void> {
  const listed = await request.get('/api/dashboards/personal')
  if (!listed.ok()) throw new Error(`list dashboards: ${listed.status()}`)
  const dashboards = (await listed.json()) as { id: string }[]
  await Promise.all(
    dashboards.map(async ({ id }) => {
      const removed = await request.delete(`/api/dashboards/personal/${id}`)
      if (!removed.ok()) throw new Error(`delete dashboard: ${removed.status()}`)
    }),
  )
}

const CHANNEL_KEYS = [0, 1, 2].map((index) => `outlet.channels[${index}].isOn`)

async function renameChannelInPlace(page: Page, from: string, to: string): Promise<void> {
  await page.getByRole('button', { name: `Rename ${from}`, exact: true }).click()
  await page.getByLabel('Channel name').fill(to)
  await page.getByRole('button', { name: 'Save name' }).click()
  await page.getByText(to, { exact: true }).first().waitFor()
}

async function clearRenames(world: World, slug: string): Promise<void> {
  const session = await loginAs(USERS.advanced)
  try {
    const { sourceId, logicalId } = world.devices[slug]
    await session.put(`/api/devices/sources/${sourceId}/name`, { data: { friendlyName: null } })
    await session.put(`/api/devices/sources/${sourceId}/channel-names`, {
      data: { channelFriendlyNames: Object.fromEntries(CHANNEL_KEYS.map((key) => [key, null])) },
    })
    const logical = (await (await session.get(`/api/logical-devices/${logicalId}`)).json()) as { friendlyName: string }
    await session.put(`/api/devices/${logicalId}/metadata`, {
      data: { friendlyName: logical.friendlyName, capabilityFriendlyNames: Object.fromEntries(CHANNEL_KEYS.map((key) => [key, null])) },
    })
  } finally {
    await session.dispose()
  }
}

async function nameVacuumAreaThroughApi(page: Page, world: World): Promise<void> {
  const named = await page.request.put(`/api/devices/${world.devices.vacuum.logicalId}/area-labels`, {
    data: { areaId: 'Area 11001', label: 'Nursery' },
  })
  if (!named.ok()) throw new Error(`name the area: ${named.status()}`)
}

async function clearVacuumAreaNames(world: World): Promise<void> {
  const session = await loginAs(USERS.advanced)
  try {
    for (const areaId of ['Area 11001', 'Hall']) {
      await session.put(`/api/devices/${world.devices.vacuum.logicalId}/area-labels`, { data: { areaId, label: null } })
    }
  } finally {
    await session.dispose()
  }
}

const launch = (id: string, route: string, heights: Screen['heights'], extra: Partial<Screen> = {}): Screen =>
  ({ id, modes: ['basic'], route: () => route, fullPage: false, heights, ...extra })

const mockup = (file: string, width: number): Screen => ({
  id: `mockup-${file}`,
  modes: ['basic'],
  route: () => '',
  mockup: { file, width },
  viewports: ['own'],
})

export const SCREENS: Screen[] = [
  { id: 'login', modes: ['basic'], anonymous: true, route: () => '/login' },
  {
    id: 'change-password', modes: ['basic'], anonymous: true, route: () => '/login',
    open: async (page) => {
      await page.route('**/api/auth/login', (route) =>
        route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ requiresPasswordChange: true, user: null }) }))
      await page.getByLabel('User name').fill('admin')
      await page.getByLabel('Password').fill('setup-password')
      await page.getByRole('button', { name: 'Sign in' }).click()
      await page.getByRole('heading', { name: 'Choose your own password' }).waitFor()
      await page.mouse.move(0, 0)
    },
  },
  {
    id: 'dashboard-empty', modes: both, route: () => '/app/dashboard', group: ACCOUNT_DASHBOARDS,
    open: async (page, _world, mode) => {
      if (mode === 'advanced') await page.getByRole('button', { name: 'Create a dashboard from my rooms' }).waitFor({ state: 'visible', timeout: 15_000 })
    },
  },
  { id: 'dashboard-history-chart', modes: ['advanced'], group: ACCOUNT_DASHBOARDS, route: () => '/app/dashboard', open: createHistoryChartDashboard, cleanup: deleteDashboards },
  { id: 'dashboard-utility-tv', modes: ['advanced'], nowOffsetMs: 60_000, group: ACCOUNT_DASHBOARDS, route: () => '/app/dashboard', open: createTvUtilityDashboard, cleanup: deleteTvUtilityDashboard },
  { id: 'dashboard-rooms', modes: ['advanced'], group: ACCOUNT_DASHBOARDS, route: () => '/app/dashboard', open: generateRoomsDashboard, cleanup: deleteDashboards },
  {
    id: 'dashboard-rooms-from-wide',
    modes: ['advanced'],
    group: ACCOUNT_DASHBOARDS,
    route: () => '/app/dashboard',
    open: async (page) => {
      const size = page.viewportSize()!
      await page.setViewportSize(VIEWPORTS.wide)
      await generateRoomsDashboard(page)
      await page.setViewportSize(size)
      await page.reload()
      await roomPanelsLoaded(page)
    },
    cleanup: deleteDashboards,
  },
  { id: 'start', modes: ['basic'], route: () => '/app' },
  launch('launch-start', '/app', { wide: 1225, phone: 728 }),
  launch('launch-scenes', '/app/scenes', { wide: 720, phone: 'content' }),
  launch('launch-automations', '/app/automations', { wide: 720, phone: 'content' }),
  launch('launch-energy', '/app/energy', { wide: 720, phone: 'content' }),
  ...([['light', 'living-floor-lamp'], ['climate', 'living-thermostat'], ['outlet', 'kitchen-coffee'], ['sensor', 'living-thermometer']] as const).map(
    ([kind, slug]): Screen => ({ id: `launch-drawer-${kind}`, modes: ['basic'], heights: { wide: 1225 }, ...drawer(slug) })),
  {
    id: 'start-more', modes: ['basic'], route: () => '/app', viewports: ['phone'], fullPage: false,
    open: async (page) => {
      await page.getByRole('button', { name: 'More' }).click()
      await page.getByRole('button', { name: 'Sign out' }).waitFor()
      await page.mouse.move(0, 0)
    },
  },
  {
    id: 'start-scene-toast', modes: ['basic'], route: () => '/app', viewports: ['phone'], fullPage: false,
    open: (page) => activateSceneAndWaitForOutcome(page, page.getByRole('button', { name: 'Away', exact: true })),
  },
  { id: 'start-drawer-outlet', modes: ['basic'], ...drawer('kitchen-coffee') },
  { id: 'start-drawer-switch', modes: ['basic'], ...drawer('living-switch') },
  { id: 'start-drawer-light', modes: ['basic'], ...drawer('living-floor-lamp') },
  { id: 'start-drawer-climate', modes: ['basic'], ...drawer('living-thermostat') },
  { id: 'start-drawer-trv', modes: ['basic'], ...drawer('office-trv') },
  {
    id: 'start-drawer-trv-settings', modes: ['basic'], ...drawer('office-trv'),
    open: async (page, world) => {
      await drawer('office-trv').open!(page, world)
      await page.getByRole('dialog').first().getByRole('button', { name: /^Settings/ }).click()
      await page.getByTestId('basic-drawer-settings').getByText('Calibration:').waitFor()
      await page.mouse.move(0, 0)
    },
  },
  { id: 'start-drawer-blinds', modes: ['basic'], ...drawer('living-blinds') },
  { id: 'start-drawer-dryer', modes: ['basic'], ...drawer('laundry-dryer') },
  { id: 'start-drawer-dimmer', modes: ['basic'], ...drawer('living-ceiling') },
  { id: 'start-drawer-unchanged', modes: ['basic'], ...drawer('kids-night-light') },
  { id: 'start-drawer-camera', modes: ['basic'], ...drawer('front-door-camera', 'Show live') },
  { id: 'start-drawer-sensor', modes: ['basic'], ...drawer('bedroom-thermometer') },
  { id: 'start-drawer-vacuum', modes: ['basic'], ...drawer('vacuum') },
  {
    id: 'rename-proof-drawer-vacuum', modes: ['basic'], ...drawer('vacuum'), viewports: ['desktop', 'phone'],
    open: async (page, world) => {
      await nameVacuumAreaThroughApi(page, world)
      await drawer('vacuum').open!(page, world)
      await page.getByRole('dialog').first().getByText('Nursery', { exact: true }).first().waitFor()
      await page.getByTestId('basic-activity-list').getByText('Current area · Nursery').waitFor()
      await page.mouse.move(0, 0)
    },
    restore: clearVacuumAreaNames,
  },
  {
    id: 'edit-names-drawer-vacuum', modes: ['basic'], ...drawer('vacuum'), viewports: ['desktop', 'phone'],
    open: async (page, world) => {
      await nameVacuumAreaThroughApi(page, world)
      await drawer('vacuum').open!(page, world)
      await page.getByRole('button', { name: 'Edit names' }).click()
      await page.getByRole('button', { name: 'Rename Nursery', exact: true }).waitFor()
      await page.mouse.move(0, 0)
    },
    restore: clearVacuumAreaNames,
  },
  { id: 'devices-list', modes: ['advanced'], route: () => '/app/devices' },
  {
    id: 'devices-list-filters', modes: ['advanced'], route: () => '/app/devices', viewports: ['phone'], fullPage: false,
    open: async (page) => {
      await page.getByRole('button', { name: 'Filters' }).click()
      await page.getByRole('dialog', { name: 'Filters' }).waitFor()
      await page.mouse.move(0, 0)
    },
  },
  { id: 'device-physical-outlet', modes: ['advanced'], route: physical('kitchen-coffee') },
  { id: 'device-physical-light', modes: ['advanced'], route: physical('living-floor-lamp') },
  {
    id: 'device-physical-diagnostics', modes: ['advanced'], route: physical('living-floor-lamp'), viewports: ['desktop', 'phone'],
    open: async (page) => {
      await page.getByRole('tab', { name: 'Diagnostics' }).click()
      await page.getByRole('button', { name: /^Raw state/ }).click()
      await page.locator('pre').first().waitFor()
      await page.mouse.move(0, 0)
    },
  },
  { id: 'device-physical-camera', modes: ['advanced'], route: physical('front-door-camera'), waitForText: 'Connecting…' },
  { id: 'device-physical-climate', modes: ['advanced'], route: physical('living-ac') },
  { id: 'device-physical-sensor', modes: ['advanced'], route: physical('office-monitor') },
  { id: 'device-physical-vacuum', modes: ['advanced'], route: physical('vacuum') },
  { id: 'logical-list', modes: ['advanced'], route: () => '/app/logical-devices' },
  { id: 'logical-light', modes: ['advanced'], route: logical('living-floor-lamp') },
  { id: 'logical-camera', modes: ['advanced'], route: logical('front-door-camera'), waitForText: 'Connecting…' },
  { id: 'logical-sensor', modes: ['advanced'], route: logical('office-monitor') },
  { id: 'logical-outlet', modes: ['advanced'], route: logical('kitchen-coffee') },
  { id: 'logical-outlet-gap', modes: ['advanced'], route: logical('living-tv') },
  { id: 'logical-outlet-history', modes: ['advanced'], route: logical('kitchen-coffee'), open: openHistoryTab },
  { id: 'logical-outlet-gap-history', modes: ['advanced'], route: logical('living-tv'), open: openHistoryTab },
  { id: 'counter-use-tv-history', modes: ['advanced'], nowOffsetMs: 60_000, route: logical('living-tv'), open: openHistoryTab },
  { id: 'logical-outlet-washer-history', modes: ['advanced'], route: logical('laundry-washer'), open: openHistoryTab },
  { id: 'logical-outlet-dryer-history', modes: ['advanced'], route: logical('laundry-dryer'), open: openHistoryTab },
  { id: 'logical-climate-history', modes: ['advanced'], route: logical('living-thermostat'), open: openHistoryTab },
  {
    id: 'rename-proof-physical-outlet', modes: ['advanced'], route: physical('kitchen-coffee'), viewports: ['desktop', 'phone'],
    open: async (page) => {
      await renameChannelInPlace(page, 'Channel 2', 'Espresso grinder')
      await page.getByTestId('device-rename-button').click()
      await page.getByLabel('Name', { exact: true }).fill('Coffee station')
      await page.getByRole('button', { name: 'Save', exact: true }).click()
      await page.getByRole('heading', { name: 'Coffee station' }).waitFor()
    },
    restore: (world) => clearRenames(world, 'kitchen-coffee'),
  },
  {
    id: 'rename-proof-logical-outlet', modes: ['advanced'], route: logical('kitchen-coffee'), viewports: ['desktop', 'phone'],
    open: (page) => renameChannelInPlace(page, 'Channel 2', 'Espresso grinder (house name)'),
    restore: (world) => clearRenames(world, 'kitchen-coffee'),
  },
  {
    id: 'rename-proof-physical-vacuum', modes: ['advanced'], route: physical('vacuum'), viewports: ['desktop', 'phone'],
    open: async (page, world) => {
      await nameVacuumAreaThroughApi(page, world)
      await page.reload()
      await page.getByRole('button', { name: 'Rename Nursery', exact: true }).waitFor()
      await page.getByRole('button', { name: 'Rename Hall', exact: true }).click()
      await page.getByLabel('Area name').fill('Entrance')
      await page.getByRole('button', { name: 'Save name' }).click()
      await page.getByText('Entrance', { exact: true }).first().waitFor()
      await page.mouse.move(0, 0)
    },
    restore: clearVacuumAreaNames,
  },
  { id: 'scenes', modes: both, route: () => '/app/scenes' },
  {
    id: 'scenes-toast', modes: ['basic'], route: () => '/app/scenes', viewports: ['phone'], fullPage: false,
    open: (page) => activateSceneAndWaitForOutcome(page, page.getByRole('button', { name: 'Activate Movie night' })),
  },
  { id: 'automations', modes: both, route: () => '/app/automations' },
  {
    id: 'automations-toast', modes: ['basic'], route: () => '/app/automations', viewports: ['phone'], fullPage: false,
    open: async (page) => {
      await page.route('**/api/automations/*/enabled', (route) => route.abort('failed'))
      await page.getByRole('switch', { name: /^Turn (on|off) / }).first().click()
      await page.getByText('That could not be changed').hover()
    },
  },
  { id: 'energy', modes: ['basic'], route: () => '/app/energy' },
  { id: 'counter-use-energy', modes: ['basic'], nowOffsetMs: 60_000, route: () => '/app/energy' },
  { id: 'geofences', modes: ['advanced'], route: () => '/app/geofences' },
  { id: 'map', modes: ['basic'], route: () => '/app/geofences' },
  { id: 'workflows', modes: ['advanced'], route: () => '/app/workflows' },
  { id: 'widget-gallery', modes: ['advanced'], route: () => '/app/widgets/gallery' },
  { id: 'blueprint-catalog', modes: ['advanced'], route: () => '/app/blueprints' },
  { id: 'discovered-devices', modes: ['advanced'], route: () => '/app/discovered-devices' },
  { id: 'tokens', modes: ['advanced'], route: () => '/app/settings/tokens' },
  { id: 'security', modes: ['advanced'], route: () => '/app/settings/security' },
  { id: 'system-status', modes: ['advanced'], route: () => '/app/system' },
  { id: 'home-settings', modes: ['advanced'], route: () => '/app/admin/home' },
  { id: 'object-storage', modes: ['advanced'], route: () => '/app/admin/storage' },
  { id: 'network-egress', modes: ['advanced'], route: () => '/app/admin/egress' },
  { id: 'utility-meters', modes: ['advanced'], route: () => '/app/utility/meters' },
  { id: 'tariff-plans', modes: ['advanced'], route: () => '/app/utility/tariffs' },
  {
    id: 'tariff-simple-preview',
    modes: ['advanced'],
    route: () => '/app/utility/tariffs',
    cleanup: deleteVisualTariffs,
    open: async (page) => {
      await openSimpleTariff(page)
      await page.getByRole('tab', { name: 'Preview & test' }).click()
      await page.getByRole('button', { name: /^Calculate/ }).first().waitFor()
      await page.mouse.move(0, 0)
    },
  },
  {
    id: 'tariff-simple-preview-result',
    modes: ['advanced'],
    route: () => '/app/utility/tariffs',
    cleanup: deleteVisualTariffs,
    open: async (page) => {
      await openSimpleTariff(page)
      await page.getByRole('tab', { name: 'Preview & test' }).click()
      await page.getByRole('button', { name: 'Calculate from recorded usage' }).click()
      await page.getByText('Estimated cost:').waitFor()
      await page.mouse.move(0, 0)
    },
  },
  {
    id: 'tariff-component-rate-picker',
    modes: ['advanced'],
    fullPage: false,
    route: () => '/app/utility/tariffs',
    cleanup: deleteVisualTariffs,
    open: async (page) => {
      await openSimpleTariff(page)
      await page.getByRole('button', { name: 'Add component' }).click()
      const dialog = page.getByRole('dialog', { name: 'Add component', exact: true })
      await dialog.waitFor()
      await dialog.getByRole('combobox').nth(2).click()
      await page.getByRole('listbox').waitFor()
    },
  },
  mockup('cards', 1440),
  mockup('device', 1440),
  mockup('drawer', 1440),
  mockup('phone', 390),
  mockup('start', 1440),
]

export function screenKey(screen: Screen, mode: ViewMode): string {
  return screen.modes.length > 1 ? `${screen.id}.${mode}` : screen.id
}
