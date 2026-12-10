import { randomUUID } from 'node:crypto'
import { expect, test, type APIRequestContext, type Page } from '@playwright/test'
import { ADMIN_PASSWORD, RUN_ID } from './support/env'
import { createRole, createUser, newApiContext, resetDatabase } from './support/api'
import { loginThroughUi, signOut } from './support/ui'
import { skipWithoutAdminPassword } from './support/prerequisites'

const SETTINGS_PATH = '/app/admin/integrations/workload-orchestrator'

interface Day2LivePrereqs {
  blockingInstance: { id: string; provider: string } | null
  retainedVolume: { id: string } | null
  parkedUpdate: { pluginInstanceId: string; pendingApprovalVersion: string } | null
  settingsApiReachable: boolean
}

interface WorkloadInstanceSummary {
  id: string
  state: string
  provider?: string | null
}

interface PluginInstanceSummary {
  id: string
}

async function probeLivePrereqs(api: APIRequestContext): Promise<Day2LivePrereqs> {
  const prereqs: Day2LivePrereqs = {
    blockingInstance: null,
    retainedVolume: null,
    parkedUpdate: null,
    settingsApiReachable: false,
  }

  const settingsResponse = await api.get('/api/integrations/workload-orchestrator')
  prereqs.settingsApiReachable = settingsResponse.ok()

  const instancesResponse = await api.get('/api/workloads')
  if (instancesResponse.ok()) {
    const body = (await instancesResponse.json()) as { instances?: WorkloadInstanceSummary[] }
    const blocking = (body.instances ?? []).find(
      (i) => i.state !== 'Terminating' && typeof i.provider === 'string' && i.provider.length > 0,
    )
    if (blocking) {
      prereqs.blockingInstance = { id: blocking.id, provider: blocking.provider as string }
    }
  }

  const retainedResponse = await api.get('/api/workloads/retained-volumes')
  if (retainedResponse.ok()) {
    const body = (await retainedResponse.json()) as { items?: Array<{ id: string }> }
    const first = (body.items ?? [])[0]
    if (first) {
      prereqs.retainedVolume = { id: first.id }
    }
  }

  const pluginsResponse = await api.get('/api/plugins/instances')
  if (pluginsResponse.ok()) {
    const instances = (await pluginsResponse.json()) as PluginInstanceSummary[]
    for (const instance of instances) {
      const parkedResponse = await api.get(
        `/api/workloads/updates/parked?pluginInstanceId=${encodeURIComponent(instance.id)}`,
      )
      if (parkedResponse.status() !== 200) continue
      const snapshot = (await parkedResponse.json().catch(() => null)) as
        | { pendingApprovalVersion?: string }
        | null
      if (snapshot && typeof snapshot.pendingApprovalVersion === 'string') {
        prereqs.parkedUpdate = {
          pluginInstanceId: instance.id,
          pendingApprovalVersion: snapshot.pendingApprovalVersion,
        }
        break
      }
    }
  }

  return prereqs
}

