import { randomUUID } from 'node:crypto'
import { expect, test, type APIRequestContext, type Page } from '@playwright/test'
import { APP_BASE_URL, RUN_ID } from './support/env'
import { createRole, createUser, expectStatus, json, newApiContext, newVirtualDevicesContext } from './support/api'
import {
  createVirtualLight,
  ensureVirtualDevicesPlugin,
  resetVirtualDevices,
  resyncVirtualDevices,
  waitForDeviceBySourceId,
} from './support/virtual-devices'
import { loginThroughUi, START_GREETING } from './support/ui'
import { skipWithoutAdminPassword } from './support/prerequisites'

const TYPED_DEVICES_ENDPOINT = '/api/devices'

const FRESHNESS_TOKEN_PATTERN = /\b(fresh|stale|unknown)\b/i

interface TypedDeviceSummary {
  id: string
  sourceId: string
  friendlyName: string
  roomName: string | null
  freshness: string
}

const PREFERENCES_ENDPOINT = '/api/users/me/preferences'
const VIEW_MODE_STORAGE_KEY = 'reeve.viewMode'

interface UserPreferencesBody {
  favoriteDeviceIds?: string[]
  customProperties?: Record<string, unknown>
}

interface Resident {
  userName: string
  password: string
}

async function createBasicResident(api: APIRequestContext, suffix: string): Promise<Resident> {
  const role = await createRole(api, `E2E Basic Resident ${suffix}`, ['devices.view'])
  const userName = `e2e-basic-resident-${suffix}`
  const password = `E2E-basic-${suffix}!`
  await createUser(api, userName, `E2E Basic Resident ${suffix}`, password, [role.id])
  return { userName, password }
}

async function readPreferences(page: Page): Promise<UserPreferencesBody> {
  const response = await page.request.get(PREFERENCES_ENDPOINT)
  expect(response.ok(), `GET ${PREFERENCES_ENDPOINT} -> ${response.status()}`).toBeTruthy()
  return (await response.json()) as UserPreferencesBody
}

async function writePreferences(page: Page, body: UserPreferencesBody): Promise<void> {
  const response = await page.request.put(PREFERENCES_ENDPOINT, { data: body })
  expect(response.ok(), `PUT ${PREFERENCES_ENDPOINT} -> ${response.status()}`).toBeTruthy()
}

