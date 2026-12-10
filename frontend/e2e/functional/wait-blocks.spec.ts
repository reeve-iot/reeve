import { expect, test } from '@playwright/test'
import { linearWorkflowDefinition } from '../support/workflow-build'
import { createdWorkflow, json, newApiContext } from '../support/api'
import { loginAsAdmin } from '../support/functional-fixtures'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

const SKIP_REASON = 'E2E_ADMIN_PASSWORD not set'

interface WorkflowResponse {
  id: string
  name: string
}

interface PagedExecutions {
  items: Array<{
    id: string
    workflowId: string
    status: string
    startedAtUtc: string
    completedAtUtc?: string | null
  }>
  totalCount: number
}

interface StateStoreExecution {
  executionId: string
  workflowId: string
  status: string
}

async function seedWaitWorkflow(
  api: Awaited<ReturnType<typeof newApiContext>>,
  name: string,
  node: { id: string; blockTypeId: string; configuration: Record<string, unknown> },
): Promise<WorkflowResponse> {
  const definitionJson = linearWorkflowDefinition([
    { ...node, position: { x: 100, y: 100 } },
  ])
  return createdWorkflow(
    await api.post('/api/workflows', {
      data: { name, description: 'wait-blocks spec', definitionJson },
    }),
    `create workflow ${name}`,
  )
}

async function fetchExecutions(
  api: Awaited<ReturnType<typeof newApiContext>>,
  workflowId: string,
) {
  return json<PagedExecutions>(
    await api.get(`/api/workflows/${workflowId}/executions`),
    `list executions of ${workflowId}`,
  )
}

async function fetchStateStoreRows(
  api: Awaited<ReturnType<typeof newApiContext>>,
  workflowId: string,
) {
  return json<StateStoreExecution[]>(
    await api.get(`/api/workflows/executions?workflowId=${workflowId}`),
    `list state-store rows for ${workflowId}`,
  )
}

async function expectStateStatusWithin(
  api: Awaited<ReturnType<typeof newApiContext>>,
  workflowId: string,
  expected: string,
  timeoutMs: number,
) {
  const deadline = Date.now() + timeoutMs
  let latest = ''
  while (Date.now() < deadline) {
    const rows = await fetchStateStoreRows(api, workflowId)
    latest = rows[0]?.status ?? '(none)'
    if (latest === expected) return
    await new Promise((res) => setTimeout(res, 250))
  }
  throw new Error(`state-store status of latest execution of ${workflowId} did not reach "${expected}" within ${timeoutMs}ms (last seen: "${latest}")`)
}

async function expectStateStatusStaysAt(
  api: Awaited<ReturnType<typeof newApiContext>>,
  workflowId: string,
  expected: string,
  durationMs: number,
) {
  const start = Date.now()
  while (Date.now() - start < durationMs) {
    const rows = await fetchStateStoreRows(api, workflowId)
    const status = rows[0]?.status ?? '(none)'
    if (status !== expected) {
      throw new Error(
        `state-store status of latest execution of ${workflowId} drifted from "${expected}" to "${status}" after ${Date.now() - start}ms`,
      )
    }
    await new Promise((res) => setTimeout(res, 250))
  }
}

