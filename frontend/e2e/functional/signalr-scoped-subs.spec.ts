import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { newApiContext, newVirtualDevicesContext } from '../support/api'
import {
  createVirtualLight,
  ensureVirtualDevicesPlugin,
  patchVirtualState,
  resetVirtualDevices,
  resyncVirtualDevices,
  waitForDeviceBySourceId,
} from '../support/virtual-devices'
import { loginThroughUi, waitForSignalR } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { randomUUID } from 'node:crypto'

test.describe('Suite: SignalR scoped subscriptions', () => {
  test.beforeEach(async ({ page, request: baseRequest }) => {
    page.on('console', msg => console.log(`BROWSER [${msg.type()}]: ${msg.text()}`))
    const api = await newApiContext(baseRequest)
    await resetDatabase(api)
    await api.dispose()
  })

  test('dashboard scoped to two devices filters a third authorized device client-side', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-scoped`

    await resetVirtualDevices(virtual)

    const sourceA = `e2e-scoped-a-${suffix}`
    const sourceB = `e2e-scoped-b-${suffix}`
    const sourceC = `e2e-scoped-c-${suffix}`
    await createVirtualLight(virtual, sourceA, `Scoped A ${suffix}`)
    await createVirtualLight(virtual, sourceB, `Scoped B ${suffix}`)
    await createVirtualLight(virtual, sourceC, `Scoped C ${suffix}`)

    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const deviceA = await waitForDeviceBySourceId(api, sourceA)
    const deviceB = await waitForDeviceBySourceId(api, sourceB)
    const deviceC = await waitForDeviceBySourceId(api, sourceC)

    await api.post('/api/dashboards/personal', {
      data: {
        name: `Scoped Dashboard ${suffix}`,
        definitionJson: JSON.stringify({
          version: 1,
          rootContainer: {
            id: randomUUID(),
            layout: 'leaf',
            sizes: [],
            children: [],
            widgets: [
              { id: randomUUID(), type: 'device', label: null, deviceId: deviceA.id, hiddenCapabilities: [] },
              { id: randomUUID(), type: 'device', label: null, deviceId: deviceB.id, hiddenCapabilities: [] },
            ],
          },
        }),
      },
    })

    await loginThroughUi(page)
    await page.goto('/app/dashboard')
    await waitForSignalR(page)
    await page.getByRole('tab', { name: `Scoped Dashboard ${suffix}` }).click()

    const widgetA = page.getByTestId(`device-control-${deviceA.id}`)
    const widgetB = page.getByTestId(`device-control-${deviceB.id}`)
    await expect(widgetA.getByTestId('device-state-text')).toBeVisible({ timeout: 15000 })
    await expect(widgetB.getByTestId('device-state-text')).toBeVisible({ timeout: 15000 })

    await page.evaluate(() => {
      ;(window as unknown as { __reeve_test_signalr_received__: Record<string, number> })
        .__reeve_test_signalr_received__ = {}
    })

    await patchVirtualState(virtual, sourceA, { on: true, brightness: 80 })
    for (let i = 0; i < 5; i++) {
      await patchVirtualState(virtual, sourceC, { on: i % 2 === 0, brightness: 10 + i })
    }

    await expect.poll(
      async () => {
        const counters = await page.evaluate(
          () => (window as unknown as { __reeve_test_signalr_received__: Record<string, number> })
            .__reeve_test_signalr_received__ ?? {},
        )
        return counters[deviceA.id] ?? 0
      },
      { timeout: 15000, intervals: [200, 500, 1000] },
    ).toBeGreaterThanOrEqual(1)

    await page.waitForTimeout(2000)

    const counters = await page.evaluate(
      () => (window as unknown as { __reeve_test_signalr_received__: Record<string, number> })
        .__reeve_test_signalr_received__ ?? {},
    )
    expect(
      counters[deviceA.id] ?? 0,
      `expected A events on the dashboard; counters=${JSON.stringify(counters)}`,
    ).toBeGreaterThanOrEqual(1)

    await expect(page.getByTestId(`device-control-${deviceC.id}`)).toHaveCount(0)

    await virtual.dispose()
    await api.dispose()
  })
})