test.describe('Basic Start (Basic landing for a resident)', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run Basic Start E2E tests.')

  test('resident lands on Start with no device in the household', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const resident = await createBasicResident(api, suffix)

    await loginThroughUi(page, resident.userName, resident.password)

    const before = await readPreferences(page)
    await writePreferences(page, {
      favoriteDeviceIds: before.favoriteDeviceIds ?? [],
      customProperties: { ...(before.customProperties ?? {}), viewMode: 'advanced' },
    })

    const freshContext = await page.context().browser()!.newContext({ baseURL: APP_BASE_URL, ignoreHTTPSErrors: true })
    const freshPage = await freshContext.newPage()
    await freshPage.goto('/login', { waitUntil: 'domcontentloaded' })
    await freshPage.evaluate(
      ([key, value]) => window.localStorage.setItem(key, value),
      [VIEW_MODE_STORAGE_KEY, 'advanced'] as const,
    )

    await loginThroughUi(freshPage, resident.userName, resident.password)

    const arranged = await readPreferences(freshPage)
    expect(
      arranged.customProperties?.viewMode,
      'the server never stored viewMode=advanced for this resident — the clamp assertion would be vacuous',
    ).toBe('advanced')
    expect(
      await freshPage.evaluate((key) => window.localStorage.getItem(key), VIEW_MODE_STORAGE_KEY),
      'the first-paint cache no longer holds the seeded advanced mode — the clamp assertion would be vacuous',
    ).toBe('advanced')

    const start = freshPage.locator('#main-content')
    await expect(start.getByRole('heading', { level: 1, name: START_GREETING })).toBeVisible()
    await expect(freshPage).toHaveURL(/\/app$/)
    expect(freshPage.url(), 'the Basic landing must not redirect to the dashboard').not.toContain('/app/dashboard')

    await expect(freshPage.getByRole('button', { name: /^(Basic|Advanced) view$/ })).toHaveCount(0)

    await freshContext.close()
    await api.dispose()
  })

  test('resident lands on Start and opens the drawer', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const sourceId = `e2e-basic-start-light-${suffix}`
    const deviceName = `Lampa Start ${suffix}`
    const roomName = `Salon Start ${suffix}`

    await resetVirtualDevices(virtual)
    await createVirtualLight(virtual, sourceId, deviceName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const discovered = await waitForDeviceBySourceId(api, sourceId)

    const room = await json<{ id: string }>(
      await api.post('/api/rooms', { data: { name: roomName, sortOrder: 0, icon: null } }),
      `create room ${roomName}`,
    )
    await expectStatus(
      await api.put(`/api/devices/${discovered.id}/assignment`, { data: { roomId: room.id } }),
      200,
      `assign ${deviceName} to ${roomName}`,
    )

    const resident = await createBasicResident(api, suffix)

    await loginThroughUi(page, resident.userName, resident.password)

    await expect(page.getByRole('button', { name: /^(Basic|Advanced) view$/ })).toHaveCount(0)

    const typedResponse = await page.request.get(TYPED_DEVICES_ENDPOINT)
    expect(typedResponse.ok(), `GET ${TYPED_DEVICES_ENDPOINT} -> ${typedResponse.status()}`).toBeTruthy()
    const summaries = (await typedResponse.json()) as TypedDeviceSummary[]
    const summary = summaries.find((device) => device.sourceId === sourceId)
    expect(summary, `${deviceName} missing from the resident's ${TYPED_DEVICES_ENDPOINT} response`).toBeDefined()
    expect(summary?.sourceId, 'the real summary should carry the source id').toBe(sourceId)
    expect(
      summary?.freshness,
      'the real summary should carry the freshness token the Basic surface bans — if the contract dropped it, this spec no longer falsifies anything',
    ).toMatch(FRESHNESS_TOKEN_PATTERN)

    const start = page.locator('#main-content')
    await expect(start.getByRole('heading', { level: 1, name: START_GREETING })).toBeVisible()
    await expect(page).toHaveURL(/\/app$/)
    expect(page.url(), 'the Basic landing must not redirect to the dashboard').not.toContain('/app/dashboard')

    const roomSection = page.getByRole('region', { name: roomName })
    await expect(roomSection).toBeVisible()
    await expect(roomSection.getByText(deviceName, { exact: true })).toBeVisible()

    const startHtml = await start.innerHTML()
    expect(startHtml, 'Start leaked the device source id').not.toContain(sourceId)
    expect(startHtml, 'Start leaked the internal device id').not.toContain(discovered.id)
    expect(startHtml, 'Start leaked an operator freshness token').not.toMatch(FRESHNESS_TOKEN_PATTERN)

    const urlBeforeTap = page.url()
    await expect(page.locator(`a[href="/app/devices/${discovered.id}"]`)).toHaveCount(0)

    await roomSection.getByRole('button', { name: deviceName, exact: true }).click()

    const drawer = page.getByRole('dialog', { name: deviceName })
    await expect(drawer).toBeVisible()
    expect(page.url(), 'opening the Basic drawer must not navigate').toBe(urlBeforeTap)
    await expect(page).toHaveURL(/\/app$/)
    await expect(page.locator(`a[href="/app/devices/${discovered.id}"]`)).toHaveCount(0)

    await drawer.getByRole('button', { name: 'Close' }).click()
    await expect(drawer).toBeHidden()
    await expect(page).toHaveURL(/\/app$/)

    await virtual.dispose()
    await api.dispose()
  })
})
