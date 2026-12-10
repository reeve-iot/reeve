import { expect, test, type Route } from '@playwright/test'
import { newApiContext } from '../support/api'
import { resetDatabase } from '../support/seed'
import { loginThroughUi } from '../support/ui'
import { skipWithoutAdminPassword } from '../support/prerequisites'

const FLOW_PLUGIN_TYPE_ID = 'e2e-multistep-nav'
const FLOW_ID_FIRST = 'e2e-nav-flow-1'
const FLOW_ID_SECOND = 'e2e-nav-flow-2'

test.describe('Suite: Config-flow multi-step navigation integrity', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run config-flow navigation e2e tests.')

  test.beforeEach(async ({ request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await resetDatabase(api)
    await api.dispose()
  })

  test('close → reopen starts a new flow at step 1 (abort on close)', async ({ page }) => {
    let startCallCount = 0
    let abortCallCount = 0

    await page.route(/\/api\/plugins\/types\b.*/, async (route: Route) => {
      const synthetic = {
        pluginTypeId: FLOW_PLUGIN_TYPE_ID,
        displayName: 'E2E Nav Plugin',
        description: 'Synthetic plugin used by the navigation e2e test.',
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
      startCallCount += 1
      const flowId = startCallCount === 1 ? FLOW_ID_FIRST : FLOW_ID_SECOND
      await route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          flowId,
          step: {
            id: 'step1',
            title: 'Step 1 — Credentials',
            description: 'Enter your credentials.',
            mode: 'Form',
            allowBack: false,
            fields: [
              {
                name: 'username',
                label: 'Username',
                type: 'Text',
                required: true,
                sensitive: false,
                defaultValue: null,
                description: null,
              },
            ],
          },
        }),
      })
    })

    await page.route('**/api/plugins/config-flow/*/submit', async (route: Route) => {
      const postData = route.request().postDataJSON() as { stepId: string }
      if (postData.stepId === 'step1') {
        await route.fulfill({
          status: 200,
          contentType: 'application/json',
          body: JSON.stringify({
            step: {
              id: 'step2',
              title: 'Step 2 — Verification',
              description: 'Enter the verification code.',
              mode: 'Form',
              allowBack: false,
              fields: [
                {
                  name: 'code',
                  label: 'Code',
                  type: 'Text',
                  required: true,
                  sensitive: false,
                  defaultValue: null,
                  description: null,
                },
              ],
            },
          }),
        })
      } else {
        await route.fulfill({ status: 400, body: '' })
      }
    })

    await page.route('**/api/plugins/config-flow/*/abort', async (route: Route) => {
      abortCallCount += 1
      await route.fulfill({ status: 204, body: '' })
    })

    await loginThroughUi(page)
    await page.goto('/app/admin/plugins')
    await page.getByRole('tab', { name: /available plugins/i }).click()
    const pluginCard = page.getByRole('group', { name: 'Plugin type E2E Nav Plugin' })
    await expect(pluginCard).toBeVisible()

    await pluginCard.getByRole('button', { name: /add instance/i }).click()
    await expect(page.getByRole('dialog')).toBeVisible()
    await expect(page.getByRole('dialog').getByText('Step 1 — Credentials').first()).toBeVisible()

    await page.getByLabel(/Username/i).fill('alice')
    await page.getByRole('button', { name: /^Next$/ }).click()
    await expect(page.getByRole('dialog').getByText('Step 2 — Verification').first()).toBeVisible()

    await page.getByRole('button', { name: /cancel/i }).click()
    await expect(page.getByRole('dialog')).not.toBeVisible()

    await expect.poll(() => abortCallCount).toBe(1)
    expect(startCallCount).toBe(1)

    await pluginCard.getByRole('button', { name: /add instance/i }).click()
    await expect(page.getByRole('dialog')).toBeVisible()

    await expect(page.getByRole('dialog').getByText('Step 1 — Credentials').first()).toBeVisible({
      timeout: 5000,
    })
    await expect(page.getByRole('dialog').getByRole('paragraph').filter({ hasText: 'Step 2 — Verification' })).not.toBeVisible()

    expect(startCallCount).toBe(2)
  })
})
