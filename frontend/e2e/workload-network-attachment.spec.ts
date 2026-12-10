import { randomUUID } from 'node:crypto'
import { expect, test, type APIRequestContext, type Locator, type Page } from '@playwright/test'
import type {
  WorkloadNetworkAttachmentListResponse,
  WorkloadPreflightCheck,
  WorkloadPreflightPreviewResponse,
} from '../src/contracts/generated/workloads'
import { networkAttachmentWire } from '../src/test/workloadWire'
import { ADMIN_PASSWORD, RUN_ID } from './support/env'
import { createRole, createUser, newApiContext, resetDatabase } from './support/api'
import { loginThroughUi, signOut } from './support/ui'
import {
  pinWorkloadProvider,
  seedDeploymentBearingRelease,
  type DeploymentManifestSeed,
} from './support/functional-fixtures'
import { skipWithoutAdminPassword } from './support/prerequisites'

function digest(fill: string): string {
  return `sha256:${fill.repeat(64).slice(0, 64)}`
}

const WORKLOAD_ID = 'lan-adapter'

const HOST_NETWORK_ZERO_PARAMETERS: DeploymentManifestSeed = {
  schemaVersion: 1,
  workloads: [
    {
      id: WORKLOAD_ID,
      displayName: 'LAN adapter',
      image: {
        ref: 'ghcr.io/reeve-iot/e2e-network-attachment',
        digest: digest('1'),
      },
      kind: 'single-node',
      network: {
        hostNetwork: true,
        ports: [{ name: 'adapter', port: 8099, protocol: 'tcp' }],
      },
      volumes: [
        {
          id: 'state',
          mountPath: '/data',
          size: '64Mi',
          criticality: 'recoverable',
          accessMode: 'rwo',
        },
      ],
      health: { mode: 'container' },
      extensions: { reeve: { protocol: { version: '1', minSupported: '1' } } },
    },
  ],
}

const HOST_NETWORK_CONSENT_SUBJECT: DeploymentManifestSeed = {
  schemaVersion: 1,
  workloads: [
    {
      id: WORKLOAD_ID,
      displayName: 'LAN adapter (consent)',
      image: {
        ref: 'ghcr.io/reeve-iot/e2e-network-attachment',
        digest: digest('3'),
      },
      kind: 'single-node',
      network: { hostNetwork: true },
      health: { mode: 'container' },
      extensions: { reeve: { protocol: { version: '1', minSupported: '1' } } },
    },
  ],
}

type PreflightCheckStub = Omit<WorkloadPreflightCheck, 'fixSnippet' | 'severity'> & {
  severity: 'error' | 'warning' | 'info'
}

function preflight(stubs: PreflightCheckStub[]): WorkloadPreflightPreviewResponse {
  const checks = stubs.map((c): WorkloadPreflightCheck => ({ ...c, fixSnippet: null }))
  const hasBlockingError = checks.some((c) => !c.passed && c.severity === 'error')
  const allPassed = checks.every((c) => c.passed)
  return {
    ok: true,
    error: null,
    provider: 'manual',
    workloads: [{ workloadId: WORKLOAD_ID, checks, allPassed, hasBlockingError }],
    allPassed,
    hasBlockingError,
  }
}

const GATEWAY_OK: PreflightCheckStub = {
  id: 'external-gateway-url',
  severity: 'info',
  passed: true,
  message: 'External gateway URL is valid and externally addressable.',
}

const ATTACHMENT_EXISTS_OK: PreflightCheckStub = {
  id: 'network-attachment-exists',
  severity: 'info',
  passed: true,
  message: 'iot-macvlan is present.',
}

const PREFLIGHT_ATTACHMENT_PRESENT = preflight([GATEWAY_OK, ATTACHMENT_EXISTS_OK])

const PREFLIGHT_ATTACHMENT_MISSING = preflight([
  GATEWAY_OK,
  {
    id: 'network-attachment-exists',
    severity: 'error',
    passed: false,
    message: 'iot-macvlan does not exist on this provider.',
  },
])

