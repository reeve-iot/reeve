import { describe, expect, it } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { WORKFLOW_INPUT_NODE_ID } from '@reeve-iot/workflow-core'
import { render } from '../../../../test/render'
import { server } from '../../../../test/server'
import { SEEDED_BLOCK_TYPES } from '../../../../test/seededBlockTypes'
import { NodeConfigPanel } from './NodeConfigPanel'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'
import { isReferenceableNodeId } from '../library/upstreamOutputs'
import { findExpressionField } from '../../../../test/expressionField'

function serveExpressionApi() {
  const previewed: string[] = []
  server.use(
    http.get('/api/expressions/context-schema', () => HttpResponse.json({
      namespaces: [
        { name: 'trigger', type: 'namespace', children: null },
        { name: 'previous', type: 'namespace', children: null },
      ],
    })),
    http.post('/api/expressions/preview', async ({ request }) => {
      previewed.push(((await request.json()) as { expression: string }).expression)
      return HttpResponse.json({
        ok: false, value: null, type: null, elapsedMicroseconds: 1,
        error: {
          message: "references 'previous': an expression outside a workflow has no node outputs",
          position: 0, suggestion: null, ruleId: 'expression-out-of-scope',
        },
      })
    }),
  )
  return { previewed }
}

function buildCanvas() {
  seedWorkflowEditorStore({
    blockTypes: SEEDED_BLOCK_TYPES as never,
    nodes: [{ id: WORKFLOW_INPUT_NODE_ID, blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} }],
  })
  const editor = useWorkflowEditorStore.getState()
  editor.addNode('GetProperty', { x: 300, y: 0 })
  editor.addNode('IfElse', { x: 600, y: 0 })
  const idOf = (blockTypeId: string) => useWorkflowEditorStore.getState().nodes.find((n) => n.blockTypeId === blockTypeId)!.id
  const read = idOf('GetProperty')
  const branch = idOf('IfElse')
  editor.setNodeTypeArguments(read, { T: 'Number' })
  editor.addEdge(read, branch)
  editor.setSelectedNode(branch)
  return { read, branch }
}

function serveAnalysis(answer: { refuse: { nodeId: string; message: string }[] } | 'fail') {
  server.use(http.post('/api/workflows/analysis', async ({ request }) => {
    if (answer === 'fail') return new HttpResponse(null, { status: 503 })
    const { revision } = (await request.json()) as { revision: number }
    const diagnostics = answer.refuse.map(({ nodeId, message }) => ({
      ruleId: 'expression-out-of-scope', message, nodeId, portName: null, canvasPath: [], blockSource: null,
    }))
    return HttpResponse.json({ revision, registryGeneration: 1, diagnostics, nodes: [] })
  }))
}

const condition = (branch: string) =>
  useWorkflowEditorStore.getState().nodes.find((n) => n.id === branch)?.configuration['Condition']

describe('If/Else reading the block before it', () => {
  it('inserts a reference to the Get Property output the expression language can read', async () => {
    const { previewed } = serveExpressionApi()
    const { read, branch } = buildCanvas()
    expect(isReferenceableNodeId(read)).toBe(true)
    const user = setupUser()

    render(<NodeConfigPanel />)
    await user.click(screen.getByTestId('mode-expression-Condition'))
    await user.click(await screen.findByTestId('expression-insert-value'))
    await user.click(await screen.findByRole('menuitem', { name: /Get Property → Value/ }))
    await waitFor(async () => expect(await findExpressionField()).toHaveFocus())
    await user.paste(' > 1000')

    expect(condition(branch)).toBe('expr:${previous.' + read + '.Value} > 1000')
    await waitFor(() => expect(previewed).toContain(condition(branch)))
    expect(await screen.findByText('reads Get Property → Value: known only when the workflow runs')).toBeInTheDocument()
    expect(screen.queryByText(/error:/)).not.toBeInTheDocument()
  })

  it('offers the wired blocks under previous in the autocomplete', async () => {
    serveExpressionApi()
    const { read } = buildCanvas()
    const user = setupUser()

    render(<NodeConfigPanel />)
    await user.click(screen.getByTestId('mode-expression-Condition'))
    const input = await findExpressionField()
    await user.type(input, '${{previous.')
    await user.click(await screen.findByTestId(`expression-autocomplete-item-${read}`))
    await user.keyboard('.')

    expect(await screen.findByTestId('expression-autocomplete-item-Value')).toHaveTextContent('Number')
  })

  it("shows the compile's refusal of a block name used as an id, and says how to read the block", async () => {
    serveExpressionApi()
    const { branch } = buildCanvas()
    const refusal = "Expression on node 'x' references 'previous.Get Property.Value': node 'Get Property' does not run before this one"
    serveAnalysis({ refuse: [{ nodeId: branch, message: refusal }] })
    useWorkflowEditorStore.getState().patchNodeConfig(branch, { Condition: 'expr:${previous.Get Property.Value} > 1000' })

    render(<NodeConfigPanel />)

    expect(await screen.findByText(`error: ${refusal}`)).toBeInTheDocument()
    expect(screen.getByText(/'Get Property' is the block's name, not its id/)).toBeInTheDocument()
  })

  it('shows a refusal the preview hides behind the node read, never the run-only note', async () => {
    serveExpressionApi()
    const { read, branch } = buildCanvas()
    const refusal = "Expression on node 'x' references 'helper.Kitchen.Nope', which does not exist."
    serveAnalysis({ refuse: [{ nodeId: branch, message: refusal }] })
    useWorkflowEditorStore.getState().patchNodeConfig(branch, {
      Condition: 'expr:${previous.' + read + '.Value} > ${helper.Kitchen.Nope}',
    })

    render(<NodeConfigPanel />)

    expect(await screen.findByText(`error: ${refusal}`)).toBeInTheDocument()
    expect(screen.queryByText(/known only when the workflow runs/)).not.toBeInTheDocument()
  })

  it('shows no error for a read the compile accepts though nothing wires it before the node', async () => {
    serveExpressionApi()
    const { branch } = buildCanvas()
    useWorkflowEditorStore.getState().patchNodeConfig(branch, { Condition: 'expr:${previous.earlier.Value} > 1' })

    render(<NodeConfigPanel />)

    expect(await screen.findByText('reads earlier → Value: known only when the workflow runs')).toBeInTheDocument()
    expect(screen.queryByText(/error:|check:/)).not.toBeInTheDocument()
  })

  it('keeps the canvas hint a warning while the compile has not answered', async () => {
    serveExpressionApi()
    serveAnalysis('fail')
    const { branch } = buildCanvas()
    useWorkflowEditorStore.getState().patchNodeConfig(branch, { Condition: 'expr:${previous.earlier.Value} > 1' })

    render(<NodeConfigPanel />)

    expect(await screen.findByText(/check: 'earlier' is not a block wired before this one/)).toBeInTheDocument()
    expect(screen.queryByText(/error:/)).not.toBeInTheDocument()
  })
})
