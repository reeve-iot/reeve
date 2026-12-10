import { randomUUID } from 'node:crypto'
import { expect, test, type APIRequestContext, type Page } from '@playwright/test'
import { ADMIN_PASSWORD, RUN_ID } from './support/env'
import { createRole, createUser, json, newApiContext, resetDatabase } from './support/api'
import { loginThroughUi, signOut } from './support/ui'
import { seedDeploymentBearingRelease, type DeploymentManifestSeed } from './support/functional-fixtures'
import { skipWithoutAdminPassword } from './support/prerequisites'

const ATTACHMENT_SLOT_WITHOUT_HOST_NETWORK: DeploymentManifestSeed = {
  schemaVersion: 1,
  workloads: [
    {
      id: 'lan-bridge',
      displayName: 'LAN bridge',
      image: {
        ref: 'ghcr.io/reeve-iot/e2e-workloads-approve-gate',
        digest: `sha256:${'4'.repeat(64)}`,
      },
      kind: 'single-node',
      network: {
        hostNetwork: false,
        attachments: [{ parameter: 'lanAttachment', description: 'The operator network to join' }],
      },
      health: { mode: 'container' },
      extensions: { reeve: { protocol: { version: '1', minSupported: '1' } } },
      parameters: [
        {
          name: 'lanAttachment',
          type: 'networkAttachment',
          displayName: 'LAN network',
          required: false,
        },
      ],
    },
  ],
}

interface DeploymentReleaseTarget {
  repositoryId: string
  version: string
  pluginTypeId: string
  requiresApprove: boolean
}

interface PluginRepositorySummary {
  id: string
}

interface PluginReleaseSummary {
  version: string
  manifestJson: string | null
  isYanked?: boolean
}

interface WorkloadConsentPreview {
  ok: boolean
  requiresApprove?: boolean
  workloads?: Array<{ requiresApprove?: boolean }>
}

async function findDeploymentRelease(api: APIRequestContext): Promise<DeploymentReleaseTarget | null> {
  const repositories = await json<PluginRepositorySummary[]>(
    await api.get('/api/plugins/repositories'),
    'list plugin repositories',
  )

  for (const repo of repositories) {
    const releasesResponse = await api.get(`/api/plugins/repositories/${repo.id}/releases`)
    if (!releasesResponse.ok()) continue
    const releases = (await releasesResponse.json()) as PluginReleaseSummary[]

    for (const release of releases) {
      if (release.isYanked) continue
      const manifest = parseManifest(release.manifestJson)
      if (!manifestHasDeployment(manifest)) continue

      const requiresApprove = await previewRequiresApprove(api, repo.id, release.version)
      return {
        repositoryId: repo.id,
        version: release.version,
        pluginTypeId: typeof manifest?.pluginTypeId === 'string' ? manifest.pluginTypeId : '(unknown)',
        requiresApprove,
      }
    }
  }

  return null
}

function parseManifest(raw: string | null): Record<string, unknown> | null {
  if (!raw) return null
  try {
    return JSON.parse(raw) as Record<string, unknown>
  } catch {
    return null
  }
}

function manifestHasDeployment(manifest: Record<string, unknown> | null): boolean {
  const deployment = manifest?.deployment
  return !!deployment && typeof deployment === 'object'
}

async function previewRequiresApprove(api: APIRequestContext, repositoryId: string, version: string): Promise<boolean> {
  const response = await api.post('/api/workloads/install-preview/consent', {
    data: { repositoryId, version },
  })
  if (!response.ok()) return false
  const preview = (await response.json()) as WorkloadConsentPreview
  return Boolean(preview.requiresApprove) || (preview.workloads ?? []).some((w) => Boolean(w.requiresApprove))
}

