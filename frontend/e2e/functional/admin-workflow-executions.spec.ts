import { expect, test } from '@playwright/test'
import { linearWorkflowDefinition } from '../support/workflow-build'
import { RUN_ID } from '../support/env'
import { createExecutableScriptWorkflow, createdWorkflow, json, newApiContext } from '../support/api'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

interface ExecutionSummary {
  executionId: string
  workflowId: string
  status: string
}

test.describe('Admin · Workflow Executions', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run admin workflow executions e2e tests.')

  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)
    } finally {
      await api.dispose()
    }
  })

  test('list page renders header + filter bar + empty-state when no executions exist', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-wfe-empty`

    try {
      const initial = await json<ExecutionSummary[]>(
        await api.get('/api/workflows/executions'),
        'fetch executions',
      )
      expect(initial, 'fresh DB has no executions in the distributed store').toHaveLength(0)

      await loginThroughUi(page)
      await page.goto('/app/admin/workflows/executions')

      await expect(page.getByRole('heading', { name: 'Workflow Executions' })).toBeVisible()

      await expect(page.getByLabel('Workflow ID')).toBeVisible()
      await expect(page.getByLabel('From date')).toBeVisible()
      await expect(page.getByLabel('To date')).toBeVisible()
      await expect(page.getByRole('button', { name: /Apply/ })).toBeVisible()
      await expect(page.getByRole('button', { name: /Clear/ })).toBeVisible()

      await expect(page.getByText('No executions found.')).toBeVisible()

      void suffix
    } finally {
      await api.dispose()
    }
  })

  test('status filter offers every status the engine writes and shows All statuses when none is picked', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-wfe-filter`

    try {
      await loginThroughUi(page)
      await page.goto('/app/admin/workflows/executions')

      const statusSelect = page.locator('[role="combobox"]').first()
      await expect(statusSelect).toContainText('All statuses')
      await statusSelect.click()

      const expectedOptions = ['Pending', 'Running', 'Sleeping', 'Suspended', 'Waiting', 'Completed', 'Failed', 'Cancelled']
      const options = page.getByRole('listbox').getByRole('option')
      await expect(options).toHaveCount(expectedOptions.length)
      await expect(options).toHaveText(expectedOptions)

      await page.getByRole('option', { name: 'Completed' }).click()
      await page.keyboard.press('Escape')
      await expect(page.getByRole('listbox')).toBeHidden()
      await expect(statusSelect).toContainText('Completed')

      await page.getByRole('button', { name: /Apply/ }).click()
      await expect(page.getByText('No executions found.')).toBeVisible()

      await page.getByRole('button', { name: /Clear/ }).click()
      await expect(statusSelect).toContainText('All statuses')

      void suffix
    } finally {
      await api.dispose()
    }
  })

  test('Workflow ID text filter narrows by id and clears cleanly', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-wfe-id-filter`

    try {
      const workflow = await createExecutableScriptWorkflow(
        api,
        `WFE filter target ${suffix}`,
      )

      await loginThroughUi(page)
      await page.goto('/app/admin/workflows/executions')

      const workflowIdField = page.getByLabel('Workflow ID')
      await workflowIdField.fill(workflow.id)
      await page.getByRole('button', { name: /Apply/ }).click()

      await expect(page.getByText('No executions found.')).toBeVisible()

      await page.getByRole('button', { name: /Clear/ }).click()
      await expect(workflowIdField).toHaveValue('')
    } finally {
      await api.dispose()
    }
  })

  test('Filter narrows the table to the matching execution rows', async ({ page, request }, testInfo) => {
    test.setTimeout(60_000)
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-wfe-narrows`

    interface SeededExec {
      workflowId: string
      executionId: string
    }
    const createSleeperWorkflow = async (name: string): Promise<SeededExec> => {
      const definitionJson = linearWorkflowDefinition([
          {
            id: 'root',
            blockTypeId: 'WaitForDuration',
            configuration: { DurationMs: 3_600_000 },
            position: { x: 0, y: 0 },
          },
        ])
      const wf = await createdWorkflow(
        await api.post('/api/workflows', {
          data: { name, description: 'admin executions filter target', definitionJson },
        }),
        `create ${name}`,
      )
      void api.post(`/api/workflows/${wf.id}/execute`, { data: {} }).catch(() => {})
      let row: { executionId: string } | undefined
      const deadline = Date.now() + 15_000
      while (Date.now() < deadline) {
        const rows = await json<Array<{ executionId: string; status: string }>>(
          await api.get(`/api/workflows/executions?workflowId=${wf.id}`),
          'list executions',
        )
        if (rows.length > 0) {
          row = rows[0]
          break
        }
        await new Promise((res) => setTimeout(res, 250))
      }
      expect(row, `state-store row for ${name} must appear`).toBeDefined()
      return { workflowId: wf.id, executionId: row!.executionId }
    }

    try {
      const execA = await createSleeperWorkflow(`Filter Target A ${suffix}`)
      const execB = await createSleeperWorkflow(`Filter Target B ${suffix}`)

      await loginThroughUi(page)
      await page.goto('/app/admin/workflows/executions')

      const shortA = execA.executionId.slice(0, 8)
      const shortB = execB.executionId.slice(0, 8)
      await expect(page.getByText(new RegExp(shortA, 'i')).first()).toBeVisible({ timeout: 10_000 })
      await expect(page.getByText(new RegExp(shortB, 'i')).first()).toBeVisible({ timeout: 10_000 })

      const workflowIdField = page.getByLabel('Workflow ID')
      await workflowIdField.fill(execA.workflowId)
      await page.getByRole('button', { name: /Apply/ }).click()
      await expect(page.getByText(new RegExp(shortA, 'i')).first()).toBeVisible()
      await expect(page.getByText(new RegExp(shortB, 'i'))).toHaveCount(0)

      await page.getByRole('button', { name: /Clear/ }).click()
      await expect(workflowIdField).toHaveValue('')
      await expect(page.getByText(new RegExp(shortA, 'i')).first()).toBeVisible({ timeout: 10_000 })
      await expect(page.getByText(new RegExp(shortB, 'i')).first()).toBeVisible({ timeout: 10_000 })

      const statusSelect = page.locator('[role="combobox"]').first()
      await statusSelect.click()
      await page.getByRole('option', { name: 'Completed' }).click()
      await page.keyboard.press('Escape')
      await expect(page.getByRole('listbox')).toBeHidden()
      await page.getByRole('button', { name: /Apply/ }).click()
      await expect(page.getByText(new RegExp(shortA, 'i'))).toHaveCount(0)
      await expect(page.getByText(new RegExp(shortB, 'i'))).toHaveCount(0)

      await statusSelect.click()
      await page.getByRole('option', { name: 'Completed' }).click()
      await page.getByRole('option', { name: 'Sleeping' }).click()
      await page.keyboard.press('Escape')
      await expect(page.getByRole('listbox')).toBeHidden()
      await expect(statusSelect).toHaveText('Sleeping')
      await page.getByRole('button', { name: /Apply/ }).click()
      await expect(page.getByText(new RegExp(shortA, 'i')).first()).toBeVisible({ timeout: 10_000 })
      await expect(page.getByText(new RegExp(shortB, 'i')).first()).toBeVisible({ timeout: 10_000 })
    } finally {
      await api.dispose()
    }
  })
})
