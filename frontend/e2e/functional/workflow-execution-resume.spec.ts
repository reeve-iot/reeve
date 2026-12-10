import { expect, test } from '@playwright/test'
import { linearWorkflowDefinition } from '../support/workflow-build'
import type { APIRequestContext } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { createdWorkflow, json, newApiContext, portList } from '../support/api'
import { loginAsAdmin } from '../support/functional-fixtures'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

interface WorkflowExecutionStateSummary {
  executionId: string
  workflowId: string
  status: string
  startedAtUtc: string
}

async function seedSimpleWorkflow(api: APIRequestContext, suffix: string) {
  const definitionJson = linearWorkflowDefinition([
      {
        id: 'root',
        blockTypeId: 'CSharpScript',
        configuration: { Code: 'Output["result"] = "ok";', InputPorts: '[]', OutputPorts: portList({ result: 'String' }) },
        position: { x: 0, y: 0 },
      },
    ])
  return createdWorkflow(
    await api.post('/api/workflows', {
      data: {
        name: `Exec Observability ${suffix}`,
        description: 'executions spec',
        definitionJson,
      },
    }),
    'create simple workflow',
  )
}

async function seedLongSleepWorkflow(api: APIRequestContext, suffix: string) {
  const definitionJson = linearWorkflowDefinition([
      {
        id: 'root',
        blockTypeId: 'WaitForDuration',
        configuration: { DurationMs: 3_600_000 },
        position: { x: 0, y: 0 },
      },
    ])
  return createdWorkflow(
    await api.post('/api/workflows', {
      data: {
        name: `Exec Cancel ${suffix}`,
        description: 'cancel-via-ui',
        definitionJson,
      },
    }),
    'create sleep workflow',
  )
}

async function waitForExecutionRow(
  api: APIRequestContext,
  workflowId: string,
  timeoutMs = 15_000,
): Promise<WorkflowExecutionStateSummary> {
  const deadline = Date.now() + timeoutMs
  while (Date.now() < deadline) {
    const rows = await json<WorkflowExecutionStateSummary[]>(
      await api.get(`/api/workflows/executions?workflowId=${workflowId}`),
      'list executions',
    )
    if (rows.length > 0) return rows[0]
    await new Promise((res) => setTimeout(res, 250))
  }
  throw new Error(`no execution state row appeared for workflow ${workflowId} within ${timeoutMs}ms`)
}

test.describe('Admin · Workflow Executions', () => {
  skipWithoutAdminPassword('E2E_ADMIN_PASSWORD not set')

  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)
    } finally {
      await api.dispose()
    }
  })

  test('admin list page renders the row of an execution we just produced', async ({
    page,
    request: baseRequest,
  }, testInfo) => {
    test.setTimeout(60_000)
    const suffix = `${RUN_ID}-r${testInfo.retry}-list`
    const api = await newApiContext(baseRequest)
    try {
      const wf = await seedSimpleWorkflow(api, suffix)
      const execResp = await api.post(`/api/workflows/${wf.id}/execute`, { data: {} })
      expect(execResp.ok(), `execute HTTP: ${execResp.status()}`).toBeTruthy()
      const seeded = await waitForExecutionRow(api, wf.id)

      await loginAsAdmin(page)
      await page.goto('/app/admin/workflows/executions')
      await expect(page.getByRole('heading', { name: /workflow executions/i })).toBeVisible()

      const shortId = seeded.executionId.slice(0, 8)
      await expect(
        page.getByText(new RegExp(shortId, 'i')).first(),
        `execution id "${shortId}" must be visible in the list`,
      ).toBeVisible({ timeout: 10_000 })
    } finally {
      await api.dispose()
    }
  })

  test('admin detail page renders the seeded execution id + status', async ({
    page,
    request: baseRequest,
  }, testInfo) => {
    test.setTimeout(60_000)
    const suffix = `${RUN_ID}-r${testInfo.retry}-detail`
    const api = await newApiContext(baseRequest)
    try {
      const wf = await seedSimpleWorkflow(api, suffix)
      const execResp = await api.post(`/api/workflows/${wf.id}/execute`, { data: {} })
      expect(execResp.ok(), `execute HTTP: ${execResp.status()}`).toBeTruthy()
      const seeded = await waitForExecutionRow(api, wf.id)

      await loginAsAdmin(page)
      await page.goto(`/app/admin/workflows/executions/${seeded.executionId}`)
      await expect(page.getByText(/execution detail/i)).toBeVisible({ timeout: 10_000 })
      await expect(
        page.getByText(seeded.executionId),
        'full executionId must appear in the detail header',
      ).toBeVisible({ timeout: 10_000 })
    } finally {
      await api.dispose()
    }
  })

  test('cancel via admin UI transitions a long-running execution to Cancelled', async ({
    page,
    request: baseRequest,
  }, testInfo) => {
    test.setTimeout(60_000)
    const suffix = `${RUN_ID}-r${testInfo.retry}-cancel`
    const api = await newApiContext(baseRequest)
    try {
      const wf = await seedLongSleepWorkflow(api, suffix)
      void api.post(`/api/workflows/${wf.id}/execute`, { data: {} }).catch(() => {})

      const seeded = await waitForExecutionRow(api, wf.id)
      expect(['Pending', 'Running', 'Sleeping']).toContain(seeded.status)

      await loginAsAdmin(page)
      await page.goto(`/app/admin/workflows/executions/${seeded.executionId}`)
      await expect(page.getByText(seeded.executionId)).toBeVisible({ timeout: 10_000 })

      const cancelButton = page.getByRole('button', { name: /cancel execution/i })
      await expect(cancelButton).toBeVisible({ timeout: 10_000 })
      await expect(cancelButton).toBeEnabled()
      await cancelButton.click()

      const deadline = Date.now() + 15_000
      let finalStatus = ''
      while (Date.now() < deadline) {
        const rows = await json<WorkflowExecutionStateSummary[]>(
          await api.get(`/api/workflows/executions?workflowId=${wf.id}`),
          'list after cancel',
        )
        finalStatus = rows[0]?.status ?? '(none)'
        if (finalStatus === 'Cancelled') return
        await new Promise((res) => setTimeout(res, 250))
      }
      throw new Error(`execution did not reach Cancelled within 15s (last seen: "${finalStatus}")`)
    } finally {
      await api.dispose()
    }
  })
})
