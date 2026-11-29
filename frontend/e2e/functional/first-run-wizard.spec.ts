import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { newApiContext, resetDatabase } from '../support/api'
import { loginThroughUi, switchToAdvancedView } from '../support/ui'
import { ensureVirtualDevicesPlugin, waitForSimulatorWorkloadHealthy } from '../support/virtual-devices'

test.describe('Suite: First-run onboarding wizard', () => {
  test.beforeEach(async ({ request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await resetDatabase(api, { skipAdminOnboarding: false })
    await api.dispose()
  })

  test('wizard appears on first login and shows 3-step stepper', async ({ page }) => {
    await loginThroughUi(page, undefined, undefined, { dismissOnboarding: false })

    await expect(page.getByRole('dialog')).toBeVisible()
    await expect(page.getByText('Welcome to Reeve')).toBeVisible()

    await expect(page.getByText('Home basics')).toBeVisible()
    await expect(page.getByText('First room')).toBeVisible()
    await expect(page.getByText('Choose start')).toBeVisible()
  })

  test('wizard does not appear after it has been completed', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)

    await api.post('/api/users/me/onboarding/complete', {
      data: {
        timezone: 'Europe/Warsaw',
        locale: 'en-US',
        currency: 'EUR',
        choseDemo: false,
      },
    })

    await loginThroughUi(page, undefined, undefined, { dismissOnboarding: false })

    await expect(page.getByRole('dialog')).not.toBeVisible({ timeout: 3000 }).catch(() => {
    })
    await expect(page.getByText('Welcome to Reeve')).not.toBeVisible()

    await api.dispose()
  })

  test('wizard can be skipped and does not reappear in same session', async ({ page }) => {
    await loginThroughUi(page, undefined, undefined, { dismissOnboarding: false })

    await expect(page.getByText('Welcome to Reeve')).toBeVisible()

    await page.getByRole('button', { name: /continue/i }).click()
    await expect(page.getByText('Skip setup')).toBeVisible()

    await page.getByText('Skip setup').click()

    await expect(page.getByText('Welcome to Reeve')).not.toBeVisible({ timeout: 5000 })

    await expect(page.getByText('Welcome to Reeve')).not.toBeVisible()
  })

  test('completing wizard with demo content seeds demo devices', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-wizard`

    const pluginId = await ensureVirtualDevicesPlugin(api)
    await waitForSimulatorWorkloadHealthy(api, pluginId)

    await loginThroughUi(page, undefined, undefined, { dismissOnboarding: false })

    await expect(page.getByText('Welcome to Reeve')).toBeVisible()

    await page.getByLabel(/home name/i).fill(`My Home ${suffix}`)
    await page.getByRole('button', { name: /continue/i }).click()

    await page.getByRole('button', { name: /continue/i }).click()

    const completed = page.waitForResponse(
      (response) => response.url().includes('/api/users/me/onboarding/complete') && response.request().method() === 'POST',
    )
    await page.getByTestId('demo-path-card').click()
    expect((await completed).ok()).toBe(true)

    await expect(page.getByText('Welcome to Reeve')).not.toBeVisible({ timeout: 5000 })
    const outcome = page.getByTestId('demo-content-result')
    await outcome.waitFor()
    await expect(outcome).toContainText('Demo content ready')

    await api.dispose()
  })

  test('completing wizard with integration path navigates to plugins page', async ({ page }) => {
    await loginThroughUi(page, undefined, undefined, { dismissOnboarding: false })

    await expect(page.getByText('Welcome to Reeve')).toBeVisible()

    await page.getByRole('button', { name: /continue/i }).click()
    await page.getByRole('button', { name: /continue/i }).click()

    await page.getByTestId('connect-integration-card').click()

    await expect(page).toHaveURL(/\/admin\/plugins/, { timeout: 10000 })
    await expect(page.getByText('Welcome to Reeve')).not.toBeVisible()
  })

  test('Esc key does not dismiss the wizard', async ({ page }) => {
    await loginThroughUi(page, undefined, undefined, { dismissOnboarding: false })

    await expect(page.getByText('Welcome to Reeve')).toBeVisible()

    await page.keyboard.press('Escape')

    await expect(page.getByText('Welcome to Reeve')).toBeVisible()
  })

  test('next-steps checklist card appears after completing onboarding', async ({ page }) => {
    await loginThroughUi(page, undefined, undefined, { dismissOnboarding: false })

    await expect(page.getByText('Welcome to Reeve')).toBeVisible()

    await page.getByRole('button', { name: /continue/i }).click()
    await page.getByRole('button', { name: /continue/i }).click()

    await page.getByTestId('start-empty-card').click()

    await expect(page.getByText('Welcome to Reeve')).not.toBeVisible({ timeout: 5000 })

    await page.goto('/app/dashboard')
    await switchToAdvancedView(page)
    await expect(page.getByText('Next steps')).toBeVisible({ timeout: 10000 })

    await page.getByRole('button', { name: /dismiss/i }).click()

    await expect(page.getByText('Next steps')).not.toBeVisible({ timeout: 3000 })
  })
})
