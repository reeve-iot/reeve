import { expect, test } from '@playwright/test'
import { json, newApiContext, newVirtualDevicesContext } from '../support/api'
import { loginAsAdmin, resetDatabase, seedDevice } from '../support/functional-fixtures'
import { patchVirtualState } from '../support/virtual-devices'

test.describe('Dashboard widget (toggle → device → SignalR roundtrip)', () => {
  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)
    } finally {
      await api.dispose()
    }
  })

  test.afterEach(async ({ page }, testInfo) => {
    if (testInfo.status === testInfo.expectedStatus) return
    const diag = await page
      .evaluate(() => {
        const w = window as unknown as Record<string, unknown>
        return { received: w.__reeve_test_signalr_received__, signalr: w.__signalrDiag }
      })
      .catch(() => null)
    await testInfo.attach('signalr-diagnostics', {
      body: JSON.stringify(diag, null, 2),
      contentType: 'application/json',
    })
  })

  test('clicking the device toggle commands the virtual device AND the widget updates without reload', async ({
    page,
    request: baseRequest,
  }) => {
    test.setTimeout(60_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    try {
      const light = await seedDevice(api, 'Light', 'Roundtrip Light')

      await patchVirtualState(virtual, light.sourceId, { on: false, brightness: 50 })

      await json(
        await api.post('/api/dashboards/personal', {
          data: {
            name: 'Roundtrip Dashboard',
            definitionJson: JSON.stringify({
              version: 1,
              rootContainer: {
                id: 'root',
                layout: 'leaf',
                sizes: [],
                children: [],
                widgets: [
                  {
                    id: 'w1',
                    type: 'device',
                    label: 'Test Light',
                    deviceId: light.id,
                    hiddenCapabilities: [],
                  },
                ],
              },
            }),
          },
        }),
        'create roundtrip dashboard',
      )

      await loginAsAdmin(page)
      await page.goto('/app/dashboard')
      await page.getByRole('tab', { name: 'Roundtrip Dashboard' }).click()

      const stateText = page.getByTestId('device-state-text').first()
      await expect(stateText).toContainText(/OFF/i, { timeout: 10_000 })

      const toggle = page.getByTestId('device-toggle-switch').first()
      await expect(toggle).toBeVisible()
      await toggle.click()

      const deviceOnDeadline = Date.now() + 10_000
      let observedOn = false
      while (Date.now() < deviceOnDeadline) {
        const resp = await virtual.get(`/api/devices/${light.sourceId}`)
        if (resp.ok()) {
          const body = (await resp.json()) as { state: { on?: unknown } }
          if (body.state.on === true || body.state.on === 'ON') {
            observedOn = true
            break
          }
        }
        await page.waitForTimeout(250)
      }
      expect(observedOn, 'virtual device state.on must reach true after UI toggle').toBeTruthy()

      await expect(stateText).toContainText(/ON/i, { timeout: 10_000 })

      await patchVirtualState(virtual, light.sourceId, { on: false, brightness: 0 })
      await expect(stateText).toContainText(/OFF/i, { timeout: 10_000 })
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })

  test('dashboard with Device + Map widgets renders both on first paint', async ({
    page,
    request: baseRequest,
  }) => {
    test.setTimeout(45_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    try {
      const light = await seedDevice(api, 'Light', 'Multi Light')
      await patchVirtualState(virtual, light.sourceId, { on: true, brightness: 80 })

      await json(
        await api.post('/api/dashboards/personal', {
          data: {
            name: 'Multi Widget Dashboard',
            definitionJson: JSON.stringify({
              version: 1,
              rootContainer: {
                id: 'root',
                layout: 'leaf',
                sizes: [],
                children: [],
                widgets: [
                  { id: 'w1', type: 'device', label: 'Main Light', deviceId: light.id, hiddenCapabilities: [] },
                  {
                    id: 'w2',
                    type: 'map',
                    label: 'Home Map',
                    centerLat: 52.2297,
                    centerLng: 21.0122,
                    zoom: 12,
                    showLocations: true,
                    showGeofences: true,
                    historyHours: 24,
                  },
                ],
              },
            }),
          },
        }),
        'create multi-widget dashboard',
      )

      await loginAsAdmin(page)
      await page.goto('/app/dashboard')
      await page.getByRole('tab', { name: 'Multi Widget Dashboard' }).click()

      await expect(
        page.getByTestId('widget-header-title').filter({ hasText: 'Main Light' }),
      ).toBeVisible({ timeout: 10_000 })
      await expect(
        page.getByTestId('widget-header-title').filter({ hasText: 'Home Map' }),
      ).toBeVisible()
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })
})
