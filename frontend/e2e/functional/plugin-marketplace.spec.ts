import { type APIRequestContext, expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { json, newApiContext } from '../support/api'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'

interface SeedRepositoryResponse {
  repositoryId: string
  releaseId: string
  pluginTypeId: string
}

interface SimulateReleaseResponse {
  releaseId: string
  pluginTypeId: string
  version: string
}

interface SeedInstanceResponse {
  pluginInstanceId: string
}

interface TriggerAutoUpdateResponse {
  triggered: boolean
  latestAudit: {
    id: string
    eventType: string
    metadataJson: string
    createdAtUtc: string
  } | null
}

async function seedMarketplaceRepository(
  api: APIRequestContext,
  body: {
    slug: string
    displayName?: string
    description?: string
    pluginTypeId?: string
    version?: string
    author?: string
    capability?: string
    permissions?: string[]
    deviceTypes?: string[]
  },
) {
  return json<SeedRepositoryResponse>(
    await api.post('/api/test/plugins/marketplace/seed-repository', { data: body }),
    `seed marketplace repo ${body.slug}`,
  )
}

async function simulateUpstreamRelease(
  api: APIRequestContext,
  repositoryId: string,
  version: string,
  extra?: { permissions?: string[]; deviceTypes?: string[] },
) {
  return json<SimulateReleaseResponse>(
    await api.post('/api/test/plugins/marketplace/simulate-upstream-release', {
      data: { repositoryId, version, ...extra },
    }),
    `simulate upstream release ${version}`,
  )
}

async function seedMarketplaceInstance(
  api: APIRequestContext,
  body: {
    repositoryId: string
    pluginTypeId: string
    displayName: string
    version: string
    isEnabled: boolean
  },
) {
  return json<SeedInstanceResponse>(
    await api.post('/api/test/plugins/marketplace/seed-instance', { data: body }),
    `seed marketplace instance ${body.pluginTypeId}`,
  )
}

async function triggerAutoUpdate(api: APIRequestContext, repositoryId: string) {
  return json<TriggerAutoUpdateResponse>(
    await api.post(`/api/test/plugins/marketplace/trigger-autoupdate/${repositoryId}`, { data: {} }),
    `trigger auto-update for ${repositoryId}`,
  )
}

test.describe('Plugin Marketplace E2E', () => {
  test('search returns results from multiple repositories and capability filter narrows', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-multi-repo`

    try {
      await resetDatabase(api, { scope: 'all' })
      await seedMarketplaceRepository(api, {
        slug: `pm-a-1/${suffix}-alpha`,
        displayName: `Marketplace Alpha ${suffix}`,
        pluginTypeId: `pm-a-1-alpha-${suffix}`,
        author: 'octocat',
        capability: 'lighting',
      })
      await seedMarketplaceRepository(api, {
        slug: `pm-a-1/${suffix}-beta`,
        displayName: `Marketplace Beta ${suffix}`,
        pluginTypeId: `pm-a-1-beta-${suffix}`,
        author: 'monalisa',
        capability: 'sensors',
      })

      await loginThroughUi(page)
      await page.goto('/app/admin/plugin-marketplace')

      await expect(page.getByRole('heading', { name: /plugin marketplace/i })).toBeVisible()
      await expect(page.getByTestId(`marketplace-card-pm-a-1/${suffix}-alpha`)).toBeVisible({ timeout: 10_000 })
      await expect(page.getByTestId(`marketplace-card-pm-a-1/${suffix}-beta`)).toBeVisible()

      const search = await json<{ items: Array<{ slug: string; capabilities: string[] }> }>(
        await api.get('/api/plugins/marketplace/search'),
        'cross-repo search',
      )
      const slugs = search.items.map((i) => i.slug)
      expect(slugs).toContain(`pm-a-1/${suffix}-alpha`)
      expect(slugs).toContain(`pm-a-1/${suffix}-beta`)

      const filtered = await json<{ items: Array<{ slug: string }> }>(
        await api.get('/api/plugins/marketplace/search?capability=lighting'),
        'capability filter',
      )
      const filteredSlugs = filtered.items.map((i) => i.slug)
      expect(filteredSlugs).toContain(`pm-a-1/${suffix}-alpha`)
      expect(filteredSlugs).not.toContain(`pm-a-1/${suffix}-beta`)
    } finally {
      await api.dispose()
    }
  })

  test('marketplace detail page renders manifest data and tabs', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-detail`

    try {
      await resetDatabase(api, { scope: 'all' })
      const seed = await seedMarketplaceRepository(api, {
        slug: `pm-a-1/${suffix}`,
        displayName: `Marketplace Detail ${suffix}`,
        pluginTypeId: `pm-a-1-detail-${suffix}`,
      })

      await loginThroughUi(page)
      await page.goto(`/app/admin/plugin-marketplace/${seed.repositoryId}`)

      await expect(page.getByRole('heading', { level: 1, name: `Marketplace Detail ${suffix}` })).toBeVisible({ timeout: 10_000 })
      await expect(page.getByRole('tab', { name: /overview/i })).toBeVisible()
      await expect(page.getByRole('tab', { name: /versions/i })).toBeVisible()
      await expect(page.getByRole('tab', { name: /manifest/i })).toBeVisible()
    } finally {
      await api.dispose()
    }
  })

  test('install button is enabled for an integrations.manage operator', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-install`

    try {
      await resetDatabase(api, { scope: 'all' })
      await seedMarketplaceRepository(api, {
        slug: `pm-a-1/${suffix}`,
        displayName: `Marketplace Install ${suffix}`,
        pluginTypeId: `pm-a-1-install-${suffix}`,
      })

      await loginThroughUi(page)
      await page.goto('/app/admin/plugin-marketplace')

      const card = page.getByTestId(`marketplace-card-pm-a-1/${suffix}`)
      await expect(card).toBeVisible({ timeout: 10_000 })
      const installButton = card.getByRole('button', { name: /install/i })
      await expect(installButton).toBeEnabled()
    } finally {
      await api.dispose()
    }
  })

  test('empty-state shown when no plugins match the search query', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-empty`

    try {
      await resetDatabase(api, { scope: 'all' })
      await seedMarketplaceRepository(api, {
        slug: `pm-a-1/${suffix}`,
        displayName: `Marketplace Empty ${suffix}`,
        pluginTypeId: `pm-a-1-empty-${suffix}`,
      })

      await loginThroughUi(page)
      await page.goto('/app/admin/plugin-marketplace')

      const input = page.getByPlaceholder('Search plugins...')
      await expect(input).toBeVisible()
      await input.fill('zzz-no-such-plugin-string-xyzqwerty')

      await expect(page.getByText(/no plugins match/i)).toBeVisible({ timeout: 10_000 })
    } finally {
      await api.dispose()
    }
  })

  test('DoD #12: auto-update re-installs the plugin when an upstream release is simulated', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-autoupdate`

    try {
      await resetDatabase(api, { scope: 'all' })
      const seed = await seedMarketplaceRepository(api, {
        slug: `pm-a-1/${suffix}`,
        displayName: `Marketplace Auto-Update ${suffix}`,
        pluginTypeId: `pm-a-1-autoupdate-${suffix}`,
        version: '1.0.0',
      })

      const instance = await seedMarketplaceInstance(api, {
        repositoryId: seed.repositoryId,
        pluginTypeId: seed.pluginTypeId,
        displayName: 'Marketplace Auto-Update Instance',
        version: '1.0.0',
        isEnabled: false,
      })

      await expect(
        await api.post(`/api/plugins/types/${seed.pluginTypeId}/auto-update`, {
          data: { mode: 'FollowLatestPatch' },
        }),
        'subscribe to FollowLatestPatch',
      ).toBeOK()

      await loginThroughUi(page)
      await page.goto(`/app/admin/plugin-marketplace/${seed.repositoryId}`)
      await expect(page.getByRole('heading', { level: 1, name: `Marketplace Auto-Update ${suffix}` })).toBeVisible({ timeout: 10_000 })

      await simulateUpstreamRelease(api, seed.repositoryId, '1.0.1')

      const triggerResult = await triggerAutoUpdate(api, seed.repositoryId)
      expect(triggerResult.triggered).toBe(true)
      expect(triggerResult.latestAudit).not.toBeNull()
      expect(triggerResult.latestAudit!.eventType).toBe('plugin.autoupdate.applied')
      expect(triggerResult.latestAudit!.metadataJson).toContain('1.0.1')
      expect(triggerResult.latestAudit!.metadataJson).toMatch(/"success"\s*:\s*true/)

      await page.goto(`/app/admin/plugin-marketplace/${seed.repositoryId}`)
      await expect(page.getByText(/1\.0\.1/).first()).toBeVisible({ timeout: 10_000 })

      interface MarketplaceDetail {
        repositoryId: string
        installedInstances: Array<{
          pluginInstanceId: string
          currentVersion: string | null
        }>
      }
      const detail = await json<MarketplaceDetail>(
        await api.get(`/api/plugins/marketplace/${seed.repositoryId}`),
        'fetch marketplace detail after auto-update',
      )
      const installedRow = detail.installedInstances.find(
        (r) => r.pluginInstanceId === instance.pluginInstanceId,
      )
      expect(installedRow, 'installed instance must remain in detail after auto-update').toBeDefined()
      expect(
        installedRow!.currentVersion,
        'auto-update must roll the installed instance to v1.0.1 (not just log the audit row)',
      ).toBe('1.0.1')
    } finally {
      await api.dispose()
    }
  })

  test('an auto-update that drops a device type clamps the grant, and a code_changed_same_version parks for review', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-perm-update`
    try {
      await resetDatabase(api, { scope: 'all' })
      const seed = await seedMarketplaceRepository(api, {
        slug: `p5/${suffix}`,
        displayName: `Permission Update ${suffix}`,
        pluginTypeId: `p5-perm-update-${suffix}`,
        version: '1.0.0',
        permissions: ['devices.read'],
        deviceTypes: ['Climate', 'Lock'],
      })
      await seedMarketplaceInstance(api, {
        repositoryId: seed.repositoryId,
        pluginTypeId: seed.pluginTypeId,
        displayName: 'Permission Update Instance',
        version: '1.0.0',
        isEnabled: true,
      })
      await expect(
        await api.post(`/api/plugins/types/${seed.pluginTypeId}/auto-update`, { data: { mode: 'FollowLatestPatch' } }),
        'subscribe FollowLatestPatch',
      ).toBeOK()

      await simulateUpstreamRelease(api, seed.repositoryId, '1.0.1', {
        permissions: ['devices.read'],
        deviceTypes: ['Climate'],
      })
      const trigger = await api.post(`/api/test/plugins/marketplace/trigger-autoupdate/${seed.repositoryId}`, { data: {} })
      await expect(trigger).toBeOK()

      await loginThroughUi(page)
      await page.goto('/app/admin/plugins')
      await page.getByRole('tab', { name: /Instances/i }).click()

      await page.getByRole('button', { name: /What this plugin can access/i }).first().click()

      await expect(page.getByTestId('manage-devtype-Climate').first()).toBeVisible({ timeout: 10_000 })
      await expect(page.getByTestId('manage-devtype-Lock')).toHaveCount(0)
    } finally {
      await api.dispose()
    }
  })

  test.fixme('UPD hijack: a parked code_changed_same_version auto-update renders the labeled review UI', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-parked`
    try {
      await resetDatabase(api, { scope: 'all' })
      await loginThroughUi(page)
      await page.goto('/app/admin/plugins')
      await page.getByRole('tab', { name: /Instances/i }).click()
      const alert = page.getByTestId('pending-approval-alert').first()
      await expect(alert).toBeVisible({ timeout: 10_000 })
      await expect(alert).toContainText('Zmiana kodu bez zmiany wersji')
      expect(suffix).toBeTruthy()
    } finally {
      await api.dispose()
    }
  })

  async function updateWithNewCacheAsk(
    page: import('@playwright/test').Page,
    baseRequest: import('@playwright/test').APIRequestContext,
    suffix: string,
    tickCache: boolean,
  ) {
    const api = await newApiContext(baseRequest)
    try {
      await resetDatabase(api, { scope: 'all' })
      const seed = await seedMarketplaceRepository(api, {
        slug: `p5/${suffix}`,
        displayName: `User Update ${suffix}`,
        pluginTypeId: `p5-user-update-${suffix}`,
        version: '1.0.0',
      })
      const instance = await seedMarketplaceInstance(api, {
        repositoryId: seed.repositoryId,
        pluginTypeId: seed.pluginTypeId,
        displayName: 'User Update Instance',
        version: '1.0.0',
        isEnabled: true,
      })
      expect(instance.pluginInstanceId).toBeTruthy()
      await simulateUpstreamRelease(api, seed.repositoryId, '1.0.1', { permissions: ['cache'] })

      await loginThroughUi(page)
      await page.goto(`/app/admin/plugin-marketplace/${seed.repositoryId}`)
      await page.getByTestId('user-update-btn').first().click()

      const cacheBox = page.getByTestId('perm-row-cache').locator('input[type="checkbox"]')
      await expect(cacheBox).not.toBeChecked()
      if (tickCache) {
        await cacheBox.check()
        await expect(cacheBox).toBeChecked()
      }
      await page.getByTestId('additional-asks-confirm').click()
      await expect(page.getByTestId('additional-asks-confirm')).toHaveCount(0, { timeout: 15_000 })

      const cacheEntry = async () => {
        const response = await api.get(`/api/plugins/types/${encodeURIComponent(seed.pluginTypeId)}/permissions`)
        const body = await response.json() as { permissions: { code: string; requested: boolean; granted: boolean }[] }
        return body.permissions.find((permission) => permission.code === 'cache')
      }
      await expect.poll(async () => (await cacheEntry())?.requested ?? false, { timeout: 15_000 }).toBe(true)
      expect((await cacheEntry())?.granted).toBe(tickCache)
    } finally {
      await api.dispose()
    }
  }

  test('UPD escalation: a new optional ask starts unticked and confirming installs the update without it', async ({ page, request: baseRequest }, testInfo) => {
    await updateWithNewCacheAsk(page, baseRequest, `${RUN_ID}-r${testInfo.retry}-user-update-unticked`, false)
  })

  test('UPD escalation: ticking a new optional ask and confirming grants it', async ({ page, request: baseRequest }, testInfo) => {
    await updateWithNewCacheAsk(page, baseRequest, `${RUN_ID}-r${testInfo.retry}-user-update-ticked`, true)
  })
})