test.describe.serial('workload network attachment — the install wizard in a browser', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run the network-attachment wizard e2e tests.')

  test.afterAll(async () => {
    if (!ADMIN_PASSWORD) return
    const api = await newApiContext()
    try {
      await resetDatabase(api, { scope: 'all' })
    } finally {
      await api.dispose()
    }
  })

  test('a hostNetwork manifest with zero declared parameters renders the mode control and the picker', async ({ page }, testInfo) => {
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const api = await newApiContext()
    try {
      await resetDatabase(api, { scope: 'all' })
      await pinWorkloadProvider(api, 'kubernetes')
      const release = await seedDeploymentBearingRelease(api, {
        slug: `reeve-e2e/netattach-parameters-${suffix}`,
        displayName: 'E2E network attachment — parameters',
        pluginTypeId: `e2e-netattach-parameters-${suffix}`,
        deployment: HOST_NETWORK_ZERO_PARAMETERS,
      })
      const operator = await createApprover(api, suffix)
      await loginThroughUi(page, operator.userName, operator.password)

      await openInstallWizard(page, release.repositoryId, release.version)
      await advanceStep(page, page.getByTestId('consent-ack').getByRole('checkbox'))
      await expect(page.getByTestId('provider-card-kubernetes')).toBeVisible()
      await advanceStep(page)

      await expect(page.getByTestId('workload-parameters-form')).toBeVisible()
      await expect(page.getByTestId('workload-parameters-none')).toHaveCount(0)

      await expect(page.getByTestId('param-field-network.mode')).toBeVisible()
      for (const mode of ['cluster', 'hostNetwork', 'operatorNetwork']) {
        await expect(page.getByTestId(`param-field-network.mode-option-${mode}`)).toBeVisible()
      }
      await expect(
        page.getByTestId('param-field-network.mode-option-hostNetwork').getByRole('radio'),
      ).toBeChecked()

      for (const reserved of [
        'resources.requests.cpu',
        'resources.requests.memory',
        'resources.limits.cpu',
        'resources.limits.memory',
        'port.adapter.hostPort',
        'existingClaim.state',
        'volumeSize.state',
      ]) {
        await expect(page.getByTestId(`param-field-${reserved}`)).toHaveCount(0)
      }

      await expect(page.getByTestId('network-attachment-network.attachments')).toHaveCount(0)

      await page.getByTestId('param-field-network.mode-option-operatorNetwork').click()
      await expect(page.getByTestId('network-attachment-network.attachments')).toBeVisible()

      await expect(page.getByTestId('network-attachment-unavailable-network.attachments')).toContainText(
        /could not reach the provider/i,
      )
      await expect(
        page.getByTestId('network-attachment-unavailable-reason-network.attachments'),
      ).toHaveText('provider-unavailable')
      await expect(
        page.getByTestId('param-field-network.attachments').locator('input').first(),
      ).toBeDisabled()
      await expect(page.getByTestId('network-attachment-network.attachments').getByRole('textbox')).toHaveCount(0)
      await expect(page.getByTestId('network-attachment-manual-note-network.attachments')).toHaveCount(0)

      await page.route(/\/api\/workloads\/network-attachments(\?|$)/, async (route) => {
        await route.fulfill({
          json: {
            provider: 'kubernetes',
            items: [
              networkAttachmentWire('iot-macvlan'),
              networkAttachmentWire('lab-macvlan'),
              networkAttachmentWire('reeve-workloads'),
            ],
            unavailableReason: null,
          } satisfies WorkloadNetworkAttachmentListResponse,
        })
      })
      await page.reload()
      await openInstallWizard(page, release.repositoryId, release.version)
      await advanceStep(page, page.getByTestId('consent-ack').getByRole('checkbox'))
      await advanceStep(page)
      await page.getByTestId('param-field-network.mode-option-operatorNetwork').click()
      await expect(page.getByTestId('network-attachment-network.attachments')).toBeVisible()

      await pickAttachment(page, 'iot-macvlan')
      await expect(page.getByTestId('network-attachment-chip-iot-macvlan')).toContainText('1. iot-macvlan')
      await expect(page.getByTestId('network-attachment-unavailable-network.attachments')).toHaveCount(0)

      await pickAttachment(page, 'lab-macvlan')
      await expect(page.getByTestId('network-attachment-chip-lab-macvlan')).toContainText('2. lab-macvlan')

      await page.getByTestId('param-field-network.attachments').getByRole('combobox').click()
      await expect(page.getByTestId('network-attachment-option-reeve-workloads')).toBeEnabled()
      await page.keyboard.press('Escape')

      await page.getByRole('button', { name: 'Move lab-macvlan earlier' }).click()
      await expect(page.getByTestId('network-attachment-chip-lab-macvlan')).toContainText('1. lab-macvlan')
      await expect(page.getByTestId('network-attachment-chip-iot-macvlan')).toContainText('2. iot-macvlan')
    } finally {
      await api.dispose()
      await signOut(page).catch(() => {})
    }
  })

  test('the prerequisites step judges an attachment by name and shows no route content', async ({ page }, testInfo) => {
    test.setTimeout(120_000)
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const api = await newApiContext()
    try {
      await resetDatabase(api, { scope: 'all' })
      await pinWorkloadProvider(api, 'manual')
      const release = await seedDeploymentBearingRelease(api, {
        slug: `reeve-e2e/netattach-prereq-${suffix}`,
        displayName: 'E2E network attachment — prerequisites',
        pluginTypeId: `e2e-netattach-prereq-${suffix}`,
        deployment: HOST_NETWORK_CONSENT_SUBJECT,
      })
      const operator = await createApprover(api, suffix)
      await loginThroughUi(page, operator.userName, operator.password)

      let preflightBody: WorkloadPreflightPreviewResponse = PREFLIGHT_ATTACHMENT_PRESENT
      await page.route(/\/api\/workloads\/install-preview\/preflight(\?|$)/, async (route) => {
        await route.fulfill({ json: preflightBody })
      })

      await openInstallWizard(page, release.repositoryId, release.version)
      await advanceStep(page, page.getByTestId('consent-ack').getByRole('checkbox'))
      await advanceStep(page)

      await page.getByTestId('param-field-network.mode-option-operatorNetwork').click()
      await page
        .getByTestId('network-attachment-network.attachments')
        .getByRole('textbox')
        .fill('iot-macvlan')
      await advanceStep(page)

      await expect(page.getByTestId('preflight-check-network-attachment-exists')).toBeVisible()
      await expect(page.getByTestId('wizard-next')).toBeEnabled()
      await expect(page.getByTestId('wizard-blocking-reason')).toHaveCount(0)
      await expect(page.locator('[data-testid^="route-probe"]')).toHaveCount(0)

      preflightBody = PREFLIGHT_ATTACHMENT_MISSING
      await page.getByRole('button', { name: /re-run preflight/i }).first().click()
      await expect(page.getByTestId('preflight-check-network-attachment-exists')).toContainText(
        /iot-macvlan does not exist on this provider/,
      )
      await expect(page.getByTestId('wizard-blocking-reason')).toContainText(/Resolve the blocking prerequisites/)
      await expect(page.getByTestId('wizard-next')).toBeDisabled()
    } finally {
      await api.dispose()
      await signOut(page).catch(() => {})
    }
  })

  test('consent is shown against the mode and names actually chosen', async ({ page }, testInfo) => {
    test.setTimeout(120_000)
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const api = await newApiContext()
    try {
      await resetDatabase(api, { scope: 'all' })
      await pinWorkloadProvider(api, 'manual')
      const release = await seedDeploymentBearingRelease(api, {
        slug: `reeve-e2e/netattach-consent-${suffix}`,
        displayName: 'E2E network attachment — consent',
        pluginTypeId: `e2e-netattach-consent-${suffix}`,
        deployment: HOST_NETWORK_CONSENT_SUBJECT,
      })
      const operator = await createApprover(api, suffix)
      await loginThroughUi(page, operator.userName, operator.password)

      await openInstallWizard(page, release.repositoryId, release.version)

      await expect(page.getByTestId('consent-deployment-panel')).toBeVisible()
      await expect(page.getByTestId('consent-declared-note')).toContainText(
        /what the plugin declares before you configure anything/i,
      )
      await expect(page.getByTestId('privilege-hostNetwork')).toBeVisible()
      await expect(page.getByTestId('privilege-networkMode.operatorNetwork')).toHaveCount(0)
      await advanceStep(page, page.getByTestId('consent-ack').getByRole('checkbox'))

      await advanceStep(page)
      await page.getByTestId('param-field-network.mode-option-operatorNetwork').click()
      await page
        .getByTestId('network-attachment-network.attachments')
        .getByRole('textbox')
        .fill('iot-macvlan,lab-macvlan')
      await advanceStep(page)

      await expect(page.getByTestId('preflight-parameters-note')).toBeVisible()
      await advanceStep(page)

      await expect(page.getByTestId('deploy-consent-recheck')).toBeVisible()
      await expect(page.getByTestId('deploy-consent-ack').getByRole('checkbox')).not.toBeChecked()
      await expect(page.getByTestId('workload-deploy-button')).toBeDisabled()
      await expect(page.getByTestId('deploy-consent-blocking-reason')).toContainText(
        /Acknowledge the final list above to deploy/i,
      )

      const modeItem = page.getByTestId('deploy-consent-recheck').getByTestId('privilege-networkMode.operatorNetwork')
      await expect(modeItem).toContainText(/iot-macvlan/)
      await expect(modeItem).toContainText(/lab-macvlan/)
      await expect(modeItem).toHaveAttribute('data-severity', 'danger')
      const unfiltered = page.getByTestId('deploy-consent-recheck').getByTestId('privilege-network.unfiltered')
      await expect(unfiltered).toContainText(/not seen by the platform/i)
      await expect(unfiltered).toContainText(/NetworkPolicy/)
      await expect(unfiltered).toHaveAttribute('data-severity', 'danger')
      const networkDisclosures = page.getByTestId('deploy-consent-recheck').locator('[data-testid^="privilege-network"]')
      await expect(networkDisclosures).toHaveCount(2)
      expect(
        (await networkDisclosures.evaluateAll((items) => items.map((item) => item.getAttribute('data-testid')))).sort(),
      ).toEqual(['privilege-network.unfiltered', 'privilege-networkMode.operatorNetwork'])

      await page.getByTestId('deploy-consent-ack').getByRole('checkbox').check()
      await expect(page.getByTestId('workload-deploy-button')).toBeEnabled()

      const installRequest = page.waitForRequest(
        (request) => /\/api\/plugins\/repositories\/.+\/install$/.test(request.url()) && request.method() === 'POST',
      )
      await page.getByTestId('workload-deploy-button').click()
      const installBody = (await installRequest).postDataJSON() as {
        workloadConsentAcknowledged?: unknown
        deploymentParameters?: Record<string, unknown>
      }
      expect(installBody.workloadConsentAcknowledged).toBe(true)
      expect(installBody.deploymentParameters?.['network.mode']).toBe('operatorNetwork')
      expect(installBody.deploymentParameters?.['network.attachments']).toBe('iot-macvlan,lab-macvlan')
    } finally {
      await api.dispose()
      await signOut(page).catch(() => {})
    }
  })
})

