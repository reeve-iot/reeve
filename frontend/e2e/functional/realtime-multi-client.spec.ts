import { expect, test } from '@playwright/test'
import { API_BASE_URL, RUN_ID } from '../support/env'
import { createRole, createUser, json, newApiContext, newVirtualDevicesContext, waitFor } from '../support/api'
import { createVirtualLight, ensureVirtualDevicesPlugin, resetVirtualDevices, resyncVirtualDevices, waitForDeviceBySourceId, waitForDeviceHeardFrom } from '../support/virtual-devices'
import { getRealtimeDiagnostics, loginThroughUi, waitForSignalR } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { randomUUID } from 'node:crypto'
import { execFileSync } from 'node:child_process'

test.describe('Suite 5: Realtime Multi-Client', () => {
  test.beforeEach(async ({ page, request: baseRequest }) => {
    page.on('console', msg => console.log(`BROWSER [${msg.type()}]: ${msg.text()}`))
    page.on('requestfailed', request => console.log(`FAILED REQUEST: ${request.method()} ${request.url()} - ${request.failure()?.errorText}`))

    const api = await newApiContext(baseRequest)
    await resetDatabase(api, { awaitFreshSession: true })
    await api.dispose()
  })

  test('Admin toggle light reflected on Viewer dashboard in real-time @replicas', async ({ browser, request: baseRequest }, testInfo) => {
    test.setTimeout(240_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-rt`

    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resetVirtualDevices(virtual)
    const sourceId = `e2e-rt-light-${suffix}`
    const friendlyName = `Shared Light ${suffix}`
    await createVirtualLight(virtual, sourceId, friendlyName)
    await resyncVirtualDevices(api, pluginId)
    const device = await waitForDeviceBySourceId(api, sourceId)

    const viewerRole = await createRole(api, `Viewer ${suffix}`, ['devices.view', 'dashboards.view', 'rooms.view'])
    const alice = await createUser(api, `alice-${suffix}`, `Alice ${suffix}`, `alice-${suffix}!`, [viewerRole.id])

    const dashboard = await json<{ id: string }>(
      await api.post('/api/dashboards/personal', {
        data: {
          name: `Shared Dashboard ${suffix}`,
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
      'create dashboard'
    )
    await api.post(`/api/dashboards/personal/${dashboard.id}/publish`, { data: {} })

    const adminContext = await browser.newContext()
    const adminPage = await adminContext.newPage()
    adminPage.on('console', msg => console.log(`ADMIN BROWSER [${msg.type()}]: ${msg.text()}`))
    await loginThroughUi(adminPage)
    await adminPage.goto('/app/dashboard')
    await waitForSignalR(adminPage)
    await adminPage.getByRole('tab', { name: `Shared Dashboard ${suffix}` }).click()

    const viewerContext = await browser.newContext()
    const viewerPage = await viewerContext.newPage()
    viewerPage.on('console', msg => console.log(`VIEWER BROWSER [${msg.type()}]: ${msg.text()}`))
    viewerPage.on('request', request => {
      if (request.url().includes('/api/')) {
        console.log(`VIEWER REQUEST: ${request.method()} ${request.url()}`)
      }
    })
    viewerPage.on('response', response => {
      if (response.status() >= 400) {
        console.log(`VIEWER ERROR RESPONSE: ${response.request().method()} ${response.url()} - ${response.status()}`)
      }
    })
    await loginThroughUi(viewerPage, alice.userName, `alice-${suffix}!`)
    await viewerPage.goto('/app/dashboard')
    await waitForSignalR(viewerPage)

    await viewerPage.getByRole('button', { name: /browse shared/i }).click()
    await viewerPage.getByRole('button', { name: `Pin Shared Dashboard ${suffix}` }).click()
    await viewerPage.getByRole('dialog').getByRole('button', { name: /^close$/i }).click()

    await viewerPage.getByRole('tab', { name: `Shared Dashboard ${suffix}` }).click()
    const viewerWidget = viewerPage.getByTestId(`device-control-${device.id}`)

    await expect(viewerWidget.getByTestId('device-state-text')).toBeVisible({ timeout: 15000 })

    const adminToggle = adminPage.getByTestId(`device-control-${device.id}`).getByTestId('device-toggle-switch')
    await adminToggle.click({ force: true })

    try {
      await expect(viewerWidget.getByTestId('device-state-text')).toContainText('On', { timeout: 90_000 })
    } catch {
      const viewerRealtime = await getRealtimeDiagnostics(viewerPage)
      const adminRealtime = await getRealtimeDiagnostics(adminPage)
      const viewerCanControl = await viewerWidget.getByTestId('device-toggle-input').getAttribute('data-can-control')
      throw new Error(
        `Viewer did not receive realtime ON update for device ${device.id}. viewerRealtime=${JSON.stringify(viewerRealtime)}, adminRealtime=${JSON.stringify(adminRealtime)}, viewerDataCanControl=${viewerCanControl}`,
      )
    }

    await adminContext.close()
    await viewerContext.close()
    await virtual.dispose()
    await api.dispose()
  })

  test('SignalR reconnect: frontend recovers after backend restart', async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(240_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-rt-reconnect`

    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resetVirtualDevices(virtual)
    const sourceId = `e2e-recon-light-${suffix}`
    await createVirtualLight(virtual, sourceId, `Reconnect Light ${suffix}`)
    await resyncVirtualDevices(api, pluginId)
    const device = await waitForDeviceBySourceId(api, sourceId)

    await json(
      await api.post('/api/dashboards/personal', {
        data: {
          name: `Reconnect Dashboard ${suffix}`,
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
      'create dashboard'
    )

    await loginThroughUi(page)
    await page.goto('/app/dashboard')
    await waitForSignalR(page)
    await page.getByRole('tab', { name: `Reconnect Dashboard ${suffix}` }).click()
    const reconnectWidget = page.getByTestId(`device-control-${device.id}`)
    await expect(reconnectWidget.getByTestId('device-state-text')).toContainText('Off')

    const backendContainer = process.env.E2E_BACKEND_CONTAINER
      ?? `${process.env.E2E_STACK_PREFIX ?? 'reeve-e2e'}-backend`
    const restartedAt = new Date()
    execFileSync('docker', ['restart', backendContainer], { stdio: 'inherit' })
    await waitFor('backend ready after restart', async () => {
      const response = await fetch(`${API_BASE_URL}/health/ready`).catch(() => null)
      return response?.ok
    }, 60_000, 1_000)

    await waitForDeviceHeardFrom(api, device.id, restartedAt)

    await waitForSignalR(page)

    await expect(reconnectWidget.getByTestId('device-toggle-switch')).toBeVisible({ timeout: 30000 })
    const toggleButton = reconnectWidget.getByTestId('device-toggle-switch')
    await toggleButton.click({ force: true })

    try {
      await expect(reconnectWidget.getByTestId('device-state-text')).toContainText('On', { timeout: 90_000 })
    } catch {
      const realtime = await getRealtimeDiagnostics(page)
      const canControl = await reconnectWidget.getByTestId('device-toggle-input').getAttribute('data-can-control')
      throw new Error(
        `Device did not return to ON after backend restart for ${device.id}. realtime=${JSON.stringify(realtime)}, dataCanControl=${canControl}`,
      )
    }

    await virtual.dispose()
    await api.dispose()
  })
})
