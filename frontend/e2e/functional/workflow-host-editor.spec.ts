import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { HARMLESS_BLOCK, createWorkflow, createdWorkflow, json, newApiContext, newVirtualDevicesContext } from '../support/api'
import { expectVirtualDeviceState, loginAsAdmin, resetDatabase } from '../support/functional-fixtures'
import { createVirtualLight, ensureVirtualDevicesPlugin, patchVirtualState, resetVirtualDevices, resyncVirtualDevices, waitForDeviceBySourceId } from '../support/virtual-devices'
import { addSetPropertyTurningOn, connectFromWorkflowStart, linearWorkflowDefinition, publishIfDraft } from '../support/workflow-build'

interface WorkflowSummary { id: string; name: string }

test.describe('Workflow editor host integrations', () => {
  test.beforeEach(async ({ page, request }) => {
    const api = await newApiContext(request)
    await resetDatabase(api)
    await api.dispose()
    await loginAsAdmin(page)
  })

  test('trigger namespace expression entered in the editor publishes and is stored', async ({ page, request }) => {
    const api = await newApiContext(request)
    const name = `Trigger expression ${RUN_ID}`
    try {
      await page.goto('/app/workflows')
      await page.getByTestId('create-workflow-button').click()
      await page.getByLabel('Workflow name').fill(name)
      await page.getByRole('button', { name: 'Create workflow', exact: true }).click()
      await page.getByTestId('palette-category-Control Flow').click()
      await page.getByTestId('workflow-block-WaitTemplate').click()
      await connectFromWorkflowStart(page, 'workflow-node-WaitTemplate')
      const node = page.getByTestId('workflow-canvas').getByTestId('workflow-node-WaitTemplate')
      await node.locator('> rect').first().click({ force: true })
      const expressionField = page.getByTestId('node-config-panel')
      const editor = expressionField.getByLabel('Expression expression')
      await editor.fill('jsonPath(${trigger.someField}, "$.value", "Boolean")')
      await expect(editor).toHaveValue('jsonPath(${trigger.someField}, "$.value", "Boolean")')
      await expressionField.getByTestId('port-value-input-TimeoutSeconds').fill('30')
      const saved = page.waitForResponse(r => /\/api\/workflows\/[\w-]+$/.test(r.url()) && r.request().method() === 'PUT')
      await page.getByTestId('workflow-editor-save-button').click()
      const saveResponse = await saved
      expect(saveResponse.ok()).toBeTruthy()
      const workflows = await json<WorkflowSummary[]>(await api.get('/api/workflows'), 'list workflows')
      const workflow = workflows.find(item => item.name === name)
      expect(workflow).toBeDefined()
      await publishIfDraft(api, workflow!.id)
      const published = await json<{ currentVersionNumber: number }>(
        await api.get(`/api/workflows/${workflow!.id}`), 'read published trigger expression workflow',
      )
      const version = await json<{ definitionJson: string }>(
        await api.get(`/api/workflows/${workflow!.id}/versions/${published.currentVersionNumber}`), 'read published version',
      )
      const definition = JSON.parse(version.definitionJson) as {
        nodes: Array<{ blockTypeId: string; configuration: { Expression?: string } }>
      }
      expect(definition.nodes.find(item => item.blockTypeId === 'WaitTemplate')?.configuration.Expression)
        .toBe('expr:jsonPath(${trigger.someField}, "$.value", "Boolean")')
    } finally {
      await api.dispose()
    }
  })

  test('a block name is on the block after save and reload', async ({ page }) => {
    const name = `Named block ${RUN_ID}`
    await page.goto('/app/workflows')
    await page.getByTestId('create-workflow-button').click()
    await page.getByLabel('Workflow name').fill(name)
    await page.getByRole('button', { name: 'Create workflow', exact: true }).click()
    await page.getByTestId('palette-category-Control Flow').click()
    await page.getByTestId('workflow-block-WaitForDuration').click()
    await connectFromWorkflowStart(page, 'workflow-node-WaitForDuration')
    const node = page.getByTestId('workflow-canvas').getByTestId('workflow-node-WaitForDuration')
    await node.locator('> rect').first().click({ force: true })
    await page.getByTestId('node-config-panel').getByLabel('Block name').fill('Let it settle')
    await page.getByTestId('node-config-panel').getByTestId('port-value-input-DurationMs').fill('100')
    const saved = page.waitForResponse(r => /\/api\/workflows\/[\w-]+$/.test(r.url()) && r.request().method() === 'PUT' && r.ok())
    await page.getByTestId('workflow-editor-save-button').click()
    await saved

    await page.reload()

    await expect(node).toContainText('Let it settle')
  })

  test('SubWorkflow configuration uses the host workflow picker @smoke', async ({ page, request }) => {
    const api = await newApiContext(request)
    const innerName = `Picker inner ${RUN_ID}`
    const outerName = `Picker outer ${RUN_ID}`
    await createWorkflow(api, innerName, 'picker target', { nodes: [HARMLESS_BLOCK], edges: [] })
    await page.goto('/app/workflows')
    await page.getByTestId('create-workflow-button').click()
    await page.getByLabel('Workflow name').fill(outerName)
    await page.getByRole('button', { name: 'Create workflow', exact: true }).click()
    await page.getByTestId('palette-category-Workflow').click()
    await page.getByTestId('workflow-block-SubWorkflow').click()
    await connectFromWorkflowStart(page, 'workflow-node-SubWorkflow')
    const node = page.getByTestId('workflow-canvas').getByTestId('workflow-node-SubWorkflow')
    await node.locator('> rect').first().click({ force: true })
    const picker = page.getByTestId('node-config-panel').getByTestId('subworkflow-select')
    await expect(picker).toBeVisible()
    await picker.locator('[role="combobox"]').click()
    await page.getByRole('option', { name: innerName, exact: true }).click()
    await expect(picker).toContainText(innerName)
    const save = page.waitForResponse(r => /\/api\/workflows\/[\w-]+$/.test(r.url()) && r.request().method() === 'PUT' && r.ok())
    await page.getByTestId('workflow-editor-save-button').click()
    const warning = page.getByRole('dialog', { name: /Save workflow with validation issues/i })
    if (await warning.isVisible().catch(() => false)) await warning.getByRole('button', { name: /Save anyway/i }).click()
    const response = await save
    const outerId = response.url().split('/').at(-1)!
    const stored = await json<{ definitionJson: string }>(await api.get(`/api/workflows/${outerId}`), 'read saved workflow')
    const definition = JSON.parse(stored.definitionJson) as { nodes: Array<{ blockTypeId: string; configuration: { WorkflowId?: string } }> }
    const inner = await json<WorkflowSummary[]>(await api.get('/api/workflows'), 'list workflows')
    const innerId = inner.find(w => w.name === innerName)?.id
    expect(innerId).toBeTruthy()
    expect(definition.nodes.find(n => n.blockTypeId === 'SubWorkflow')?.configuration.WorkflowId).toBe(innerId)
    await api.dispose()
  })

  test('Version History rollback makes a copy of the selected version current', async ({ page, request }) => {
    const api = await newApiContext(request)
    const name = `History ${RUN_ID}`
    try {
      const create = await api.post('/api/workflows', { data: {
        name, definitionJson: linearWorkflowDefinition([{
          id: 'delay', blockTypeId: 'WaitForDuration', position: { x: 240, y: 0 }, configuration: { DurationMs: 100 },
        }]),
      } })
      const created = await createdWorkflow(create, 'create history test workflow')
      const workflowId = created.id
      const update = await api.put(`/api/workflows/${workflowId}`, { data: {
        name, definitionJson: linearWorkflowDefinition([{
          id: 'delay', blockTypeId: 'WaitForDuration', position: { x: 240, y: 0 }, configuration: { DurationMs: 200 },
        }]), autoPublish: true,
      } })
      expect(update.ok()).toBeTruthy()
      const target = await json<{ versionNumber: number; definitionJson: string }>(
        await api.get(`/api/workflows/${workflowId}/versions/1`), 'read rollback target version',
      )
      const targetDefinition = JSON.parse(target.definitionJson) as {
        nodes: Array<{ blockTypeId: string; configuration: { DurationMs?: number } }>
      }
      expect(target.versionNumber).toBe(1)
      expect(targetDefinition.nodes.find(node => node.blockTypeId === 'WaitForDuration')?.configuration.DurationMs).toBe(100)
      const beforeRollback = await json<{ currentVersionNumber?: number }>(
        await api.get(`/api/workflows/${workflowId}`), 'read current workflow before rollback',
      )
      expect(beforeRollback.currentVersionNumber).toBe(2)
      await page.goto('/app/workflows')
      await page.getByRole('button', { name: `Edit ${name}` }).click()
      await expect(page.getByTestId('workflow-canvas').getByTestId('workflow-node-WaitForDuration')).toBeVisible()
      await page.getByTestId('workflow-editor-history-button').click()
      await expect(page.getByRole('heading', { name: 'Version history' })).toBeVisible()
      const restore = page.locator('li').filter({ hasText: 'Version 1' }).getByRole('button', { name: 'Restore' })
      await expect(restore).toBeVisible()
      await restore.click()
      await expect(page.getByRole('dialog', { name: /Rollback to version 1/ })).toBeVisible()
      const rollbackResponse = page.waitForResponse(r => r.url().endsWith(`/api/workflows/${workflowId}/versions/1/rollback`) && r.request().method() === 'POST')
      await page.getByRole('dialog', { name: /Rollback to version 1/ }).getByRole('button', { name: 'Rollback', exact: true }).click()
      expect((await rollbackResponse).ok()).toBeTruthy()
      await expect(page.getByRole('button', { name: 'Close version history' })).toBeHidden()
      const workflowAfterRollback = await json<{ currentVersionNumber?: number }>(
        await api.get(`/api/workflows/${workflowId}`), 'read workflow after rollback',
      )
      expect(workflowAfterRollback.currentVersionNumber).toBeGreaterThan(beforeRollback.currentVersionNumber!)
      const version = await json<{ versionNumber: number; definitionJson: string }>(
        await api.get(`/api/workflows/${workflowId}/versions/${workflowAfterRollback.currentVersionNumber}`), 'read current version',
      )
      expect(version.versionNumber).toBe(workflowAfterRollback.currentVersionNumber)
      const restoredDefinition = JSON.parse(version.definitionJson) as {
        nodes: Array<{ blockTypeId: string; configuration: { DurationMs?: number } }>
      }
      expect(restoredDefinition.nodes.find(node => node.blockTypeId === 'WaitForDuration')?.configuration.DurationMs).toBe(100)
    } finally {
      await api.dispose()
    }
  })

  test('a failing block in TryCatch Try routes the failure to Catch', async ({ page, request }) => {
    const api = await newApiContext(request)
    const virtual = await newVirtualDevicesContext(request)
    const name = `Try catch ${RUN_ID}`
    const sourceId = `try-catch-${RUN_ID}`
    const lightName = `Try catch light ${RUN_ID}`
    try {
      await resetVirtualDevices(virtual)
      await createVirtualLight(virtual, sourceId, lightName)
      const pluginId = await ensureVirtualDevicesPlugin(api)
      await resyncVirtualDevices(api, pluginId)
      await waitForDeviceBySourceId(api, sourceId)
      await page.goto('/app/workflows')
      await page.getByTestId('create-workflow-button').click()
      await page.getByLabel('Workflow name').fill(name)
      await page.getByRole('button', { name: 'Create workflow', exact: true }).click()
      await page.getByTestId('palette-category-Control Flow').click()
      await page.getByTestId('workflow-block-TryCatch').click()
      const canvas = page.getByTestId('workflow-canvas')
      const container = canvas.getByTestId('workflow-node-TryCatch')
      const id = await container.getAttribute('data-node-id')
      expect(id).toBeTruthy()
      await connectFromWorkflowStart(page, 'workflow-node-TryCatch')
      await canvas.locator(`[data-subcanvas-entry="${id}:Try"]`).click()
      await page.getByTestId('palette-category-Math').click()
      await page.getByTestId('workflow-block-Math').click()
      const math = canvas.getByTestId('workflow-node-Math')
      await connectFromWorkflowStart(page, 'workflow-node-Math')
      await math.locator('> rect').first().click({ force: true })
      const mathConfig = page.getByTestId('node-config-panel')
      await mathConfig.getByTestId('mode-expression-A').click()
      await mathConfig.getByLabel('A expression').fill('1')
      await mathConfig.getByTestId('mode-expression-B').click()
      await mathConfig.getByLabel('B expression').fill('0')
      await mathConfig.getByTestId('port-value-input-Op').selectOption('Div')
      await expect(mathConfig.getByTestId('port-value-input-Op')).toHaveValue('Div')
      await page.getByRole('button', { name: /main workflow/i }).click()
      await canvas.locator(`[data-subcanvas-entry="${id}:Catch"]`).click()
      await addSetPropertyTurningOn(page, lightName)
      await page.getByRole('button', { name: /main workflow/i }).click()
      const saved = page.waitForResponse(r => /\/api\/workflows\/[\w-]+$/.test(r.url()) && r.request().method() === 'PUT' && r.ok())
      await page.getByTestId('workflow-editor-save-button').click()
      const warning = page.getByRole('dialog', { name: /Save workflow with validation issues/i })
      if (await warning.isVisible().catch(() => false)) await warning.getByRole('button', { name: /Save anyway/i }).click()
      await saved
      const rows = await api.get('/api/workflows')
      const workflows = await rows.json() as WorkflowSummary[]
      const workflow = workflows.find(w => w.name === name)
      expect(workflow).toBeDefined()
      await publishIfDraft(api, workflow!.id)
      const savedWorkflow = await json<{ definitionJson: string }>(await api.get(`/api/workflows/${workflow!.id}`), 'read published try catch workflow')
      const savedDefinition = JSON.parse(savedWorkflow.definitionJson) as {
        nodes: Array<{
          blockTypeId: string
          configuration: { Op?: string }
          subCanvases?: Record<string, { nodes: Array<{ blockTypeId: string; configuration: { Op?: string } }> }>
        }>
      }
      const storedTryCatch = savedDefinition.nodes.find(n => n.blockTypeId === 'TryCatch')
      expect(storedTryCatch?.subCanvases?.Try?.nodes.find(n => n.blockTypeId === 'Math')?.configuration.Op).toBe('Div')
      expect(storedTryCatch?.subCanvases?.Catch?.nodes.some(n => n.blockTypeId === 'SetProperty')).toBe(true)
      await patchVirtualState(virtual, sourceId, { on: 'INIT' })
      await expectVirtualDeviceState(virtual, sourceId, { on: 'INIT' })
      const run = await api.post(`/api/workflows/${workflow!.id}/execute`, { data: {} })
      expect(run.ok()).toBeTruthy()
      await expectVirtualDeviceState(virtual, sourceId, { on: true }, 15_000)
      let executionId: string | undefined
      await expect.poll(async () => {
        const executions = await json<{ items: Array<{ id: string; status: string }> }>(
          await api.get(`/api/workflows/${workflow!.id}/executions`), 'list workflow executions',
        )
        const latest = executions.items[0]
        executionId = latest && ['Succeeded', 'Failed'].includes(latest.status) ? latest.id : undefined
        return executionId
      }).toBeTruthy()
      expect(executionId).toBeTruthy()
      const execution = await json<{ steps: Array<{ nodeType: string; status: string; errorMessage?: string; outputsJson?: string }> }>(
        await api.get(`/api/workflows/${workflow!.id}/executions/${executionId!}`), 'read try catch execution steps',
      )
      const failedMath = execution.steps.find(step => step.nodeType === 'Math')
      expect(failedMath?.status).toBe('Failed')
      expect(failedMath?.errorMessage).toContain('Division by zero')
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })
})
