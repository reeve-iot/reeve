import { expect, request as playwrightRequest, test } from '@playwright/test'
import { randomUUID } from 'node:crypto'
import { RUN_ID } from '../support/env'
import { API_BASE_URL } from '../support/env'
import { createRole, createUser, json, login, newApiContext, newVirtualDevicesContext } from '../support/api'
import { createVirtualLight, ensureVirtualDevicesPlugin, resetVirtualDevices, resyncVirtualDevices, waitForDeviceBySourceId, waitForSimulatorWorkloadHealthy, patchVirtualState } from '../support/virtual-devices'
import { loginThroughUi, waitForSignalR, waitForSignalRStable } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { expectVirtualDeviceState } from '../support/functional-fixtures'


test.describe('Suite 1: Device Control Roundtrip', () => {
  test.beforeEach(async () => {
    const api = await playwrightRequest.newContext({
      baseURL: API_BASE_URL,
      ignoreHTTPSErrors: true,
      extraHTTPHeaders: { 'content-type': 'application/json' },
    })
    await resetDatabase(api, { reauthenticate: false })
    await api.dispose()
  })

  test('Light on/off via dashboard widget with SignalR and command log verification @replicas', async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(240_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-dc`

    const pluginId = await ensureVirtualDevicesPlugin(api, { awaitFreshSession: true })
    await resetVirtualDevices(virtual)
    const sourceId = `e2e-dc-light-${suffix}`
    const friendlyName = `Living Room Light ${suffix}`
    await createVirtualLight(virtual, sourceId, friendlyName)
    await resyncVirtualDevices(api, pluginId)
    const device = await waitForDeviceBySourceId(api, sourceId)

    await json(
      await api.post('/api/dashboards/personal', {
        data: {
          name: `DC Dashboard ${suffix}`,
          definitionJson: JSON.stringify({
            version: 1,
            rootContainer: {
              id: randomUUID(),
              layout: 'leaf',
              sizes: [],
              children: [],
              widgets: [
                { id: randomUUID(), type: 'device', label: null, deviceId: device.id, hiddenCapabilities: [] },
              ],
            },
          }),
        },
      }),
      'create dashboard',
    )

    await loginThroughUi(page)
    await expect(page.getByRole('link', { name: 'Dashboard', exact: true })).toBeVisible({ timeout: 15000 })

    await page.getByRole('link', { name: 'Dashboard', exact: true }).click()
    await page.getByRole('tab', { name: `DC Dashboard ${suffix}` }).click()

    const toggle = page.getByTestId('device-toggle-switch').first()

    await expect(toggle).toBeVisible({ timeout: 15000 })

    await waitForSignalRStable(page)

    const canonicalToggleCommand = page.waitForResponse(
      (resp) =>
        /\/api\/devices\/[^/]+\/canonical-commands$/.test(resp.url()) &&
        resp.request().method() === 'POST' &&
        resp.ok(),
      { timeout: 15000 },
    )

    await toggle.click({ force: true })

    const { commandLogId } = (await (await canonicalToggleCommand).json()) as { commandLogId: string }

    await expect(page.getByTestId('device-state-text').first()).toContainText('On', { timeout: 90_000 })

    await expectVirtualDeviceState(virtual, sourceId, { on: true })

    const me = await json<{ displayName: string }>(await api.get('/api/auth/me'), 'get the signed-in user')
    const detail = await json<{ recentCommands: Array<{ id: string; status: string; requestedBy: string | null }> }>(
      await api.get(`/api/devices/${device.id}`),
      'get the device detail',
    )
    expect(detail.recentCommands, `command ${commandLogId} of device ${device.id}`).toContainEqual(
      expect.objectContaining({ id: commandLogId, status: 'Accepted', requestedBy: me.displayName }),
    )

    await virtual.dispose()
    await api.dispose()
  })

  test('Brightness slider updates virtual device and UI reflected @replicas', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-dc-bright`

    const pluginId = await ensureVirtualDevicesPlugin(api, { awaitFreshSession: true })
    await resetVirtualDevices(virtual)
    const sourceId = `e2e-dc-bright-light-${suffix}`
    const friendlyName = `Dimmable Light ${suffix}`
    await createVirtualLight(virtual, sourceId, friendlyName)
    await resyncVirtualDevices(api, pluginId)
    const device = await waitForDeviceBySourceId(api, sourceId)

    await json(
      await api.post('/api/dashboards/personal', {
        data: {
          name: `DC Brightness Dashboard ${suffix}`,
          definitionJson: JSON.stringify({
            version: 1,
            rootContainer: {
              id: randomUUID(),
              layout: 'leaf',
              sizes: [],
              children: [],
              widgets: [
                { id: randomUUID(), type: 'device', label: null, deviceId: device.id, hiddenCapabilities: [] },
              ],
            },
          }),
        },
      }),
      'create dashboard',
    )

    await loginThroughUi(page)
    await expect(page.getByRole('link', { name: 'Dashboard', exact: true })).toBeVisible({ timeout: 15000 })
    await page.getByRole('link', { name: 'Dashboard', exact: true }).click()
    await page.getByRole('tab', { name: `DC Brightness Dashboard ${suffix}` }).click()

    const widgetRoot = page.getByTestId(`device-control-${device.id}`)
    await expect(widgetRoot).toBeVisible({ timeout: 15000 })

    await expect(widgetRoot.getByTestId('device-toggle-input')).toHaveAttribute('data-can-control', 'true', { timeout: 15000 })

    await waitForSignalRStable(page)

    const canonicalCommand = page.waitForResponse(
      (resp) =>
        /\/api\/devices\/[^/]+\/canonical-commands$/.test(resp.url()) &&
        resp.request().method() === 'POST' &&
        resp.ok(),
      { timeout: 15000 },
    )

    const slider = widgetRoot.getByTestId('brightness-slider').locator('input[type="range"]')
    await slider.fill('30', { force: true })

    await canonicalCommand

    await expectVirtualDeviceState(virtual, sourceId, { brightness: 30 })

    await expect(slider).toHaveValue('30')

    await virtual.dispose()
    await api.dispose()
  })

  test('External state change reflected in UI without reload @replicas', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-dc-ext`

    const pluginId = await ensureVirtualDevicesPlugin(api)
    await waitForSimulatorWorkloadHealthy(api, pluginId)
    await resetVirtualDevices(virtual)
    const sourceId = `e2e-dc-ext-light-${suffix}`
    const friendlyName = `External Light ${suffix}`
    await createVirtualLight(virtual, sourceId, friendlyName)
    await resyncVirtualDevices(api, pluginId)
    const device = await waitForDeviceBySourceId(api, sourceId)

    await json(
      await api.post('/api/dashboards/personal', {
        data: {
          name: `DC External Dashboard ${suffix}`,
          definitionJson: JSON.stringify({
            version: 1,
            rootContainer: {
              id: randomUUID(),
              layout: 'leaf',
              sizes: [],
              children: [],
              widgets: [
                { id: randomUUID(), type: 'device', label: null, deviceId: device.id, hiddenCapabilities: [] },
              ],
            },
          }),
        },
      }),
      'create dashboard',
    )

    await loginThroughUi(page)
    await page.getByRole('link', { name: 'Dashboard', exact: true }).click()
    await page.getByRole('tab', { name: `DC External Dashboard ${suffix}` }).click()

    await expect(page.getByTestId('device-state-text').first()).toContainText('Off')

    await waitForSignalRStable(page)

    await patchVirtualState(virtual, sourceId, { on: true })

    await expect(page.getByTestId('device-state-text').first()).toContainText('On', { timeout: 5000 })

    await virtual.dispose()
    await api.dispose()
  })

  test('RBAC: Viewer cannot toggle device', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-dc-rbac`

    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resetVirtualDevices(virtual)
    const sourceId = `e2e-dc-rbac-light-${suffix}`
    const friendlyName = `RBAC Light ${suffix}`
    await createVirtualLight(virtual, sourceId, friendlyName)
    await resyncVirtualDevices(api, pluginId)
    const device = await waitForDeviceBySourceId(api, sourceId)

    const viewerRole = await createRole(api, `Viewer ${suffix}`, ['devices.view', 'dashboards.view'])
    const alice = await createUser(api, `alice-${suffix}`, `Alice ${suffix}`, `alice-${suffix}!`, [viewerRole.id])

    const dashboard = await json<{ id: string }>(
      await api.post('/api/dashboards/shared', {
        data: {
          name: `RBAC Dashboard ${suffix}`,
          definitionJson: JSON.stringify({
            version: 1,
            rootContainer: {
              id: randomUUID(),
              layout: 'leaf',
              sizes: [],
              children: [],
              widgets: [
                { id: randomUUID(), type: 'device', label: null, deviceId: device.id, hiddenCapabilities: [] },
              ],
            },
          }),
        },
      }),
      'create shared dashboard',
    )

    const aliceApi = await playwrightRequest.newContext({
      baseURL: API_BASE_URL,
      ignoreHTTPSErrors: true,
      extraHTTPHeaders: { 'content-type': 'application/json' },
    })
    await login(aliceApi, alice.userName, `alice-${suffix}!`)
    await aliceApi.post('/api/dashboards/tabs/pin', {
      data: { sharedDashboardId: dashboard.id },
    })
    await aliceApi.dispose()

    await loginThroughUi(page, alice.userName, `alice-${suffix}!`)
    await page.getByRole('link', { name: 'Dashboard', exact: true }).click()
    await waitForSignalR(page)
    await page.getByRole('tab', { name: `RBAC Dashboard ${suffix}` }).click()

    const toggleButton = page.getByTestId('device-toggle-input').first()
    await expect(toggleButton).toBeDisabled()

    const viewerApi = await playwrightRequest.newContext({
      baseURL: API_BASE_URL,
      ignoreHTTPSErrors: true,
      extraHTTPHeaders: { 'content-type': 'application/json' },
    })
    await login(viewerApi, alice.userName, `alice-${suffix}!`)
    const forbidden = await viewerApi.post(`/api/devices/${device.id}/canonical-commands`, {
      data: {
        deviceType: 'Light',
        values: [{ key: 'light.isOn', kind: 'Toggle', boolValue: true }],
      },
    })
    expect(forbidden.status()).toBe(403)

    await virtual.dispose()
    await viewerApi.dispose()
    await api.dispose()
  })
})
