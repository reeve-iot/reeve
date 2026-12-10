import { expect, test } from '@playwright/test'
import { newApiContext } from '../support/api'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

test.describe('Personal Access Token — scoped lifecycle', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run scoped PAT E2E tests.')

  test('create scoped token, in-scope 200, out-of-scope 403, revoke, 401', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await resetDatabase(api)

    await loginThroughUi(page)

    await page.request.post('/api/users/me/onboarding/skip').catch(() => {})

    await page.goto('/app/settings/tokens', { waitUntil: 'domcontentloaded' })
    await expect(page.getByText(/personal access tokens/i).first()).toBeVisible()

    await page.getByRole('button', { name: /create token/i }).click()
    const dialog = page.getByRole('dialog').filter({ hasText: /create personal access token/i })
    await expect(dialog).toBeVisible()

    await dialog.getByLabel(/^name$/i).fill('scoped-e2e-token')

    const fullAccessToggle = dialog.getByRole('switch', { name: /full access/i })
    await expect(fullAccessToggle).toBeChecked()
    await fullAccessToggle.click()

    const devicesViewCheckbox = dialog.getByRole('checkbox', { name: 'devices.view' })
    await expect(devicesViewCheckbox).toBeVisible({ timeout: 10_000 })
    await devicesViewCheckbox.check()

    await dialog.getByLabel(/ip allowlist/i).fill('0.0.0.0/0\n::/0')

    await dialog.getByLabel(/notes/i).fill('e2e-scoped-token-marker')

    await dialog.getByRole('button', { name: /^create token$/i }).click()

    const revealDialog = page.getByRole('dialog').filter({ hasText: /save your new token/i })
    await expect(revealDialog).toBeVisible({ timeout: 15_000 })

    const tokenInput = revealDialog.locator('textarea, input').filter({ hasNotText: '' }).first()
    await expect(tokenInput).toBeVisible()
    let rawToken = await tokenInput.inputValue()
    if (!rawToken.startsWith('pat_')) {
      const candidates = await revealDialog.locator('textarea, input').all()
      for (const candidate of candidates) {
        const value = await candidate.inputValue().catch(() => '')
        if (value.startsWith('pat_')) {
          rawToken = value
          break
        }
      }
    }
    expect(rawToken, 'reveal dialog must expose a pat_-prefixed raw token').toMatch(/^pat_/)

    await revealDialog.getByRole('button', { name: /i have saved the token/i }).click()
    await expect(revealDialog).not.toBeVisible()

    const inScopeResponse = await page.request.fetch('/api/devices', {
      headers: { Authorization: `Bearer ${rawToken}` },
    })
    expect(
      inScopeResponse.status(),
      `GET /api/devices must succeed for a token with devices.view (got ${inScopeResponse.status()})`,
    ).toBe(200)

    const outOfScopeResponse = await page.request.fetch('/api/automations', {
      headers: { Authorization: `Bearer ${rawToken}` },
    })
    expect(
      outOfScopeResponse.status(),
      `GET /api/automations must be 403 for a token without automations.manage (got ${outOfScopeResponse.status()})`,
    ).toBe(403)

    await page.goto('/app/settings/tokens', { waitUntil: 'domcontentloaded' })

    const tokenRow = page.getByRole('row').filter({ hasText: 'scoped-e2e-token' })
    await expect(tokenRow).toBeVisible()

    await expect(tokenRow).toContainText(/1 permission/i)

    await tokenRow.getByRole('button', { name: /revoke scoped-e2e-token/i }).click()

    const revokeDialog = page.getByRole('dialog').filter({ hasText: /revoke token/i })
    await expect(revokeDialog).toBeVisible()
    await revokeDialog.getByRole('button', { name: /^revoke$/i }).click()

    await expect(tokenRow).toContainText(/revoked/i)

    const revokedResponse = await page.request.fetch('/api/devices', {
      headers: { Authorization: `Bearer ${rawToken}` },
    })
    expect(
      revokedResponse.status(),
      `Revoked token must produce 401 on any endpoint (got ${revokedResponse.status()})`,
    ).toBe(401)

    await api.dispose()
  })
})
