import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { createdWorkflow, json, newApiContext } from '../support/api'
import { loginAsAdmin } from '../support/functional-fixtures'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'
import { linearWorkflowDefinition } from '../support/workflow-build'

test.describe('Workflow editor breakpoints', () => {
  skipWithoutAdminPassword('E2E_ADMIN_PASSWORD not set')

  test('a breakpoint set by right click holds the debug run, which steps and resumes', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const name = `Breakpoints ${RUN_ID}-r${testInfo.retry}`
    const sum = (id: string, x: number) => ({
      id, blockTypeId: 'Math', configuration: { A: 1, B: 2, Op: 'Add' }, position: { x, y: 0 },
    })
    try {
      await resetDatabase(api)
      await createdWorkflow(
        await api.post('/api/workflows', {
          data: { name, definitionJson: linearWorkflowDefinition([sum('first', 220), sum('second', 440), sum('third', 660)]) },
        }),
        'create breakpoint workflow',
      )
      const summaries = await json<Array<{ id: string; name: string }>>(await api.get('/api/workflows'), 'list workflows')
      const workflow = summaries.find((summary) => summary.name === name)
      expect(workflow).toBeDefined()

      await loginAsAdmin(page)
      await page.goto('/app/workflows')
      await page.getByLabel(`Edit ${name}`).click()
      const block = page.getByTestId('workflow-canvas').locator('[data-node-id="second"] > rect').first()
      await block.click({ button: 'right', force: true })
      await page.getByTestId('workflow-debug-start-button').click()

      const pausedAt = page.getByText('Paused at:').locator('..')
      await expect(pausedAt).toContainText('Math (2 of 3)', { timeout: 20_000 })
      await page.getByTestId('debug-step-button').click()
      await expect(pausedAt).toContainText('Math (3 of 3)', { timeout: 20_000 })
      await page.getByTestId('debug-resume-button').click()
      await expect(page.getByText('Completed', { exact: true })).toBeVisible({ timeout: 20_000 })
    } finally {
      await api.dispose()
    }
  })
})
