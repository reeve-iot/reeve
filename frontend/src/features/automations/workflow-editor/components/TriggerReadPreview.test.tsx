import { describe, expect, it } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { WORKFLOW_INPUT_NODE_ID } from '@reeve-iot/workflow-core'
import { render } from '../../../../test/render'
import { server } from '../../../../test/server'
import { SEEDED_BLOCK_TYPES } from '../../../../test/seededBlockTypes'
import { NodeConfigPanel } from './NodeConfigPanel'
import { seedWorkflowEditorStore } from '../test/seedEditorStore'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'

type PreviewAnswer =
  | { ok: true; value: unknown; type: string }
  | { ok: false; message: string; position: number; ruleId: string }

function serveExpressionApi(answer: PreviewAnswer) {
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
      return HttpResponse.json(answer.ok
        ? { ok: true, value: answer.value, type: answer.type, error: null, elapsedMicroseconds: 1 }
        : {
          ok: false, value: null, type: null, elapsedMicroseconds: 1,
          error: { message: answer.message, position: answer.position, suggestion: null, ruleId: answer.ruleId },
        })
    }),
  )
  return { previewed }
}

function notificationReading(message: string) {
  seedWorkflowEditorStore({
    blockTypes: SEEDED_BLOCK_TYPES as never,
    nodes: [{ id: WORKFLOW_INPUT_NODE_ID, blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} }],
  })
  const editor = useWorkflowEditorStore.getState()
  editor.addNode('SendNotification', { x: 300, y: 0 })
  const notify = useWorkflowEditorStore.getState().nodes.find((n) => n.blockTypeId === 'SendNotification')!.id
  editor.patchNodeConfig(notify, { Message: message })
  editor.setSelectedNode(notify)
  return notify
}

const absentZone = {
  ok: false,
  message: "jsonPath at position 14: the path '$' found nothing, and String is not nullable.",
  position: 14,
  ruleId: 'expression-runtime-error',
} as const

describe('Send Notification reading the trigger', () => {
  it('says a trigger read is known only when the workflow runs instead of showing the null preview failing', async () => {
    const message = 'expr:"Person in " + jsonPath(${trigger.zone}, "$", "String")'
    const { previewed } = serveExpressionApi(absentZone)
    notificationReading(message)

    render(<NodeConfigPanel />)

    await waitFor(() => expect(previewed).toContain(message))
    expect(await screen.findByText(/reads trigger\.zone: known only when the workflow runs/)).toBeInTheDocument()
    expect(screen.queryByText(/error:/)).not.toBeInTheDocument()
  })

  it('does not present the null a trigger read takes in the preview as the value the block will get', async () => {
    const message = 'expr:jsonPath(${trigger.zone}, "$", "String?")'
    const { previewed } = serveExpressionApi({ ok: true, value: null, type: 'String?' })
    notificationReading(message)

    render(<NodeConfigPanel />)

    await waitFor(() => expect(previewed).toContain(message))
    expect(await screen.findByText(/reads trigger\.zone: known only when the workflow runs/)).toBeInTheDocument()
    expect(screen.queryByText(/evaluates to/)).not.toBeInTheDocument()
  })

  it('names each trigger key the expression reads, a key with a space and the envelope fields included', async () => {
    const message = 'expr:${trigger.id} + " " + jsonPath(${trigger.my zone}, "$", "String?")'
    serveExpressionApi({ ok: true, value: null, type: 'String?' })
    notificationReading(message)

    render(<NodeConfigPanel />)

    expect(await screen.findByText(/reads trigger\.id, trigger\.my zone: known only when the workflow runs/)).toBeInTheDocument()
  })

  it('still shows a refusal the typer gives an expression that reads the trigger', async () => {
    const refusal = "'jsonPath' takes a type name as its third argument"
    serveExpressionApi({ ok: false, message: refusal, position: 5, ruleId: 'expression-type-mismatch' })
    notificationReading('expr:jsonPath(${trigger.zone}, "$", 3)')

    render(<NodeConfigPanel />)

    expect(await screen.findByText(new RegExp(`error: ${refusal}`))).toBeInTheDocument()
    expect(screen.queryByText(/known only when the workflow runs/)).not.toBeInTheDocument()
  })

  it('still shows a failed evaluation of an expression that reads nothing known only at run time', async () => {
    serveExpressionApi({ ...absentZone, message: 'division by zero', position: 2 })
    notificationReading('expr:1 / 0')

    render(<NodeConfigPanel />)

    expect(await screen.findByText(/error: division by zero/)).toBeInTheDocument()
  })
})
