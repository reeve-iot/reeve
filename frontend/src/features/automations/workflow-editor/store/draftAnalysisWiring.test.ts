import { afterEach, describe, expect, it } from 'vitest'
import { waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { server } from '../../../../test/server'
import { setAnalysedWorkflowId, useWorkflowEditorStore } from './workflowEditorStore'

const WORKFLOW_ID = '0d9c6f1e-6a43-4a43-9b0a-7e6f3b1d2c11'

interface PostedDraft {
  workflowId: string | null
  revision: number
  definitionJson: string
}

function serveAnalysis(posted: PostedDraft[]) {
  server.use(
    http.post('/api/workflows/analysis', async ({ request }) => {
      const draft = (await request.json()) as PostedDraft
      posted.push(draft)
      return HttpResponse.json({
        revision: draft.revision,
        registryGeneration: 1,
        diagnostics: [{
          ruleId: 'json-projection-invalid', message: 'Wire needs a projection.', nodeId: 'math', portName: 'A',
          canvasPath: [], blockSource: null,
        }],
        nodes: [],
      })
    }),
  )
}

const PROBE = { nodes: [{ id: 'wiring-probe', blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} }], edges: [] }
const probePosts = (posted: PostedDraft[]) => posted.filter((draft) => draft.definitionJson.includes('wiring-probe'))

describe('the editor asks the server about its draft', () => {
  afterEach(() => { setAnalysedWorkflowId(null) })

  it('posts the draft after a load, names the workflow, and keeps the answer for that revision', async () => {
    const posted: PostedDraft[] = []
    serveAnalysis(posted)
    setAnalysedWorkflowId(WORKFLOW_ID)

    useWorkflowEditorStore.getState().loadWorkflow(PROBE)

    await waitFor(() => { expect(useWorkflowEditorStore.getState().analysis).not.toBeNull() })
    const [draft, ...others] = probePosts(posted)
    expect(others).toEqual([])
    expect(draft.workflowId).toBe(WORKFLOW_ID)
    expect(draft.revision).toBe(useWorkflowEditorStore.getState().revision)
    expect(useWorkflowEditorStore.getState().analysis?.diagnostics.map((d) => d.ruleId)).toEqual(['json-projection-invalid'])
  })

  it('posts a workflow that is not saved yet with no workflow id', async () => {
    const posted: PostedDraft[] = []
    serveAnalysis(posted)

    useWorkflowEditorStore.getState().loadWorkflow(PROBE)

    await waitFor(() => { expect(probePosts(posted)).toHaveLength(1) })
    expect(probePosts(posted)[0].workflowId).toBeNull()
  })

  it('keeps the last answer and records the failure when the server cannot answer', async () => {
    server.use(http.post('/api/workflows/analysis', () => HttpResponse.json({ title: 'down' }, { status: 503 })))

    useWorkflowEditorStore.getState().loadWorkflow(PROBE)

    await waitFor(() => { expect(useWorkflowEditorStore.getState().analysisError).not.toBeNull() })
    expect(useWorkflowEditorStore.getState().analysis).toBeNull()
  })
})
