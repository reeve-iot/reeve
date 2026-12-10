import { expect, test, type Route } from '@playwright/test'
import { newApiContext } from '../support/api'
import { resetDatabase } from '../support/seed'
import { loginThroughUi } from '../support/ui'
import { skipWithoutAdminPassword } from '../support/prerequisites'

const POLLING_PLUGIN_TYPE_ID = 'e2e-polling-test'
const POLLING_INTERVAL_MS = 1000

test.describe('Suite: Config-flow polling re-arm', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run config-flow polling E2E tests.')

  test.beforeEach(async ({ request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await resetDatabase(api)
    await api.dispose()
  })

  test('client polls /submit repeatedly at intervalMs while server returns Poll', async ({ page }) => {
    const submitTimestamps: number[] = []
    let pollResponsesRemaining = 2

    await page.route(/\/api\/plugins\/types\b.*/, async (route: Route) => {
      const synthetic = {
        pluginTypeId: POLLING_PLUGIN_TYPE_ID,
        displayName: 'E2E Polling Plugin',
        description: 'Synthetic plugin used by the polling re-arm e2e test.',
        category: 'Test',
        instanceCount: 0,
        isLoaded: true,
        loadError: null,
        configurationSchema: [],
        supportsConfigFlow: true,
      }

      try {
        const realResponse = await route.fetch()
        const existing = await realResponse.json()
        const types = Array.isArray(existing) ? existing : []
        await route.fulfill({
          status: 200,
          contentType: 'application/json',
          body: JSON.stringify([synthetic, ...types]),
        })
      } catch {
        await route.fulfill({
          status: 200,
          contentType: 'application/json',
          body: JSON.stringify([synthetic]),
        })
      }
    })

    await page.route('**/api/plugins/config-flow/start', async (route: Route) => {
      await route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          flowId: 'e2e-polling-flow',
          step: {
            id: 'wait-for-button',
            title: 'Press the button',
            description: 'Press the device button to continue.',
            mode: 'Polling',
            pollIntervalMs: POLLING_INTERVAL_MS,
            allowBack: false,
          },
        }),
      })
    })

    await page.route('**/api/plugins/config-flow/*/submit', async (route: Route) => {
      submitTimestamps.push(Date.now())

      if (pollResponsesRemaining > 0) {
        pollResponsesRemaining -= 1
        await route.fulfill({
          status: 200,
          contentType: 'application/json',
          body: JSON.stringify({
            poll: true,
            pollIntervalMs: POLLING_INTERVAL_MS,
          }),
        })
      } else {
        await route.fulfill({
          status: 200,
          contentType: 'application/json',
          body: JSON.stringify({
            done: true,
            pluginInstanceId: '00000000-0000-0000-0000-000000000049',
          }),
        })
      }
    })

    await page.route('**/api/plugins/config-flow/*/abort', async (route: Route) => {
      await route.fulfill({ status: 204, body: '' })
    })

    await loginThroughUi(page)
    await page.goto('/app/admin/plugins')

    await page.getByRole('tab', { name: /available plugins/i }).click()
    const pluginCard = page.getByRole('group', { name: 'Plugin type E2E Polling Plugin' })
    await expect(pluginCard).toBeVisible()
    await pluginCard.getByRole('button', { name: /add instance/i }).click()

    await expect(page.getByRole('dialog')).toBeVisible()
    await expect(page.getByText(/press the device button/i)).toBeVisible()

    await expect
      .poll(() => submitTimestamps.length, {
        message: 'expected >= 3 /submit calls during the polling window',
        timeout: POLLING_INTERVAL_MS * 3 + 5000,
        intervals: [250],
      })
      .toBeGreaterThanOrEqual(3)

    for (let i = 1; i < submitTimestamps.length; i++) {
      const delta = submitTimestamps[i] - submitTimestamps[i - 1]
      expect(delta, `gap between submit #${i - 1} and #${i}`).toBeGreaterThanOrEqual(
        POLLING_INTERVAL_MS - 50,
      )
    }

    await expect(page.getByText(/plugin instance created successfully/i)).toBeVisible({
      timeout: POLLING_INTERVAL_MS * 2,
    })
  })
})
