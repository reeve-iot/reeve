import { expect, type APIRequestContext, type Page } from '@playwright/test'
import { json } from './api'

interface WorkflowSummary {
  id: string
  name: string
  hasUnpublishedChanges?: boolean
  currentVersionNumber?: number | null
}

export async function connectFromWorkflowStart(page: Page, targetNodeTestId: string) {
  const canvas = page.getByTestId('workflow-canvas')

  const startPort = canvas.locator('[data-testid^="workflow-port-__workflow_input__-output-"]').first()
  await expect(startPort, 'Workflow Input must expose an output port to drag the start edge from').toBeVisible()

  const targetNode = canvas.locator(`[data-testid="${targetNodeTestId}"]`)
  const targetNodeId = await targetNode.getAttribute('data-node-id')
  expect(targetNodeId, `${targetNodeTestId} must have a node id`).toBeTruthy()
  const targetPort = canvas.locator(`[data-testid^="workflow-port-${targetNodeId}-input-"]`).first()
  const target = (await targetPort.count()) > 0
    ? targetPort
    : targetNode.locator('> rect').first()
  await expect(target, `${targetNodeTestId} offers no drop target for the start edge`).toBeVisible()

  const edge = canvas.locator(`[data-testid="workflow-edge-__workflow_input__-${targetNodeId}"]`)
  const mappingDialog = page.getByRole('dialog', { name: /Map Variables/i })

  async function dragOnce() {
    const from = await startPort.boundingBox()
    const to = await target.boundingBox()
    expect(from, 'Workflow Input output port box').not.toBeNull()
    expect(to, 'target drop-zone box').not.toBeNull()
    if (!from || !to) return

    await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2, { steps: 4 })
    await page.mouse.down()
    await page.mouse.move(to.x + to.width / 2, to.y + to.height / 2, { steps: 12 })
    await page.mouse.move(to.x + to.width / 2, to.y + to.height / 2)
    await page.mouse.up()

    if (await mappingDialog.isVisible().catch(() => false)) {
      await mappingDialog.getByRole('button', { name: /Save Mappings/i }).click()
      await expect(mappingDialog).toBeHidden()
    }
  }

  for (let attempt = 1; attempt <= 3; attempt++) {
    await dragOnce()
    if (await edge.count() > 0) break
  }

  await expect(
    edge,
    'the start edge was not created — did the drag land on the port?',
  ).toBeAttached()
}

export async function addSetPropertyTurningOn(page: Page, deviceFriendlyName: string) {
  const canvas = page.getByTestId('workflow-canvas')

  await page.getByTestId('palette-category-Devices').click()
  await page.getByTestId('workflow-block-SetProperty').click()

  const setNode = canvas.getByTestId('workflow-node-SetProperty')
  await expect(setNode).toBeVisible({ timeout: 5_000 })
  const setNodeId = await setNode.getAttribute('data-node-id')
  expect(setNodeId, 'the SetProperty node must have a node id').toBeTruthy()

  await connectFromWorkflowStart(page, 'workflow-node-SetProperty')

  await setNode.locator('> rect').first().click({ force: true })

  const configPanel = page.getByTestId('node-config-panel')
  await expect(configPanel).toBeVisible()
  const target = configPanel.getByTestId('property-target-section')
  await expect(target).toBeVisible()
  await target.getByRole('combobox', { name: /Target \(device\)/ }).click()
  await page.getByRole('option', { name: deviceFriendlyName, exact: true }).click()
  await target.getByRole('combobox', { name: /Target \(property\)/ }).click()
  await page.getByRole('listbox').getByRole('option', { name: 'Is on', exact: true }).click()

  await expect(page.locator('.MuiMenu-root')).toHaveCount(0)
  const edge = canvas.getByTestId(`workflow-edge-__workflow_input__-${setNodeId}`)
  const edgePoint = await edge.evaluate((group) => {
    const path = group.querySelector('path') as SVGPathElement
    const matrix = path.getScreenCTM()
    if (!matrix) throw new Error('Workflow connection has no screen transform')
    const length = path.getTotalLength()
    for (let step = 0; step <= 96; step++) {
      const offset = step % 2 === 0 ? step / 2 : -(step + 1) / 2
      const at = path.getPointAtLength(length * (0.5 + offset / 100))
      const point = new DOMPoint(at.x, at.y).matrixTransform(matrix)
      if (document.elementFromPoint(point.x, point.y)?.closest('g') === group) return { x: point.x, y: point.y }
    }
    throw new Error('No point of the workflow connection is uncovered')
  })
  await page.mouse.click(edgePoint.x, edgePoint.y)
  const mappingDialog = page.getByRole('dialog', { name: /Map Variables/i })
  await expect(mappingDialog).toBeVisible()
  await mappingDialog.getByRole('combobox', { name: 'Value mapping type' }).click()
  await page.getByRole('listbox').getByRole('option', { name: 'Literal', exact: true }).click()
  await mappingDialog.getByRole('switch', { name: 'Value literal' }).check()
  await mappingDialog.getByRole('button', { name: /Save Mappings/i }).click()
  await expect(mappingDialog).toBeHidden()
}