test.describe.serial('Workloads install wizard', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run workloads wizard e2e tests.')

  let deploymentRelease: DeploymentReleaseTarget | null = null
  const noProviderSkipReason =
    'No workload provider exists in the e2e stack, so no workload can reach a status. ' +
    '`InMemoryWorkloadProvider` is DELIBERATELY not registered in a normal backend ' +
    '(ServiceCollectionExtensions.cs), `deploy/docker-compose.e2e.yml` configures no workload provider, ' +
    'and the real Kubernetes/Docker providers need a live cluster / socket. This test runs once a ' +
    'provider is available to the e2e stack; the deployment-bearing release it needs is now seeded here.'

  test.beforeAll(async () => {
    if (!ADMIN_PASSWORD) return
    const api = await newApiContext()
    try {
      await resetDatabase(api, { scope: 'all' })
      const seeded = await seedDeploymentBearingRelease(api, {
        slug: `reeve-e2e/workloads-approve-gate-${RUN_ID}-${randomUUID().slice(0, 8)}`,
        displayName: 'E2E workloads approve gate',
        pluginTypeId: `e2e-workloads-approve-gate-${randomUUID().slice(0, 8)}`,
        deployment: ATTACHMENT_SLOT_WITHOUT_HOST_NETWORK,
      })
      deploymentRelease = await findDeploymentRelease(api)
      if (deploymentRelease === null) {
        throw new Error(
          `workloads.spec.ts setup: seeded a deployment-bearing release (${seeded.repositoryId}@${seeded.version}) ` +
          'but findDeploymentRelease() found none through /api/plugins/repositories — the wizard would not render.',
        )
      }
      if (deploymentRelease.repositoryId !== seeded.repositoryId) {
        throw new Error(
          `workloads.spec.ts setup: the probe found repository ${deploymentRelease.repositoryId} but the seed created ` +
          `${seeded.repositoryId}; the database was not clean.`,
        )
      }
    } finally {
      await api.dispose()
    }
  })

  test('consent step blocks advance for a privileged deployment when the operator lacks workloads.approve', async ({ page }, testInfo) => {
    const target = deploymentRelease!
    expect(
      target.requiresApprove,
      `The seeded release ${target.pluginTypeId} declares an attachment slot at hostNetwork:false, so the ` +
        'consent preview must report requiresApprove — that is exactly the hole. It did not.',
    ).toBe(true)

    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const api = await newApiContext()
    try {
      const role = await createRole(api, `E2E Workloads Installer ${suffix}`, ['integrations.manage'])
      const userName = `e2e-wl-installer-${suffix}`
      const password = `E2E-wl-${suffix}!`
      await createUser(api, userName, `E2E Workloads Installer ${suffix}`, password, [role.id])

      await loginThroughUi(page, userName, password)
      await openInstallWizard(page, target)

      await expect(page.getByTestId('approve-required-notice')).toBeVisible()
      await expect(page.getByTestId('wizard-next')).toBeDisabled()
      await expect(page.getByTestId('wizard-blocking-reason')).toContainText(/workloads\.approve permission/i)

      await page.getByTestId('consent-ack').getByRole('checkbox').check()
      await expect(page.getByTestId('wizard-next')).toBeDisabled()

      await page.getByRole('button', { name: 'Cancel' }).click()
      await expect(page.getByTestId('consent-ack')).toBeHidden()
    } finally {
      await api.dispose()
      await signOut(page).catch(() => {})
    }
  })

  test('walks consent → provider → prerequisites → parameters → deploy and the workload appears with a status', async ({ page }, testInfo) => {
    test.skip(true, noProviderSkipReason)
    const target = deploymentRelease!

    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const api = await newApiContext()
    try {
      const role = await createRole(api, `E2E Workloads Approver ${suffix}`, ['integrations.manage', 'workloads.approve'])
      const userName = `e2e-wl-approver-${suffix}`
      const password = `E2E-wl-${suffix}!`
      await createUser(api, userName, `E2E Workloads Approver ${suffix}`, password, [role.id])

      await loginThroughUi(page, userName, password)
      await openInstallWizard(page, target)

      await expect(page.getByText('Consent')).toBeVisible()
      await expect(page.getByTestId('consent-deployment-panel')).toBeVisible()
      await expect(page.getByTestId('approve-required-notice')).toHaveCount(0)
      await advanceStep(page, page.getByTestId('consent-ack').getByRole('checkbox'))

      await expect(page.getByText('Provider')).toBeVisible()
      await advanceStep(page)

      await expect(page.getByText('Prerequisites')).toBeVisible()
      await advanceStep(page)

      await expect(page.getByText('Parameters')).toBeVisible()
      await advanceStep(page)

      await expect(page.getByText('Deploy', { exact: true })).toBeVisible()
      await page.getByTestId('workload-deploy-button').click()

      await expect(page.getByTestId('workload-deploy-status')).toBeVisible({ timeout: 30_000 })
      await expect(page.locator('[data-testid^="workload-state-chip-"]').first()).toBeVisible({ timeout: 30_000 })
    } finally {
      await api.dispose()
      await signOut(page).catch(() => {})
    }
  })
})

async function openInstallWizard(page: Page, target: DeploymentReleaseTarget): Promise<void> {
  await page.goto(`/app/admin/plugin-repositories/${target.repositoryId}`)
  const releaseRow = page.getByRole('row').filter({ hasText: target.version })
  await releaseRow.getByRole('button', { name: /^install$/i }).click()
  await expect(page.getByTestId('consent-ack')).toBeVisible()
}

async function advanceStep(page: Page, action?: ReturnType<Page['locator']>): Promise<void> {
  if (action) {
    await action.check()
  }
  const next = page.getByTestId('wizard-next')
  await expect(next).toBeEnabled({ timeout: 15_000 })
  await next.click()
}
