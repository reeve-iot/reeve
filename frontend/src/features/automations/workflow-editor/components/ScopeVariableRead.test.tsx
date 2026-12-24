import { describe, expect, it } from 'vitest'
import { screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { WORKFLOW_INPUT_NODE_ID } from '@reeve-iot/workflow-core'
import { render } from '../../../../test/render'
import { server } from '../../../../test/server'
import { SEEDED_BLOCK_TYPES } from '../../../../test/seededBlockTypes'
import { NodeConfigPanel } from './NodeConfigPanel'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'

const FILTER = {
  blockTypeId: 'Filter',
  displayName: 'Filter Collection',
  description: '',
  category: 'Control Flow',
  inputs: [
    { name: 'Collection', displayName: 'Collection', type: 'Collection<$T>', isRequired: true },
    {
      name: 'Predicate', displayName: 'Predicate', type: 'Expression<Boolean>', isRequired: true,
      scopeVariables: [{ name: 'item', type: '$T' }],
    },
  ],
  outputs: [{ name: 'Filtered', displayName: 'Filtered', type: 'Collection<$T>', isRequired: true }],
  hasDynamicPorts: false,
  configurationSchema: [
    { name: 'Predicate', label: 'Predicate', type: 'String', required: false, defaultValue: null, description: null },
  ],
  subCanvasNames: [],
  subCanvasInputs: {},
  subCanvasOutputs: {},
  supportsDeclaredOutputs: false,
  typeParameters: [{ name: 'T', constraints: [] }],
}

const undeclared = (name: string) => `'${name}' is a scope variable, read only inside the Expression input that declares it`

function servePreviewOutsideAnyPort() {
  server.use(
    http.get('/api/expressions/context-schema', () => HttpResponse.json({ namespaces: [] })),
    http.post('/api/expressions/preview', async ({ request }) => {
      const body = ((await request.json()) as { expression: string }).expression.slice('expr:'.length)
      const variable = /\$\{(item|value)\}/.exec(body)
      const error = body.trimEnd().endsWith('<')
        ? { message: 'Unexpected end of the expression', position: body.length, suggestion: null, ruleId: 'expression-syntax' }
        : variable === null
          ? null
          : { message: undeclared(variable[1]!), position: variable.index, suggestion: null, ruleId: 'expression-out-of-scope' }
      return HttpResponse.json({ ok: error === null, value: null, type: null, elapsedMicroseconds: 1, error })
    }),
  )
}

function serveAnalysis(refusals: readonly string[] | 'fail') {
  server.use(http.post('/api/workflows/analysis', async ({ request }) => {
    if (refusals === 'fail') return new HttpResponse(null, { status: 503 })
    const { revision } = (await request.json()) as { revision: number }
    const nodeId = useWorkflowEditorStore.getState().selectedNodeId
    const diagnostics = refusals.map((message) => ({
      ruleId: 'expression-out-of-scope', message, nodeId, portName: 'Predicate', canvasPath: [], blockSource: null,
    }))
    return HttpResponse.json({ revision, registryGeneration: 1, diagnostics, nodes: [] })
  }))
}

function openPredicate(blockTypeId: string, predicate: string) {
  seedWorkflowEditorStore({
    blockTypes: [...SEEDED_BLOCK_TYPES, FILTER] as never,
    nodes: [{ id: WORKFLOW_INPUT_NODE_ID, blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} }],
  })
  const editor = useWorkflowEditorStore.getState()
  editor.addNode(blockTypeId, { x: 300, y: 0 })
  const id = useWorkflowEditorStore.getState().nodes.find((n) => n.blockTypeId === blockTypeId)!.id
  editor.patchNodeConfig(id, { Predicate: `expr:${predicate}` })
  editor.setSelectedNode(id)
  render(<NodeConfigPanel workflowId="wf-1" />)
}

describe('an expression that reads the variable its input declares', () => {
  it.each([
    ['WaitForProperty', '${value} < 5', 'value'],
    ['Filter', '${item} > 2', 'item'],
    ['Filter', "jsonPath(${item}, '$.on', 'Boolean')", 'item'],
  ])('shows no error on %s for %s', async (blockTypeId, predicate, variable) => {
    servePreviewOutsideAnyPort()
    serveAnalysis([])
    openPredicate(blockTypeId, predicate)

    expect(await screen.findByText(`reads ${variable}: known only when the workflow runs`)).toBeInTheDocument()
    expect(screen.queryByText(/error:/)).not.toBeInTheDocument()
  })

  it.each([
    ['WaitForProperty', '${item} < 5', 'item'],
    ['Filter', '${value} > 2', 'value'],
  ])('refuses on %s a variable the input does not declare: %s', async (blockTypeId, predicate, variable) => {
    servePreviewOutsideAnyPort()
    serveAnalysis('fail')
    openPredicate(blockTypeId, predicate)

    expect(await screen.findByText(new RegExp(`error: '${variable}' is a scope variable`))).toBeInTheDocument()
  })

  it('shows what the compile refuses beside the declared variable', async () => {
    servePreviewOutsideAnyPort()
    serveAnalysis([undeclared('item')])
    openPredicate('WaitForProperty', '${value} < ${item}')

    expect(await screen.findByText(`error: ${undeclared('item')}`)).toBeInTheDocument()
    expect(screen.queryByText(/known only when the workflow runs/)).not.toBeInTheDocument()
  })

  it('shows a syntax error', async () => {
    servePreviewOutsideAnyPort()
    serveAnalysis([])
    openPredicate('WaitForProperty', '${value} <')

    expect(await screen.findByText(/error: Unexpected end of the expression/)).toBeInTheDocument()
  })
})
