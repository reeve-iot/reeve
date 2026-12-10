import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { json, newApiContext } from '../support/api'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

interface StorageProvider {
  name: string
  kind: 'database' | 'filesystem' | 's3'
  origin: 'builtIn' | 'database' | 'managed'
  bucket: string | null
  rootPath: string | null
  secretKeySet: boolean
}

interface BackendState {
  activeBackend: string
  providers: StorageProvider[]
  health: { ok: boolean; error: string | null; durationMs: number }
}

interface MigrationState {
  id: string | null
  status: string | null
  sourceBackend: string | null
  targetBackend: string | null
}

function providerName(prefix: string, retry: number): string {
  return `${prefix}-${RUN_ID}-r${retry}`.toLowerCase().replace(/[^a-z0-9-]/g, '-').slice(0, 60)
}

test.describe('Admin · Object Storage', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run admin storage e2e tests.')

  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)
    } finally {
      await api.dispose()
    }
  })

  test('storage page lists the built-in database provider as active with a successful health probe', async ({ page, request }) => {
    const api = await newApiContext(request)

    try {
      const apiState = await json<BackendState>(await api.get('/api/admin/storage'), 'fetch storage backend state')
      expect(apiState.activeBackend).toBe('db')
      expect(apiState.providers.map((provider) => provider.name)).toContain('db')
      expect(apiState.health.ok, 'storage backend health probe should pass on a fresh DB').toBe(true)

      await loginThroughUi(page)
      await page.goto('/app/admin/storage')

      await expect(page.getByRole('heading', { name: /object storage/i })).toBeVisible()
      const databaseRow = page.getByTestId('provider-row-db')
      await expect(databaseRow).toBeVisible()
      await expect(databaseRow.getByTestId('active-backend-chip')).toBeVisible()
      await expect(databaseRow.getByRole('button', { name: /^remove/i })).toHaveCount(0)
      await expect(page.locator('.MuiChip-root').filter({ hasText: /^OK$/ })).toBeVisible()
      await expect(page.getByText(/\d+ ms/)).toBeVisible()
    } finally {
      await api.dispose()
    }
  })

  test('migration status panel shows empty-state copy when no migration has been run', async ({ page, request }) => {
    const api = await newApiContext(request)

    try {
      const migration = await json<MigrationState>(await api.get('/api/admin/storage/migration'), 'fetch migration state')
      expect(migration.id).toBeNull()
      expect(migration.status).toBeNull()

      await loginThroughUi(page)
      await page.goto('/app/admin/storage')

      await expect(page.getByRole('heading', { name: /migration status/i })).toBeVisible()
      await expect(page.getByText('No migrations have been started.')).toBeVisible()
      await expect(page.getByTestId('migration-status-chip')).toHaveCount(0)
      await expect(page.getByTestId('purge-button')).toHaveCount(0)
    } finally {
      await api.dispose()
    }
  })

  test('adding an S3 provider lists it with a secret hint and never returns the secret', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const name = providerName('e2e-s3', testInfo.retry)

    try {
      await loginThroughUi(page)
      await page.goto('/app/admin/storage')

      await page.getByTestId('add-provider-button').click()
      const dialog = page.getByRole('dialog')
      await dialog.getByLabel(/^name/i).fill(name)
      await dialog.getByLabel(/^bucket/i).fill(`e2e-bucket-${name}`)
      await dialog.getByLabel(/access key/i).fill('AKIAEXAMPLE12345')
      await dialog.getByLabel(/secret key/i).fill('s3-secret-do-not-use')
      await dialog.getByRole('button', { name: 'Save' }).click()

      const row = page.getByTestId(`provider-row-${name}`)
      await expect(row).toBeVisible()
      await expect(row.getByText('secret set')).toBeVisible()

      const response = await api.get('/api/admin/storage')
      const body = await response.text()
      expect(body).not.toContain('s3-secret-do-not-use')
      const state = JSON.parse(body) as BackendState
      expect(state.providers.find((provider) => provider.name === name)?.secretKeySet).toBe(true)
    } finally {
      await api.dispose()
    }
  })

  test('adding a filesystem provider asks for a root path instead of S3 fields', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const name = providerName('e2e-fs', testInfo.retry)

    try {
      await loginThroughUi(page)
      await page.goto('/app/admin/storage')

      await page.getByTestId('add-provider-button').click()
      const dialog = page.getByRole('dialog')
      await dialog.getByLabel(/^name/i).fill(name)
      await dialog.getByLabel(/^kind/i).click()
      await page.getByRole('option', { name: 'filesystem' }).click()

      await expect(dialog.getByLabel(/^bucket/i)).toHaveCount(0)
      const save = dialog.getByRole('button', { name: 'Save' })
      await expect(save).toBeDisabled()
      await dialog.getByLabel(/root path/i).fill(`/var/lib/reeve/object-storage-${name}`)
      await expect(save).toBeEnabled()
      await save.click()

      await expect(page.getByTestId(`provider-row-${name}`)).toBeVisible()
    } finally {
      await api.dispose()
    }
  })

  test('editing a provider keeps its stored secret when the field is left empty', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const name = providerName('e2e-edit', testInfo.retry)

    try {
      const created = await api.post('/api/admin/storage/providers', {
        data: { name, kind: 's3', bucket: `e2e-bucket-${name}`, accessKey: 'AKIAEXAMPLE12345', secretKey: 'first-secret', region: 'us-east-1', forcePathStyle: false },
      })
      expect(created.ok(), 'create provider through the API').toBe(true)

      await loginThroughUi(page)
      await page.goto('/app/admin/storage')

      await page.getByRole('button', { name: `Edit ${name}` }).click()
      const dialog = page.getByRole('dialog')
      await expect(dialog.getByText('Leave empty to keep the stored secret.')).toBeVisible()
      await dialog.getByLabel(/^region/i).fill('eu-west-1')
      await dialog.getByRole('button', { name: 'Save' }).click()
      await expect(dialog).toBeHidden()

      const state = await json<BackendState>(await api.get('/api/admin/storage'), 'fetch storage state')
      expect(state.providers.find((provider) => provider.name === name)?.secretKeySet).toBe(true)
    } finally {
      await api.dispose()
    }
  })

  test('a refused add shows the reason in the dialog', async ({ page, request }) => {
    const api = await newApiContext(request)

    try {
      await loginThroughUi(page)
      await page.goto('/app/admin/storage')

      await page.getByTestId('add-provider-button').click()
      const dialog = page.getByRole('dialog')
      await dialog.getByLabel(/^name/i).fill('db')
      await dialog.getByLabel(/^bucket/i).fill('e2e-bucket-reserved')
      await dialog.getByLabel(/access key/i).fill('AKIAEXAMPLE12345')
      await dialog.getByLabel(/secret key/i).fill('s3-secret-do-not-use')
      await dialog.getByRole('button', { name: 'Save' }).click()

      await expect(dialog.getByRole('alert')).toContainText(/reserved/i)
    } finally {
      await api.dispose()
    }
  })

  test('the switch dialog opens for an inactive provider and can be cancelled', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const name = providerName('e2e-switch', testInfo.retry)

    try {
      const created = await api.post('/api/admin/storage/providers', {
        data: { name, kind: 's3', bucket: `e2e-bucket-${name}`, accessKey: 'AKIAEXAMPLE12345', secretKey: 'first-secret', region: 'us-east-1', forcePathStyle: false },
      })
      expect(created.ok(), 'create provider through the API').toBe(true)

      await loginThroughUi(page)
      await page.goto('/app/admin/storage')

      await page.getByRole('button', { name: `Switch to ${name}` }).click()
      const dialog = page.getByRole('dialog')
      await expect(dialog.getByTestId('start-switch-button')).toBeEnabled()
      await dialog.getByRole('button', { name: 'Cancel' }).click()
      await expect(dialog).toBeHidden()
    } finally {
      await api.dispose()
    }
  })
})
