import { expect, test } from '@playwright/test'
import { linearWorkflowDefinition } from '../support/workflow-build'
import { createdWorkflow, json, newApiContext, waitFor } from '../support/api'
import { loginAsAdmin, resetDatabase } from '../support/functional-fixtures'
import { RUN_ID } from '../support/env'

interface HelperDto {
  id: string
  type: string
  name: string
  displayName: string
  valueJson: string
  configJson: string
  attachedToLogicalDeviceId: string | null
  createdAtUtc: string
  updatedAtUtc: string
}

interface WorkflowExecutionSummary {
  id: string
  status: string
}

test.describe('Helpers MVP', () => {
  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    await resetDatabase(api)
    await api.dispose()
  })

  test('create Boolean helper via UI and verify it appears in the list', async ({ page }, testInfo) => {
    const suffix = `${RUN_ID}-r${testInfo.retry}-h1`
    const helperName = `vac_mode_${suffix}`.replace(/-/g, '_').slice(0, 64)
    const displayName = `Vacation Mode ${suffix}`

    await loginAsAdmin(page)
    await page.goto('/app/settings/helpers')

    await expect(page.getByRole('heading', { name: /Helpers/i }).first()).toBeVisible()

    await page.getByTestId('create-helper-button').click()

    await expect(page.getByRole('heading', { name: /Create helper/i })).toBeVisible()

    await page.getByLabel(/Name \(slug\)/i).fill(helperName)

    await page.getByLabel(/Display name/i).fill(displayName)

    const dialogCreateButton = page.getByRole('button', { name: /^Create$/i }).last()
    await dialogCreateButton.click()

    await expect(page.getByTestId(`helper-row-${helperName}`)).toBeVisible({ timeout: 10_000 })
    await expect(page.getByText(displayName)).toBeVisible()
    await expect(page.getByText('Boolean').first()).toBeVisible()
  })

  test('helper value change triggers StateChange workflow', async ({ request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-h2`
    const helperName = `wf_bool_${suffix}`.replace(/-/g, '_').slice(0, 64)

    try {
      const helper = await json<HelperDto>(
        await api.post('/api/helpers', {
          data: {
            type: 'Boolean',
            name: helperName,
            displayName: `WF Bool ${suffix}`,
            valueJson: 'false',
            configJson: '{}',
            attachedToLogicalDeviceId: null,
          },
        }),
        'create boolean helper',
      )

      const workflow = await createdWorkflow(
        await api.post('/api/workflows', {
          data: {
            name: `Helper WF ${suffix}`,
            definitionJson: linearWorkflowDefinition([
              {
                id: 'sum',
                blockTypeId: 'Math',
                position: { x: 100, y: 100 },
                configuration: { A: 1, B: 1, Op: 'Add' },
              },
            ]),
          },
        }),
        'create helper workflow',
      )

      await json(
        await api.post('/api/automations', {
          data: {
            name: `Helper Auto ${suffix}`,
            description: 'e2e helper automation',
            workflowId: workflow.id,
            inputParametersJson: null,
            triggers: [
              {
                triggerTypeId: 'StateChange',
                configurationJson: JSON.stringify({
                  helperId: helper.id,
                  toValue: 'true',
                }),
              },
            ],
          },
        }),
        'create helper automation',
      )

      const executions = await waitFor<WorkflowExecutionSummary[]>(
        'workflow execution triggered by helper state change',
        async () => {
          await api.post(`/api/helpers/${helper.id}/value`, { data: { valueJson: 'false' } })
          await api.post(`/api/helpers/${helper.id}/value`, { data: { valueJson: 'true' } })

          const resp = await api.get(`/api/workflows/${workflow.id}/executions`)
          if (!resp.ok()) return null
          const body = (await resp.json()) as { items?: WorkflowExecutionSummary[] }
          const runs = body.items ?? []
          const succeeded = runs.filter((r) => r.status === 'Succeeded')
          return succeeded.length > 0 ? succeeded : null
        },
        90_000,
        3_000,
      )

      expect(executions.length).toBeGreaterThan(0)
      expect(executions[0].status).toBe('Succeeded')
    } finally {
      await api.dispose()
    }
  })

  test('HelperBooleanWidget renders on dashboard with correct initial state', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-h3`
    const helperName = `dash_bool_${suffix}`.replace(/-/g, '_').slice(0, 64)

    try {
      const helper = await json<HelperDto>(
        await api.post('/api/helpers', {
          data: {
            type: 'Boolean',
            name: helperName,
            displayName: `Dash Bool ${suffix}`,
            valueJson: 'false',
            configJson: '{}',
            attachedToLogicalDeviceId: null,
          },
        }),
        'create dashboard boolean helper',
      )

      await json(
        await api.post('/api/dashboards/personal', {
          data: {
            name: `Helper Dash ${suffix}`,
            definitionJson: JSON.stringify({
              version: 1,
              rootContainer: {
                id: 'root',
                layout: 'leaf',
                sizes: [],
                children: [],
                widgets: [
                  {
                    id: 'w-helper-bool',
                    type: 'helperBoolean',
                    label: null,
                    helperId: helper.id,
                  },
                ],
              },
            }),
          },
        }),
        'create dashboard with helper boolean widget',
      )

      await loginAsAdmin(page)
      await page.goto('/app/dashboard')
      await page.getByRole('tab', { name: new RegExp(`Helper Dash ${suffix}`, 'i') }).click()

      await expect(page.getByText(helperName)).toBeVisible({ timeout: 15_000 })

      const toggle = page.getByRole('switch')
      await expect(toggle).toBeVisible()
      await expect(toggle).not.toBeChecked()
    } finally {
      await api.dispose()
    }
  })

  test('API rejects a helper type that names nothing', async ({ request }) => {
    const api = await newApiContext(request)

    try {
      for (const unknownType of ['Schedule', 'Timer']) {
        const resp = await api.post('/api/helpers', {
          data: {
            type: unknownType,
            name: `unknown_${unknownType.toLowerCase()}`,
            displayName: `Unknown ${unknownType}`,
            valueJson: 'null',
            configJson: '{}',
            attachedToLogicalDeviceId: null,
          },
        })
        expect(
          resp.status(),
          `expected 400 for unknown type ${unknownType}`,
        ).toBe(400)

        const body = (await resp.json()) as { errorCode?: string }
        expect(body.errorCode).toBe('helper_invalid_type')
      }
    } finally {
      await api.dispose()
    }
  })

  test('API stores a DateTime helper as Unix seconds', async ({ request }) => {
    const api = await newApiContext(request)

    try {
      const resp = await api.post('/api/helpers', {
        data: {
          type: 'DateTime',
          name: 'e2e_holiday_until',
          displayName: 'Holiday until',
          valueJson: '"2026-12-24T18:00:00Z"',
          configJson: '{}',
          attachedToLogicalDeviceId: null,
        },
      })
      expect(resp.status(), await resp.text()).toBe(201)

      const body = (await resp.json()) as { valueJson?: string; type?: string }
      expect(body.type).toBe('DateTime')
      expect(body.valueJson?.trim()).toBe('1798135200')
    } finally {
      await api.dispose()
    }
  })
})