export const WORKFLOW_INPUT_NODE_ID = '__workflow_input__'

export function linearWorkflowDefinition(
  nodes: Array<Record<string, unknown> & { id: string; blockTypeId: string }>,
  incomingMappings: Record<string, Record<string, unknown>> = {},
): string {
  const supplied = nodes.findIndex((n) => n.blockTypeId === 'WorkflowInput')
  const chain = supplied === -1
    ? [{ id: WORKFLOW_INPUT_NODE_ID, blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} }, ...nodes]
    : [nodes[supplied], ...nodes.filter((_, i) => i !== supplied)]
  const edges = chain.slice(0, -1).map((from, index) => ({
    id: `e_${from.id}_${chain[index + 1].id}`,
    sourceNodeId: from.id,
    targetNodeId: chain[index + 1].id,
    mappings: incomingMappings[chain[index + 1].id] ?? {},
  }))
  return JSON.stringify({ nodes: chain, edges })
}

export async function publishIfDraft(api: APIRequestContext, workflowId: string) {
  const summaries = await json<WorkflowSummary[]>(await api.get('/api/workflows'), 'list workflows')
  const summary = summaries.find((s) => s.id === workflowId)
  expect(summary, `workflow ${workflowId} missing from /api/workflows`).toBeDefined()

  if (!summary!.hasUnpublishedChanges) {
    expect(summary!.currentVersionNumber ?? null,
      `workflow ${workflowId} has neither a draft nor a published version`).not.toBeNull()
    return
  }

  await expect(await api.post(`/api/workflows/${workflowId}/publish`), `publish workflow ${workflowId}`).toBeOK()
}

export async function buildAndPublishSetPropertyWorkflow(
  page: Page,
  api: APIRequestContext,
  options: { workflowName: string; deviceFriendlyName: string },
): Promise<string> {
  const { workflowName, deviceFriendlyName } = options

  await page.goto('/app/workflows')
  await page.getByTestId('create-workflow-button').click()
  await page.getByLabel('Workflow name').fill(workflowName)
  await page.getByRole('button', { name: 'Create workflow', exact: true }).click()

  await addSetPropertyTurningOn(page, deviceFriendlyName)

  const saveResponse = page.waitForResponse(
    (r) =>
      /\/api\/workflows\/[\w-]+$/.test(r.url()) &&
      r.request().method() === 'PUT' &&
      r.ok(),
    { timeout: 20_000 },
  )
  await page.getByTestId('workflow-editor-save-button').click()
  const saveWarning = page.getByRole('dialog', { name: /Save workflow with validation issues/i })
  if (await saveWarning.isVisible().catch(() => false)) {
    await saveWarning.getByRole('button', { name: /Save anyway/i }).click()
  }
  await saveResponse

  await expect(page.getByTestId('workflow-save-outcome')).toBeVisible({ timeout: 15_000 })
  await page.getByTestId('workflow-editor-close-button').click()
  await expect(page.getByRole('heading', { name: 'Workflows', exact: true, level: 1 })).toBeVisible({
    timeout: 15_000,
  })
  await expect(page.getByText(workflowName)).toBeVisible({ timeout: 15_000 })

  const summaries = await json<WorkflowSummary[]>(await api.get('/api/workflows'), 'list workflows')
  const summary = summaries.find((s) => s.name === workflowName)
  expect(summary, `workflow "${workflowName}" missing from /api/workflows`).toBeDefined()
  const workflowId = summary!.id

  await publishIfDraft(api, workflowId)

  return workflowId
}
