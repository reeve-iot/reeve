import { describe, expect, it, vi, afterEach } from 'vitest'
import { screen, fireEvent, waitFor } from '@testing-library/react'
import { render } from '../../../../test/render'
import { api } from '../../../../lib/api'
import { queryClient } from '../../../../lib/queryClient'
import type { WorkflowDiffResponse, WorkflowVersionResponse } from '../../../../contracts/generated/automations'
import { WorkflowDiffView } from './WorkflowDiffView'

vi.mock('./WorkflowCanvas', () => import('../../../../test/workflowCanvasStub'))

const WORKFLOW_ID = 'wf-0002-0000-0000-000000000000'

const definition = {
  nodes: [
    {
      id: 'c1', blockTypeId: 'IfElse', position: { x: 0, y: 0 }, configuration: {},
      subCanvases: { Then: { nodes: [{ id: 'n1', blockTypeId: 'Log', position: { x: 0, y: 0 }, configuration: {} }], edges: [] } },
    },
    { id: 'n1', blockTypeId: 'Log', position: { x: 0, y: 0 }, configuration: {} },
  ],
  edges: [],
}

const version = (versionNumber: number): WorkflowVersionResponse => ({
  id: `v${versionNumber}`,
  workflowId: WORKFLOW_ID,
  versionNumber,
  definitionJson: JSON.stringify(definition),
  inputParametersJson: '[]',
  outputParametersJson: '[]',
  createdByUserId: '11111111-0000-0000-0000-000000000001',
  createdAtUtc: '2026-05-30T10:00:00Z',
  changeMessage: null,
  isPublished: false,
  publishedAtUtc: null,
})

const diff: WorkflowDiffResponse = {
  addedNodes: [],
  removedNodes: [{ id: 'n1', blockTypeId: 'Log', name: '', canvasPath: [] }],
  modifiedNodes: [{
    id: 'n1', configChanges: {}, errorPolicyChanged: false, retryPolicyChanged: false,
    canvasPath: [{ nodeId: 'c1', subCanvas: 'Then' }], changedFields: ['configuration'],
  }],
  addedEdges: [],
  removedEdges: [],
  parameterChanges: { added: [], removed: [], modified: [] },
  modifiedCanvases: [],
  outputParameterChanges: { added: [], removed: [], modified: [] },
}

describe('WorkflowDiffView highlight wiring', () => {
  afterEach(() => {
    vi.restoreAllMocks()
    queryClient.clear()
  })

  it('rescopes each side\'s highlights to the canvas it is currently showing, and keeps A and B on their own sides', async () => {
    vi.spyOn(api.workflows, 'getVersion').mockImplementation((_id, n) => Promise.resolve(version(n)))
    vi.spyOn(api.workflows, 'diffVersions').mockResolvedValue(diff)

    render(<WorkflowDiffView workflowId={WORKFLOW_ID} versionA={1} versionB={2} blockTypes={[]} isOpen onClose={vi.fn()} />)

    const initial = await screen.findAllByTestId('workflow-canvas-highlights', {}, { timeout: 5000 })
    expect(initial.map((el) => el.textContent)).toEqual(['{"n1":"removed"}', '{}'])

    fireEvent.click(screen.getAllByText('enter c1/Then')[0]!)
    await waitFor(() => {
      expect(screen.getAllByTestId('workflow-canvas-highlights').map((el) => el.textContent)).toEqual(['{"n1":"modified"}', '{}'])
    }, { timeout: 5000 })
  })
})