test.describe.serial('Workloads day-2 UI', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run workloads day-2 e2e tests.')

  let prereqs: Day2LivePrereqs = {
    blockingInstance: null,
    retainedVolume: null,
    parkedUpdate: null,
    settingsApiReachable: false,
  }

  test.beforeAll(async () => {
    if (!ADMIN_PASSWORD) return
    const api = await newApiContext()
    try {
      await resetDatabase(api, { scope: 'all' })
      prereqs = await probeLivePrereqs(api)
    } finally {
      await api.dispose()
    }
  })

  test('provider-switch: the orchestrator settings page renders with the provider selector', async ({ page }, testInfo) => {
    testInfo.skip(
      !prereqs.settingsApiReachable,
      'GET /api/integrations/workload-orchestrator is not reachable — bring up the live backend to run the ' +
        'settings-page render assert (needs only a running backend, no deployment plugin).',
    )

    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const api = await newApiContext()
    try {
      const role = await createRole(api, `E2E WL Settings Viewer ${suffix}`, ['integrations.manage'])
      const userName = `e2e-wl-settings-${suffix}`
      const password = `E2E-wl-${suffix}!`
      await createUser(api, userName, `E2E WL Settings Viewer ${suffix}`, password, [role.id])

      await loginThroughUi(page, userName, password)
      await page.goto(SETTINGS_PATH)

      await expect(page.getByRole('heading', { name: 'Workload orchestrator' })).toBeVisible()
      await expect(page.getByTestId('effective-provider')).toBeVisible()
      await expect(page.getByRole('combobox', { name: 'Provider', exact: true })).toBeVisible()
      const saveSelection = page.getByRole('button', { name: 'Save provider selection' })
      await expect(saveSelection).toBeVisible()
      await expect(saveSelection).toBeDisabled()
    } finally {
      await api.dispose()
      await signOut(page).catch(() => {})
    }
  })

  test('provider-switch: switching the provider is blocked while a live workload instance exists', async ({ page }, testInfo) => {
    testInfo.skip(
      prereqs.blockingInstance === null,
      'No non-Terminating workload instance exists to block a provider switch. ' +
        'The block only fires when a live instance sits on the current provider — with zero workload ' +
        'instances a provider switch just succeeds (200). Prerequisite: an installed deployment-bearing ' +
        'plugin with a materialized WorkloadInstance on the effective provider. Runs automatically once ' +
        'one exists.',
    )

    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const api = await newApiContext()
    try {
      const role = await createRole(api, `E2E WL Approver ${suffix}`, ['integrations.manage', 'workloads.approve'])
      const userName = `e2e-wl-approver-${suffix}`
      const password = `E2E-wl-${suffix}!`
      await createUser(api, userName, `E2E WL Approver ${suffix}`, password, [role.id])

      await loginThroughUi(page, userName, password)
      await page.goto(SETTINGS_PATH)
      await expect(page.getByTestId('effective-provider')).toBeVisible()

      await switchToADifferentProvider(page, prereqs.blockingInstance!.provider)
      await page.getByRole('button', { name: 'Save provider selection' }).click()

      const blocked = page.getByTestId('provider-switch-blocked')
      await expect(blocked).toBeVisible()
      await expect(blocked).toContainText(prereqs.blockingInstance!.id)
    } finally {
      await api.dispose()
      await signOut(page).catch(() => {})
    }
  })

  test('retained-restore: the retained-data panel renders on the settings page', async ({ page }, testInfo) => {
    testInfo.skip(
      !prereqs.settingsApiReachable,
      'GET /api/integrations/workload-orchestrator is not reachable — bring up the live backend to run the ' +
        'retained-data panel render assert (needs only a running backend, no deployment plugin).',
    )
    testInfo.skip(
      prereqs.retainedVolume !== null,
      'A retained volume exists — the deep retained-restore test (2b) covers this case; the empty-state ' +
        'render assert only applies when there are no retained volumes.',
    )

    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const api = await newApiContext()
    try {
      const role = await createRole(api, `E2E WL Retained Viewer ${suffix}`, ['integrations.manage'])
      const userName = `e2e-wl-retained-${suffix}`
      const password = `E2E-wl-${suffix}!`
      await createUser(api, userName, `E2E WL Retained Viewer ${suffix}`, password, [role.id])

      await loginThroughUi(page, userName, password)
      await page.goto(SETTINGS_PATH)

      await expect(page.getByRole('heading', { name: 'Detached volumes awaiting a decision' })).toBeVisible()
      await expect(page.getByTestId('retained-empty')).toBeVisible()
    } finally {
      await api.dispose()
      await signOut(page).catch(() => {})
    }
  })

  test('retained-restore: a live retained volume renders and can be reattached', async ({ page }, testInfo) => {
    testInfo.skip(
      prereqs.retainedVolume === null,
      'No retained volume exists. A retained-volume row appears only after a ' +
        'deployment-bearing plugin’s workload is uninstalled/relocated with a critical volume ' +
        '(GET /api/workloads/retained-volumes empty today). Prerequisite: uninstall a deployment plugin so ' +
        'a RetainedVolume row exists. Runs automatically once one does.',
    )

    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const api = await newApiContext()
    try {
      const role = await createRole(api, `E2E WL Retained Approver ${suffix}`, ['integrations.manage', 'workloads.approve'])
      const userName = `e2e-wl-retained-approver-${suffix}`
      const password = `E2E-wl-${suffix}!`
      await createUser(api, userName, `E2E WL Retained Approver ${suffix}`, password, [role.id])

      await loginThroughUi(page, userName, password)
      await page.goto(SETTINGS_PATH)

      const row = page.getByTestId(`retained-row-${prereqs.retainedVolume!.id}`)
      await expect(row).toBeVisible()
      await expect(row.getByRole('button', { name: /^purge$/i })).toBeEnabled()

      await row.getByRole('button', { name: /^reattach$/i }).click()
      await expect(page.getByTestId(`retained-row-${prereqs.retainedVolume!.id}`)).toHaveCount(0)
    } finally {
      await api.dispose()
      await signOut(page).catch(() => {})
    }
  })

  test('parked update: the deployment tab surfaces the parked banner and opens the review dialog', async ({ page }, testInfo) => {
    testInfo.skip(
      prereqs.parkedUpdate === null,
      'No plugin instance has a parked update. A parked update exists only when a ' +
        'deployment-bearing plugin’s auto-update escalated privilege and was held for approval ' +
        '(GET /api/workloads/updates/parked returns 204 today). Prerequisite: an installed deployment ' +
        'plugin whose auto-update parked awaiting approval. Runs automatically once one exists.',
    )

    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const api = await newApiContext()
    try {
      const role = await createRole(api, `E2E WL Update Approver ${suffix}`, ['integrations.manage', 'workloads.approve'])
      const userName = `e2e-wl-update-${suffix}`
      const password = `E2E-wl-${suffix}!`
      await createUser(api, userName, `E2E WL Update Approver ${suffix}`, password, [role.id])

      await loginThroughUi(page, userName, password)
      await page.goto(`/app/admin/plugins/${prereqs.parkedUpdate!.pluginInstanceId}/deployment`)

      const banner = page.getByTestId('workload-update-parked-banner')
      await expect(banner).toBeVisible()
      await expect(banner).toContainText(prereqs.parkedUpdate!.pendingApprovalVersion)

      await banner.getByRole('button', { name: /review.*approve/i }).click()

      const dialog = page.getByTestId('update-flow-dialog')
      await expect(dialog).toBeVisible()
      await expect(dialog).toContainText(
        new RegExp(`update deployment to ${escapeRegExp(prereqs.parkedUpdate!.pendingApprovalVersion)}`, 'i'),
      )
      await expect(page.getByTestId('update-parked-reasons')).toBeVisible()
    } finally {
      await api.dispose()
      await signOut(page).catch(() => {})
    }
  })
})

async function switchToADifferentProvider(page: Page, currentProvider: string): Promise<void> {
  const currentLabel = PROVIDER_LABELS[currentProvider] ?? currentProvider
  await page.getByRole('combobox', { name: 'Provider', exact: true }).click()
  const options = page.getByRole('option')
  const count = await options.count()
  for (let i = 0; i < count; i += 1) {
    const option = options.nth(i)
    const text = (await option.textContent())?.trim() ?? ''
    const isCurrent = currentLabel !== '' && text.startsWith(currentLabel)
    const isAuto = /auto-detect/i.test(text)
    const isDisabled = (await option.getAttribute('aria-disabled')) === 'true'
    if (!isCurrent && !isAuto && !isDisabled) {
      await option.click()
      return
    }
  }
  throw new Error(
    `No selectable provider other than "${currentLabel}" is available to trigger a switch — the backend ` +
      'must expose at least one alternative compiled-in provider for this assert.',
  )
}

const PROVIDER_LABELS: Record<string, string> = {
  kubernetes: 'Kubernetes',
  docker: 'Docker',
  manual: 'Manual (external gateway)',
}

function escapeRegExp(value: string): string {
  return value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
}
