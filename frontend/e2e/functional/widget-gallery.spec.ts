import { type APIRequestContext, expect, test } from '@playwright/test'
import { json, newApiContext } from '../support/api'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

test.describe('Widget Gallery', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run widget gallery E2E tests.')

  let api: APIRequestContext

  test.beforeAll(async ({ request }) => {
    api = await newApiContext(request)
    await resetDatabase(api)
  })

  test.afterAll(async () => {
    await api.dispose()
  })

  test('gallery page renders the empty state on a clean environment', async ({ page }) => {
    const gallery = await json<{ items: unknown[]; totalCount: number }>(
      await api.get('/api/widgets/gallery'),
      'fetch widget gallery',
    )
    expect(gallery.items).toHaveLength(0)
    expect(gallery.totalCount).toBe(0)

    await loginThroughUi(page)
    await page.goto('/app/widgets/gallery')

    await expect(page.getByRole('heading', { name: 'Widget Gallery' })).toBeVisible()

    await expect(page.getByTestId('widget-card')).toHaveCount(0)
    await expect(page.getByText(/no widgets found/i)).toBeVisible()
  })
})