async function createApprover(
  api: APIRequestContext,
  suffix: string,
): Promise<{ userName: string; password: string }> {
  const role = await createRole(api, `E2E NetAttach Approver ${suffix}`, [
    'integrations.manage',
    'workloads.approve',
  ])
  const userName = `e2e-netattach-${suffix}`
  const password = `E2E-na-${suffix}!`
  await createUser(api, userName, `E2E NetAttach Approver ${suffix}`, password, [role.id])
  return { userName, password }
}

async function openInstallWizard(page: Page, repositoryId: string, version: string): Promise<void> {
  await page.goto(`/app/admin/plugin-repositories/${repositoryId}`)
  const releaseRow = page.getByRole('row').filter({ hasText: version }).first()
  await releaseRow.getByRole('button', { name: /^install$/i }).click()
  await expect(page.getByTestId('consent-ack')).toBeVisible()
}

async function advanceStep(page: Page, action?: Locator): Promise<void> {
  if (action) {
    await action.check()
  }
  const next = page.getByTestId('wizard-next')
  await expect(next).toBeEnabled({ timeout: 20_000 })
  await next.click()
}

async function pickAttachment(page: Page, name: string): Promise<void> {
  await page.getByTestId('param-field-network.attachments').getByRole('combobox').click()
  await page.getByTestId(`network-attachment-option-${name}`).click()
}
