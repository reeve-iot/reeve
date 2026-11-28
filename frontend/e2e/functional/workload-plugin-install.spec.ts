import { expect, test } from '@playwright/test'

import { json, newApiContext, saveWorkloadProviderEntry, saveWorkloadSelection, waitFor } from '../support/api'
import { resetDatabase } from '../support/seed'
import { purgeOrphanedSimulators } from '../support/virtual-devices'
import { chooseMuiOption, loginThroughUi, switchToAdvancedView } from '../support/ui'

const MIRROR_REFERENCE =
  process.env.E2E_PLUGIN_OCI_REFERENCE ?? 'host.docker.internal:5010/reeve-iot/reeve-plugin-virtual-devices'

const DOCKER_PROVIDER_ENTRY = {
  socketUri: 'unix:///var/run/docker.sock',
  networkName: process.env.E2E_COMPOSE_NETWORK ?? 'reeve-e2e_default',
  volumeNamePrefix: 'reeve-e2e-wl',
  registryCredentials: [],
}

const DOCKER_SELECTION = {
  provider: 'docker',
  mirrors: [
    {
      matchRegistry: 'ghcr.io',
      mirrorRegistry: process.env.E2E_MIRROR_REGISTRY ?? '127.0.0.1:5010',
      provider: 'docker',
    },
  ],
}

const DOCKER_GATEWAY_URL = process.env.E2E_WORKLOAD_GATEWAY_URL ?? 'ws://reeve-e2e-backend:8080'

test.describe('virtual-devices arrives as a deployed workload', () => {
  test('an operator installs the plugin from OCI and its simulator reaches Running', async ({ page }) => {
    test.setTimeout(240_000)

    const arrangeApi = await newApiContext()
    try {
      await resetDatabase(arrangeApi, { scope: 'all' })
      await purgeOrphanedSimulators(arrangeApi)
      await saveWorkloadProviderEntry(
        arrangeApi,
        'docker',
        { ...DOCKER_PROVIDER_ENTRY, gatewayUrl: DOCKER_GATEWAY_URL },
        'configure the Docker workload provider and its gateway URL',
      )
      await saveWorkloadSelection(arrangeApi, DOCKER_SELECTION, 'select the Docker workload provider')
    } finally {
      await arrangeApi.dispose()
    }

    await loginThroughUi(page)
    await switchToAdvancedView(page)

    await page.goto('/app/admin/plugin-repositories')
    await expect(page.getByRole('heading', { name: 'Plugin repositories' })).toBeVisible()

    await page.getByRole('button', { name: 'Add repository' }).click()
    const dialog = page.getByRole('dialog')
    await expect(dialog.getByRole('heading', { name: 'Add plugin repository' })).toBeVisible()

    await chooseMuiOption(page, dialog.getByLabel('Source'), /OCI registry/i)
    await dialog.getByLabel('plugin repository slug').fill(MIRROR_REFERENCE)
    await dialog.getByLabel('plugin repository display name').fill('Virtual Devices (local mirror)')
    await dialog.getByRole('button', { name: 'Add' }).click()

    const row = page.getByRole('row').filter({ hasText: 'reeve-plugin-virtual-devices' })
    await expect(row).toBeVisible({ timeout: 15_000 })

    const synced = page.waitForResponse(
      (r) => /\/api\/plugins\/repositories\/[\w-]+\/sync$/.test(r.url()) && r.request().method() === 'POST',
    )
    await row.getByRole('button', { name: /^sync / }).click()
    expect((await synced).ok(), 'sync the mirror repository').toBe(true)

    await page.goto('/app/admin/plugin-marketplace')
    const card = page.locator('[data-testid^="marketplace-card-"]').filter({ hasText: /virtual devices/i }).first()
    await expect(card).toBeVisible({ timeout: 30_000 })
    await card.getByRole('button', { name: /install/i }).click()

    const wizard = page.getByRole('dialog').filter({ hasText: 'Install plugin' })
    await expect(wizard).toBeVisible({ timeout: 15_000 })

    await expect(wizard.getByText(/Deploy and manage sidecar workloads/i)).toBeVisible()
    await expect(wizard.getByText(/high risk/i).first()).toBeVisible()
    await expect(wizard.getByText(/Send commands to its own sidecar workloads/i)).toBeVisible()

    await wizard.getByLabel(/Instance display name/i).fill('E2E Virtual Devices')
    await expect(wizard.getByLabel('enable plugin after install')).toBeChecked()

    await wizard.getByTestId('consent-ack').getByRole('checkbox').check()

    for (let step = 0; step < 4; step += 1) {
      const next = wizard.getByRole('button', { name: /^next$/i })
      await expect(next).toBeEnabled({ timeout: 60_000 })
      await next.click()
    }

    const finalAck = wizard.getByTestId('consent-ack').getByRole('checkbox')
    if (await finalAck.isVisible().catch(() => false)) {
      await finalAck.check()
    }

    await wizard.getByRole('button', { name: /^(deploy|install|finish)/i }).last().click()

    const anomalies = page.getByRole('dialog').filter({ hasText: 'Confirm plugin changes' })
    await expect(anomalies).toBeVisible({ timeout: 30_000 })
    await expect(anomalies.getByText(/unsigned plugin install/i)).toBeVisible()
    await anomalies.getByRole('checkbox').check()
    await anomalies.getByRole('button', { name: /confirm and install/i }).click()

    const deployButton = wizard.getByRole('button', { name: /^deploy$/i })
    if (await deployButton.isVisible().catch(() => false)) {
      await deployButton.click()
    }

    const api = await newApiContext()
    try {
      await waitFor('plugin type to be registered', async () => {
        const types = await json<Array<{ pluginTypeId: string }>>(
          await api.get('/api/plugins/types'),
          'get plugin types',
        )
        return types.some((type) => type.pluginTypeId === 'virtual-devices')
      })

      const simulator = await waitFor('simulator workload to reach Healthy', async () => {
        const response = await api.get('/api/workloads')
        if (!response.ok()) return null
        const body = (await response.json()) as {
          instances: Array<{ id: string; workloadId: string; state: string; stateMessage: string | null }>
        }
        const found = body.instances.find((instance) => instance.workloadId === 'simulator')
        return found?.state === 'Healthy' ? found : null
      },
      180_000)

      expect(simulator, 'the simulator workload').toBeTruthy()
    } finally {
      await api.dispose()
    }

    await page.goto('/app/admin/integrations/workload-orchestrator')
    await expect(page.getByRole('heading', { name: /Workload orchestrator/i })).toBeVisible()
    await expect(page.getByText(/Effective provider:/i)).toBeVisible({ timeout: 30_000 })
    await expect(page.getByLabel(/Network name/i).first()).toHaveValue(
      process.env.E2E_COMPOSE_NETWORK ?? 'reeve-e2e_default',
    )
  })
})
