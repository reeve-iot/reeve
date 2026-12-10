import { expect, test, type Route } from '@playwright/test'
import { newApiContext } from '../support/api'
import { resetDatabase } from '../support/seed'
import { loginThroughUi } from '../support/ui'
import { skipWithoutAdminPassword } from '../support/prerequisites'

const FLOW_PLUGIN_TYPE_ID = 'e2e-multistep-test'
const FLOW_ID = 'e2e-multistep-flow'
const INSTANCE_ID = '00000000-0000-0000-0000-000000000052'
const SENSITIVE_INPUT_VALUE = 'top-secret-value'

test.describe('Suite: Config-flow multi-step with Retry', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run config-flow multi-step E2E tests.')

  test.beforeEach(async ({ request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await resetDatabase(api)
    await api.dispose()
  })

  test('three-step flow with mid-flow Retry advances to Done and creates an instance', async ({ page }) => {
    let step2SubmitCount = 0
    const allSubmitBodies: unknown[] = []

    await page.route(/\/api\/plugins\/types\b.*/, async (route: Route) => {
      const synthetic = {
        pluginTypeId: FLOW_PLUGIN_TYPE_ID,
        displayName: 'E2E Multi-step Plugin',
        description: 'Synthetic plugin used by the multi-step e2e test.',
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
          flowId: FLOW_ID,
          step: {
            id: 'step1',
            title: 'Step 1 — Credentials',
            description: 'Enter your username and secret.',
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
              {
                name: 'secret',
                label: 'Secret',
                type: 'Password',
                required: true,
                sensitive: true,
                defaultValue: null,
                description: null,
              },
            ],
          },
        }),
      })
    })

    await page.route('**/api/plugins/config-flow/*/submit', async (route: Route) => {
      const postData = route.request().postDataJSON() as { stepId: string; answers: Record<string, unknown> }
      allSubmitBodies.push(postData)

      if (postData.stepId === 'step1') {
        await route.fulfill({
          status: 200,
          contentType: 'application/json',
          body: JSON.stringify({
            step: {
              id: 'step2',
              title: 'Step 2 — Verify code',
              description: 'Enter the verification code.',
              mode: 'Form',
              allowBack: false,
              fields: [
                {
                  name: 'code',
                  label: 'Verification Code',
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
        return
      }

      if (postData.stepId === 'step2') {
        step2SubmitCount += 1
        if (step2SubmitCount === 1) {
          await route.fulfill({
            status: 200,
            contentType: 'application/json',
            body: JSON.stringify({
              retry: true,
              message: 'Verification code incorrect. Please try again.',
            }),
          })
        } else {
          await route.fulfill({
            status: 200,
            contentType: 'application/json',
            body: JSON.stringify({
              step: {
                id: 'step3',
                title: 'Step 3 — Confirmation',
                description: 'Your integration is ready.',
                mode: 'InfoMessage',
                allowBack: false,
              },
            }),
          })
        }
        return
      }

      if (postData.stepId === 'step3') {
        await route.fulfill({
          status: 200,
          contentType: 'application/json',
          body: JSON.stringify({
            done: true,
            pluginInstanceId: INSTANCE_ID,
          }),
        })
        return
      }

      await route.fulfill({
        status: 400,
        contentType: 'application/json',
        body: JSON.stringify({ error: true, message: `Unknown stepId: ${postData.stepId}` }),
      })
    })

    await page.route('**/api/plugins/config-flow/*/abort', async (route: Route) => {
      await route.fulfill({ status: 204, body: '' })
    })

    await loginThroughUi(page)
    await page.goto('/app/admin/plugins')
    await page.getByRole('tab', { name: /available plugins/i }).click()
    const pluginCard = page.getByRole('group', { name: 'Plugin type E2E Multi-step Plugin' })
    await expect(pluginCard).toBeVisible()
    await pluginCard.getByRole('button', { name: /add instance/i }).click()

    const dialog = page.getByRole('dialog')
    await expect(dialog).toBeVisible()
    await expect(dialog.getByText('Step 1 — Credentials').first()).toBeVisible()

    const secretInput = page.getByLabel(/Secret/i)
    await expect(secretInput).toHaveAttribute('type', 'password')

    await page.getByLabel(/Username/i).fill('alice')
    await secretInput.fill(SENSITIVE_INPUT_VALUE)
    await page.getByRole('button', { name: /^Next$/ }).click()

    await expect(dialog.getByText('Step 2 — Verify code').first()).toBeVisible()
    await page.getByLabel(/Verification Code/i).fill('wrong-code')
    await page.getByRole('button', { name: /^Next$/ }).click()

    await expect(page.getByText(/Verification code incorrect/i)).toBeVisible()
    await expect(dialog.getByText('Step 2 — Verify code').first()).toBeVisible()

    await page.getByLabel(/Verification Code/i).fill('correct-code')
    await page.getByRole('button', { name: /^Next$/ }).click()

    await expect(dialog.getByText('Step 3 — Confirmation').first()).toBeVisible()
    await page.getByRole('button', { name: /^Continue$/ }).click()

    await expect(page.getByText(/plugin instance created successfully/i)).toBeVisible()

    expect(allSubmitBodies).toHaveLength(4)

    await expect(page.locator(`text=${SENSITIVE_INPUT_VALUE}`)).toHaveCount(0)
  })
})