test.describe('Wait blocks (strict suspend / resume / cancel)', () => {
  skipWithoutAdminPassword(SKIP_REASON)

  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)
    } finally {
      await api.dispose()
    }
  })

  test('WaitForDuration: execute → strictly Running, then Succeeded after the timer elapses', async ({ request }) => {
    test.setTimeout(60_000)
    const api = await newApiContext(request)
    try {
      const wf = await seedWaitWorkflow(api, 'Wait Duration 10s', {
        id: 'wait1',
        blockTypeId: 'WaitForDuration',
        configuration: { DurationMs: 10_000 },
      })

      const execPromise = api.post(`/api/workflows/${wf.id}/execute`, { data: {} }).catch((err) => {
        console.log('execute promise rejected:', err)
      })

      await expectStateStatusWithin(api, wf.id, 'Sleeping', 5_000)

      await expectStateStatusStaysAt(api, wf.id, 'Sleeping', 6_000)

      const completionDeadline = Date.now() + 20_000
      let lastSeen: { state: string; log: string } = { state: '(none)', log: '(none)' }
      while (Date.now() < completionDeadline) {
        const rows = await fetchStateStoreRows(api, wf.id)
        const log = await fetchExecutions(api, wf.id)
        lastSeen = {
          state: rows[0]?.status ?? '(none)',
          log: log.items[0]?.status ?? '(none)',
        }
        if (lastSeen.state === 'Completed' || lastSeen.log === 'Succeeded') break
        await new Promise((res) => setTimeout(res, 250))
      }
      expect(
        lastSeen.state === 'Completed' || lastSeen.log === 'Succeeded',
        `WaitForDuration never completed (state=${lastSeen.state}, log=${lastSeen.log})`,
      ).toBeTruthy()

      await execPromise
    } finally {
      await api.dispose()
    }
  })

  test('WaitTemplate (false expression): suspended, stays suspended, then cancellable', async ({ request }) => {
    test.setTimeout(60_000)
    const api = await newApiContext(request)
    try {
      const wf = await seedWaitWorkflow(api, 'Wait Template Forever', {
        id: 'wait1',
        blockTypeId: 'WaitTemplate',
        configuration: { Expression: 'expr:1 == 2', TimeoutSeconds: 600 },
      })

      const execPromise = api.post(`/api/workflows/${wf.id}/execute`, { data: {} }).catch((err) => {
        console.log('execute promise rejected:', err)
      })

      await expectStateStatusWithin(api, wf.id, 'Suspended', 5_000)
      await expectStateStatusStaysAt(api, wf.id, 'Suspended', 5_000)

      const stateRows = await fetchStateStoreRows(api, wf.id)
      const stateExec = stateRows[0]
      expect(stateExec, 'a suspended state-store row must exist before cancel').toBeDefined()
      const cancelResp = await api.post(`/api/workflows/executions/${stateExec.executionId}/cancel`)
      expect(cancelResp.ok(), `cancel HTTP: ${cancelResp.status()}`).toBeTruthy()

      await expectStateStatusWithin(api, wf.id, 'Cancelled', 10_000)
      await execPromise
    } finally {
      await api.dispose()
    }
  })

  test('WaitTemplate (immediately-true expression): reaches Succeeded promptly', async ({ request }) => {
    test.setTimeout(30_000)
    const api = await newApiContext(request)
    try {
      const wf = await seedWaitWorkflow(api, 'Wait Template Truthy', {
        id: 'wait1',
        blockTypeId: 'WaitTemplate',
        configuration: { Expression: 'expr:1 == 1', TimeoutSeconds: 30 },
      })

      const execResp = await api.post(`/api/workflows/${wf.id}/execute`, { data: {} })
      expect(execResp.status(), 'execute should accept').toBeLessThan(300)

      const deadline = Date.now() + 15_000
      let observed: { stateLatest: string; logLatest: string } = { stateLatest: '(none)', logLatest: '(none)' }
      while (Date.now() < deadline) {
        const rows = await fetchStateStoreRows(api, wf.id)
        const log = await fetchExecutions(api, wf.id)
        observed = {
          stateLatest: rows[0]?.status ?? '(none)',
          logLatest: log.items[0]?.status ?? '(none)',
        }
        if (observed.stateLatest === 'Completed' || observed.logLatest === 'Succeeded') return
        await new Promise((res) => setTimeout(res, 250))
      }
      throw new Error(
        `WaitTemplate truthy never completed: state=${observed.stateLatest}, log=${observed.logLatest}`,
      )
    } finally {
      await api.dispose()
    }
  })

  test('Editor palette: Flow Control group exposes wait blocks', async ({ page, request }) => {
    test.setTimeout(60_000)
    const api = await newApiContext(request)
    try {
      await loginAsAdmin(page)
      await page.goto('/app/workflows')
      await page.getByTestId('create-workflow-button').click()
      await page.getByLabel('Workflow name').fill('Palette Probe')
      await page.getByRole('button', { name: 'Create workflow', exact: true }).click()

      await page.getByTestId('palette-category-Control Flow').click()

      await expect(page.getByTestId('workflow-block-WaitForDuration')).toBeVisible()
      await expect(page.getByTestId('workflow-block-WaitForTrigger')).toBeVisible()
      await expect(page.getByTestId('workflow-block-WaitTemplate')).toBeVisible()
    } finally {
      await api.dispose()
    }
  })
})
