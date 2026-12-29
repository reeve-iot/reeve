import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { json, newApiContext } from '../support/api'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

interface PluginRepositoryDto {
  id: string
  slug: string
  displayName: string
  description: string | null
  lastSyncedAtUtc: string | null
  lastSyncError: string | null
}

test.describe('Admin · Plugin Repositories', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run admin plugin repositories e2e tests.')

  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    try {
      await resetDatabase(api, { scope: 'all' })
    } finally {
      await api.dispose()
    }
  })

  test('empty state copy renders when no repositories are registered', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-pr-empty`

    try {
      const initial = await json<PluginRepositoryDto[]>(
        await api.get('/api/plugins/repositories'),
        'fetch plugin repositories',
      )
      expect(initial, 'fresh DB has no plugin repositories').toHaveLength(0)

      await loginThroughUi(page)
      await page.goto('/app/admin/plugin-repositories')

      await expect(page.getByRole('heading', { name: 'Plugin repositories' })).toBeVisible()
      await expect(page.getByText('No plugin repositories yet.')).toBeVisible()
      await expect(
        page.getByText(/Add a GitHub repository .* that publishes a reeve-plugin\.json/),
      ).toBeVisible()

      await expect(page.getByRole('button', { name: 'Add repository' })).toBeVisible()

      void suffix
    } finally {
      await api.dispose()
    }
  })

  test('Add repository dialog validates the slug regex and persists a valid entry', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-pr-add`
    const slug = `e2e/test-${suffix}`
    const displayName = `E2E Plugin Repo ${suffix}`
    const description = `E2E plugin repo description for ${suffix}`

    try {
      await loginThroughUi(page)
      await page.goto('/app/admin/plugin-repositories')

      await page.getByRole('button', { name: 'Add repository' }).click()
      const dialog = page.getByRole('dialog')
      await expect(dialog).toBeVisible()
      await expect(dialog.getByRole('heading', { name: 'Add plugin repository' })).toBeVisible()

      await dialog.getByLabel('plugin repository slug').fill('invalid-no-slash')
      await dialog.getByRole('button', { name: 'Add' }).click()
      await expect(dialog.getByText('Slug must be in the form owner/repo.')).toBeVisible()
      await expect(dialog).toBeVisible()

      await dialog.getByLabel('plugin repository slug').fill(slug)
      await dialog.getByLabel('plugin repository display name').fill(displayName)
      await dialog.getByLabel('Description (optional)').fill(description)
      await dialog.getByRole('button', { name: 'Add' }).click()
      await expect(dialog).not.toBeVisible({ timeout: 10_000 })

      const row = page.getByRole('row').filter({ hasText: slug })
      await expect(row).toBeVisible({ timeout: 10_000 })
      await expect(row).toContainText(displayName)

      const repos = await json<PluginRepositoryDto[]>(
        await api.get('/api/plugins/repositories'),
        'list plugin repos',
      )
      const created = repos.find((r) => r.slug === slug)
      expect(created, `repo with slug "${slug}" should be persisted`).toBeDefined()
      expect(created!.displayName).toBe(displayName)
      expect(created!.description).toBe(description)

      await expect
        .poll(
          async () => {
            const current = await json<PluginRepositoryDto[]>(
              await api.get('/api/plugins/repositories'),
              'list plugin repos after the first sync',
            )
            return current.find((r) => r.slug === slug)?.lastSyncError ?? null
          },
          { message: 'a repository that was just added is synced without being asked', timeout: 60_000 },
        )
        .not.toBeNull()
    } finally {
      await api.dispose()
    }
  })

  test('Delete confirmation dialog requires explicit confirm and removes the row', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-pr-delete`
    const slug = `e2e/delete-me-${suffix}`
    const displayName = `Delete Me ${suffix}`

    try {
      const created = await json<PluginRepositoryDto>(
        await api.post('/api/plugins/repositories', {
          data: { slug, displayName, description: 'To be deleted' },
        }),
        'seed plugin repo',
      )

      await loginThroughUi(page)
      await page.goto('/app/admin/plugin-repositories')

      const row = page.getByRole('row').filter({ hasText: slug })
      await expect(row).toBeVisible({ timeout: 10_000 })

      await row.getByRole('button', { name: `delete ${slug}` }).click()

      const confirmDialog = page.getByRole('dialog', { name: /Remove plugin repository\?/i })
      await expect(confirmDialog).toBeVisible()

      await confirmDialog.getByRole('button', { name: 'Cancel' }).click()
      await expect(confirmDialog).not.toBeVisible()
      await expect(row).toBeVisible()

      await row.getByRole('button', { name: `delete ${slug}` }).click()
      await expect(confirmDialog).toBeVisible()
      await confirmDialog.getByRole('button', { name: 'Remove' }).click()
      await expect(confirmDialog).not.toBeVisible({ timeout: 10_000 })
      await expect(row).toHaveCount(0, { timeout: 10_000 })

      const repos = await json<PluginRepositoryDto[]>(
        await api.get('/api/plugins/repositories'),
        'list plugin repos post-delete',
      )
      expect(repos.some((r) => r.id === created.id)).toBe(false)
    } finally {
      await api.dispose()
    }
  })
})
