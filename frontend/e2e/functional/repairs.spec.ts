import { expect, test } from '@playwright/test'
import { json, newApiContext } from '../support/api'
import { loginAsAdmin, resetDatabase } from '../support/functional-fixtures'

test.describe('Plugin alerts on System status', () => {
  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    await resetDatabase(api)
    await api.dispose()
  })

  test('lists a seeded issue and silences it', async ({ page, request }) => {
    const api = await newApiContext(request)
    const seeded = await json<{ issueId: string }>(
      await api.post('/api/test/repairs/seed-issue', {
        data: {
          pluginTypeId: 'virtual-devices',
          pluginDisplayName: 'Virtual Devices',
          code: 'e2e-token-expired',
          severity: 'Error',
          message: 'OAuth token expired for the Virtual Devices plugin.',
          fixHint: 'Re-authorise on the Plugin Repositories page.',
        },
      }),
      'seed repair issue',
    )

    await loginAsAdmin(page)
    await page.goto('/app/system/alerts?box=PluginsAndWorkloads')

    await expect(page).toHaveURL(/\/app\/system\/alerts\?box=PluginsAndWorkloads/)
    const issueCard = page.getByTestId(`alert-item-${seeded.issueId}`)
    await expect(issueCard).toBeVisible()
    await expect(issueCard).toContainText('OAuth token expired')
    const badge = page.getByTestId('system-sidebar-badge')
    await expect(badge).toBeVisible()
    const before = Number(await badge.locator('.MuiBadge-badge').textContent())

    await issueCard.getByRole('button', { name: /actions for/i }).click()
    await page.getByRole('menuitem', { name: 'Silence forever' }).click()
    await expect(issueCard).toBeHidden()
    if (before === 1) await expect(badge).toBeHidden()
    else await expect(badge.locator('.MuiBadge-badge')).toHaveText(String(before - 1))

    await api.dispose()
  })
})
