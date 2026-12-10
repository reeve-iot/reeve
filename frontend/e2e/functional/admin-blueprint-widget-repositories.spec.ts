import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { json, newApiContext } from '../support/api'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

interface RepositoryDto {
  id: string
  name: string
  url: string
  branch: string
  trustLevel: string
  rawUrlTemplate?: string | null
  enabled?: boolean
}

test.describe('Admin · Blueprint Repositories', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run admin blueprint repositories e2e tests.')

  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)
    } finally {
      await api.dispose()
    }
  })

  test('page renders header + seeded "Reeve Official Blueprints" placeholder repo', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-br-seed`

    try {
      const seeded = await json<RepositoryDto[]>(
        await api.get('/api/blueprints/repositories'),
        'fetch blueprint repos',
      )
      expect(seeded).toHaveLength(1)
      expect(seeded[0].name).toBe('Reeve Official Blueprints')
      expect(seeded[0].trustLevel).toBe('Verified')

      await loginThroughUi(page)
      await page.goto('/app/admin/blueprints/repositories')

      await expect(page.getByRole('heading', { name: 'Blueprint Repositories' })).toBeVisible()
      await expect(page.getByRole('button', { name: 'Add Repository' })).toBeVisible()
      const seededRow = page.getByRole('row').filter({ hasText: 'Reeve Official Blueprints' })
      await expect(seededRow).toBeVisible()
      await expect(seededRow.locator('.MuiChip-root').filter({ hasText: 'Trusted' })).toBeVisible()

      void suffix
    } finally {
      await api.dispose()
    }
  })

  test('admin adds a Community-trust blueprint repo via the dialog and the row + API entry persist', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-br-add`
    const name = `E2E Blueprint Repo ${suffix}`
    const url = `https://github.com/e2e-fixture/blueprints-${suffix}`

    try {
      await loginThroughUi(page)
      await page.goto('/app/admin/blueprints/repositories')

      await page.getByRole('button', { name: 'Add Repository' }).click()
      const dialog = page.getByRole('dialog', { name: 'Add Repository' })
      await expect(dialog).toBeVisible()

      await dialog.getByLabel('Name').fill(name)
      await dialog.getByRole('textbox', { name: 'URL', exact: true }).fill(url)

      const addButton = dialog.getByRole('button', { name: 'Add', exact: true })
      await expect(addButton).toBeEnabled()
      await addButton.click()
      await expect(dialog).not.toBeVisible({ timeout: 10_000 })

      const row = page.getByRole('row').filter({ hasText: name })
      await expect(row).toBeVisible({ timeout: 10_000 })
      await expect(row).toContainText(url)
      await expect(row.locator('.MuiChip-root').filter({ hasText: 'Community' })).toBeVisible()

      const repos = await json<RepositoryDto[]>(
        await api.get('/api/blueprints/repositories'),
        'list blueprint repos',
      )
      const created = repos.find((r) => r.name === name)
      expect(created, `repo "${name}" should be persisted`).toBeDefined()
      expect(created!.url).toBe(url)
      expect(created!.branch).toBe('main')
      expect(created!.trustLevel).toBe('Community')
    } finally {
      await api.dispose()
    }
  })

  test('admin deletes a blueprint repo through the confirmation dialog', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-br-delete`
    const name = `Delete Blueprint Repo ${suffix}`

    try {
      const created = await json<RepositoryDto>(
        await api.post('/api/blueprints/repositories', {
          data: {
            name,
            url: `https://github.com/e2e/delete-target-${suffix}`,
            branch: 'main',
            trustLevel: 'Community',
          },
        }),
        'seed blueprint repo',
      )

      await loginThroughUi(page)
      await page.goto('/app/admin/blueprints/repositories')

      const row = page.getByRole('row').filter({ hasText: name })
      await expect(row).toBeVisible({ timeout: 10_000 })

      await row.getByRole('button').last().click()

      const confirmDialog = page.getByRole('dialog', { name: 'Delete repository' })
      await expect(confirmDialog).toBeVisible()
      await expect(confirmDialog).toContainText(name)

      await confirmDialog.getByRole('button', { name: 'Cancel' }).click()
      await expect(confirmDialog).not.toBeVisible()
      await expect(row).toBeVisible()

      await row.getByRole('button').last().click()
      await expect(confirmDialog).toBeVisible()
      await confirmDialog.getByRole('button', { name: 'Delete', exact: true }).click()
      await expect(confirmDialog).not.toBeVisible({ timeout: 10_000 })
      await expect(row).toHaveCount(0, { timeout: 10_000 })

      const repos = await json<RepositoryDto[]>(
        await api.get('/api/blueprints/repositories'),
        'list after delete',
      )
      expect(repos.some((r) => r.id === created.id)).toBe(false)
    } finally {
      await api.dispose()
    }
  })
})

test.describe('Admin · Widget Repositories', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run admin widget repositories e2e tests.')

  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)
    } finally {
      await api.dispose()
    }
  })

  test('page renders header and a fresh installation seeds no widget repository', async ({ page, request }) => {
    const api = await newApiContext(request)

    try {
      const seeded = await json<RepositoryDto[]>(
        await api.get('/api/widgets/repositories'),
        'fetch widget repos',
      )
      expect(seeded).toHaveLength(0)

      await loginThroughUi(page)
      await page.goto('/app/admin/widgets/repositories')

      await expect(page.getByRole('heading', { name: 'Widget Repositories' })).toBeVisible()
      await expect(page.getByRole('button', { name: 'Add Repository' })).toBeVisible()
    } finally {
      await api.dispose()
    }
  })

  test('admin adds a Verified-trust widget repo via the dialog (Release source + Trust dropdown switched) and the row + API entry persist', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-wr-add`
    const name = `E2E Widget Repo ${suffix}`
    const url = `https://github.com/e2e-fixture/widgets-${suffix}`

    try {
      await loginThroughUi(page)
      await page.goto('/app/admin/widgets/repositories')

      await page.getByRole('button', { name: 'Add Repository' }).click()
      const dialog = page.getByRole('dialog', { name: 'Add widget repository' })
      await expect(dialog).toBeVisible()

      await dialog.getByRole('combobox').nth(0).click()
      await page.getByRole('option', { name: /Release/ }).click()

      await dialog.getByLabel('Name').fill(name)
      await dialog.getByRole('textbox', { name: 'URL', exact: true }).fill(url)
      await dialog.getByRole('combobox').nth(1).click()
      await page.getByRole('option', { name: 'Trusted' }).click()

      const addButton = dialog.getByRole('button', { name: 'Add', exact: true })
      await expect(addButton).toBeEnabled()
      await addButton.click()
      await expect(dialog).not.toBeVisible({ timeout: 10_000 })

      const row = page.getByRole('row').filter({ hasText: name })
      await expect(row).toBeVisible({ timeout: 10_000 })
      await expect(row).toContainText(url)
      await expect(row.locator('.MuiChip-root').filter({ hasText: 'Trusted' })).toBeVisible()

      const repos = await json<RepositoryDto[]>(
        await api.get('/api/widgets/repositories'),
        'list widget repos',
      )
      const created = repos.find((r) => r.name === name)
      expect(created, `repo "${name}" should be persisted`).toBeDefined()
      expect(created!.url).toBe(url)
      expect(created!.trustLevel).toBe('Verified')
    } finally {
      await api.dispose()
    }
  })
})
