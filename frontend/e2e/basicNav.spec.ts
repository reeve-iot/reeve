import { randomUUID } from 'node:crypto'
import { expect, test, type APIRequestContext } from '@playwright/test'
import { RUN_ID } from './support/env'
import { createRole, createUser, expectStatus, json, newApiContext, newVirtualDevicesContext } from './support/api'
import {
  createVirtualDevice,
  ensureVirtualDevicesPlugin,
  resetVirtualDevices,
  resyncVirtualDevices,
  waitForDeviceBySourceId,
} from './support/virtual-devices'
import { loginThroughUi, signOut, START_GREETING, switchToAdvancedView } from './support/ui'
import { skipWithoutAdminPassword } from './support/prerequisites'

const CURRENT_DRAW_LABEL = 'Current draw'
const USED_TODAY_LABEL = 'Used today'
const NO_ENERGY_LINE = 'No energy use recorded today.'
const NO_READINGS_LINE = 'No energy readings yet.'

async function createBasicResident(api: APIRequestContext, suffix: string) {
  const role = await createRole(api, `E2E Basic Nav Resident ${suffix}`, ['devices.view'])
  const userName = `e2e-basic-nav-resident-${suffix}`
  const password = `E2E-basic-nav-${suffix}!`
  await createUser(api, userName, `E2E Basic Nav Resident ${suffix}`, password, [role.id])
  return { userName, password }
}

test.describe('Basic navigation (Start and Energy)', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run the Basic navigation E2E tests.')

  test('Start and Energy are reachable in Basic, absent in Advanced', async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(240_000)

    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const sourceId = `e2e-basic-nav-outlet-${suffix}`
    const deviceName = `Basic Nav Outlet ${suffix}`
    const roomName = `Basic Nav Room ${suffix}`

    await resetVirtualDevices(virtual)
    await createVirtualDevice(virtual, sourceId, deviceName, 'Outlet', {
      state: 'ON',
      power: 95,
      voltage: 230,
      current: 0.41,
      energy: 800,
    })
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

    const startLink = page.getByRole('link', { name: 'Start', exact: true })
    const energyLink = page.getByRole('link', { name: 'Energy', exact: true })
    await expect(startLink, 'Start is in the Basic sidebar on first paint').toBeVisible()
    await expect(energyLink, 'Energy is in the Basic sidebar on first paint — its group must be expanded by default').toBeVisible()
    await expect(page.getByRole('button', { name: /^(Basic|Advanced) view$/ })).toHaveCount(0)

    await startLink.click()
    const main = page.locator('#main-content')
    await expect(main.getByRole('heading', { level: 1, name: START_GREETING })).toBeVisible()
    await expect(page).toHaveURL(/\/app$/)
    expect(page.url(), 'the Start item must not land on the dashboard').not.toContain('/app/dashboard')
    await expect(main.getByText(deviceName, { exact: true }), 'Start renders TILES, not an empty shell').toBeVisible()

    await energyLink.click()
    await expect(page).toHaveURL(/\/app\/energy$/)
    await expect(main.getByRole('heading', { level: 1, name: 'Energy' })).toBeVisible()

    const currentDraw = page.getByTestId('basic-energy-current-draw')
    const usedToday = page.getByTestId('basic-energy-used-today')
    await expect(currentDraw).toBeVisible()
    await expect(usedToday).toBeVisible()

    await expect(currentDraw.getByRole('progressbar')).toHaveCount(0)
    await expect(usedToday.getByRole('progressbar')).toHaveCount(0)

    const drawText = (await currentDraw.innerText()).trim()
    expect(drawText.startsWith(CURRENT_DRAW_LABEL), `the ${CURRENT_DRAW_LABEL} box must lead with its label`).toBe(true)
    const drawValue = drawText.slice(CURRENT_DRAW_LABEL.length).trim()
    expect(drawValue, `${CURRENT_DRAW_LABEL} must render a number in W`).toMatch(/^-?[0-9][0-9.,\s]*\s*W$/)

    const usedTodayText = (await usedToday.innerText()).trim()
    expect(usedTodayText.startsWith(USED_TODAY_LABEL), `the ${USED_TODAY_LABEL} box must lead with its label`).toBe(true)
    const usedTodayValue = usedTodayText.slice(USED_TODAY_LABEL.length).trim()
    expect(usedTodayValue, `${USED_TODAY_LABEL} must be a number or exactly "${NO_ENERGY_LINE}"`).toMatch(
      /^(-?[0-9][0-9.,\s]*\s*(Wh|kWh)|No energy use recorded today\.)$/,
    )
    testInfo.annotations.push({
      type: 'measured',
      description: `${CURRENT_DRAW_LABEL} = "${drawValue}"; ${USED_TODAY_LABEL} = "${usedTodayValue}"`,
    })

    await expect(
      page.getByText(NO_READINGS_LINE),
      `"${NO_READINGS_LINE}" is legal only when BOTH numbers are absent`,
    ).toHaveCount(0)

    const topConsumers = page.getByTestId('basic-energy-top-consumers')
    await expect(topConsumers).toBeVisible()
    await expect(topConsumers.getByText(deviceName, { exact: true })).toBeVisible()

    await signOut(page)
    await loginThroughUi(page)
    await switchToAdvancedView(page)

    await expect(startLink, 'Start is absent from the Advanced sidebar').toHaveCount(0)
    await expect(energyLink, 'Energy is absent from the Advanced sidebar').toHaveCount(0)

    await page.goto('/app', { waitUntil: 'domcontentloaded' })
    await expect(page, '/app still redirects an Advanced operator to the dashboard').toHaveURL(/\/app\/dashboard$/)

    await page.goto('/app/energy', { waitUntil: 'domcontentloaded' })
    await expect(page, '/app/energy redirects to /app/dashboard in Advanced').toHaveURL(/\/app\/dashboard$/)

    await virtual.dispose()
    await api.dispose()
  })
})
