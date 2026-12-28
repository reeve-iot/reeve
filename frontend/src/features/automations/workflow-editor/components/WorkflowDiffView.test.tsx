import { describe, expect, it, vi, afterEach } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import { render } from '../../../../test/render'
import { api } from '../../../../lib/api'
import { queryClient } from '../../../../lib/queryClient'
import type {
  WorkflowDiffCanvas,
  WorkflowDiffModifiedNode,
  WorkflowDiffResponse,
  WorkflowVersionResponse,
} from '../../../../contracts/generated/automations'
import { summariseNodeChanges, summariseCanvasChanges } from './workflowDiffSummary'
import { WorkflowDiffView } from './WorkflowDiffView'

vi.mock('./WorkflowCanvas', () => import('../../../../test/workflowCanvasStub'))

const node = (overrides: Partial<WorkflowDiffModifiedNode> = {}): WorkflowDiffModifiedNode => ({
  id: 'n1',
  configChanges: {},
  errorPolicyChanged: false,
  retryPolicyChanged: false,
  canvasPath: [],
  changedFields: [],
  ...overrides,
})

const canvas = (overrides: Partial<WorkflowDiffCanvas> = {}): WorkflowDiffCanvas => ({
  canvasPath: [],
  changedFields: [],
  ...overrides,
})

describe('summariseNodeChanges', () => {
  it('says a change to the policy on the node once', () => {
    const summary = summariseNodeChanges(node({ errorPolicyChanged: true, changedFields: ['errorPolicy'] }))

    expect(summary).toBe('error policy')
  })

  it('counts a configuration key named errorPolicy as configuration, since no run reads it as a policy', () => {
    const summary = summariseNodeChanges(node({
      configChanges: { errorPolicy: { from: '"FailWorkflow"', to: '"EmitError"' } },
      changedFields: ['configuration'],
    }))

    expect(summary).toBe('1 config')
  })

  it('names the node fields that changed besides configuration and the policies', () => {
    const summary = summariseNodeChanges(node({ changedFields: ['passthrough', 'outputPorts', 'subCanvases', 'blockTypeId'] }))

    expect(summary).toBe('passthrough, output ports, branches, block type')
  })

  it('says a retry change once, whichever of its three keys moved', () => {
    const summary = summariseNodeChanges(node({
      configChanges: { retryCount: { from: '3', to: '7' }, retryBackoffSeconds: { from: '1', to: '2' } },
      retryPolicyChanged: true,
      changedFields: ['configuration'],
    }))

    expect(summary).toBe('retry policy')
  })

  it('counts an ordinary configuration change and names the policies beside it', () => {
    const summary = summariseNodeChanges(node({
      configChanges: {
        Url: { from: '"a"', to: '"b"' },
        timeoutSeconds: { from: '30', to: '60' },
      },
      errorPolicyChanged: true,
      changedFields: ['configuration', 'errorPolicy'],
    }))

    expect(summary).toBe('2 configs, error policy')
  })

  it('does not say configs in the plural for one of them', () => {
    expect(summariseNodeChanges(node({ configChanges: { Url: { from: '"a"', to: '"b"' } }, changedFields: ['configuration'] })))
      .toBe('1 config')
  })
})

describe('summariseCanvasChanges', () => {
  it('names a node-order change', () => {
    expect(summariseCanvasChanges(canvas({ changedFields: ['nodes'] }))).toBe('node order')
  })

  it('names an edge-order change and output-mapping change together', () => {
    expect(summariseCanvasChanges(canvas({ changedFields: ['edges', 'outputMappings'] }))).toBe('edge order, output mappings')
  })

  it('falls back to the raw key for a field the label table does not name', () => {
    expect(summariseCanvasChanges(canvas({ changedFields: ['somethingNew'] }))).toBe('somethingNew')
  })
})

describe('WorkflowDiffView', () => {
  const WORKFLOW_ID = 'wf-0001-0000-0000-000000000000'

  const version = (versionNumber: number, overrides: Partial<WorkflowVersionResponse> = {}): WorkflowVersionResponse => ({
    id: `v${versionNumber}`,
    workflowId: WORKFLOW_ID,
    versionNumber,
    definitionJson: JSON.stringify({ nodes: [], edges: [] }),
    inputParametersJson: '[]',
    outputParametersJson: '[]',
    createdByUserId: '11111111-0000-0000-0000-000000000001',
    createdAtUtc: '2026-05-30T10:00:00Z',
    changeMessage: null,
    isPublished: versionNumber === 1,
    publishedAtUtc: versionNumber === 1 ? '2026-05-30T10:00:00Z' : null,
    ...overrides,
  })

  const emptyDiff: WorkflowDiffResponse = {
    addedNodes: [],
    removedNodes: [],
    modifiedNodes: [],
    addedEdges: [],
    removedEdges: [],
    parameterChanges: { added: [], removed: [], modified: [] },
    modifiedCanvases: [],
    outputParameterChanges: { added: [], removed: [], modified: [] },
  }

  afterEach(() => {
    vi.restoreAllMocks()
    queryClient.clear()
  })

  function mockVersions() {
    vi.spyOn(api.workflows, 'getVersion').mockImplementation((_id, versionNumber) => Promise.resolve(version(versionNumber)))
  }

  it('says why a side it cannot draw is empty, on that side only', async () => {
    const undrawable = JSON.stringify({ nodes: [{ id: 'n1', blockTypeId: 'Delay', configuration: {} }], edges: [] })
    vi.spyOn(api.workflows, 'getVersion').mockImplementation((_id, versionNumber) =>
      Promise.resolve(version(versionNumber, versionNumber === 1 ? { definitionJson: undrawable } : {})))
    vi.spyOn(api.workflows, 'diffVersions').mockResolvedValue(emptyDiff)

    render(<WorkflowDiffView workflowId={WORKFLOW_ID} versionA={1} versionB={2} blockTypes={[]} isOpen onClose={vi.fn()} />)

    const faults = await screen.findAllByTestId('loaded-document-fault')
    expect(faults).toHaveLength(1)
    expect(faults[0]).toHaveTextContent(/cannot be read: a node with no 'position' \(rule L7/)
  })

  it('says "No structural changes detected" when every diff member is empty', async () => {
    mockVersions()
    vi.spyOn(api.workflows, 'diffVersions').mockResolvedValue(emptyDiff)

    render(<WorkflowDiffView workflowId={WORKFLOW_ID} versionA={1} versionB={2} blockTypes={[]} isOpen onClose={vi.fn()} />)

    expect(await screen.findByText('No structural changes detected.')).toBeInTheDocument()
  })

  it('does not say "no changes" when only a canvas is modified (order/output mappings)', async () => {
    mockVersions()
    vi.spyOn(api.workflows, 'diffVersions').mockResolvedValue({
      ...emptyDiff,
      modifiedCanvases: [canvas({ changedFields: ['outputMappings'] })],
    })

    render(<WorkflowDiffView workflowId={WORKFLOW_ID} versionA={1} versionB={2} blockTypes={[]} isOpen onClose={vi.fn()} />)

    await screen.findByText('Canvas changed: the main canvas')
    expect(screen.queryByText('No structural changes detected.')).toBeNull()
  })

  it('does not say "no changes" when only an output parameter was added', async () => {
    mockVersions()
    vi.spyOn(api.workflows, 'diffVersions').mockResolvedValue({
      ...emptyDiff,
      outputParameterChanges: { added: ['Result'], removed: [], modified: [] },
    })

    render(<WorkflowDiffView workflowId={WORKFLOW_ID} versionA={1} versionB={2} blockTypes={[]} isOpen onClose={vi.fn()} />)

    expect(await screen.findByText('Output parameters changed')).toBeInTheDocument()
    expect(screen.queryByText('No structural changes detected.')).toBeNull()
  })

  it('does not say "no changes" when only an output parameter was removed', async () => {
    mockVersions()
    vi.spyOn(api.workflows, 'diffVersions').mockResolvedValue({
      ...emptyDiff,
      outputParameterChanges: { added: [], removed: ['Result'], modified: [] },
    })

    render(<WorkflowDiffView workflowId={WORKFLOW_ID} versionA={1} versionB={2} blockTypes={[]} isOpen onClose={vi.fn()} />)

    expect(await screen.findByText('Output parameters changed')).toBeInTheDocument()
    expect(screen.queryByText('No structural changes detected.')).toBeNull()
  })

  it('does not say "no changes" when only an output parameter was modified', async () => {
    mockVersions()
    vi.spyOn(api.workflows, 'diffVersions').mockResolvedValue({
      ...emptyDiff,
      outputParameterChanges: { added: [], removed: [], modified: ['Result'] },
    })

    render(<WorkflowDiffView workflowId={WORKFLOW_ID} versionA={1} versionB={2} blockTypes={[]} isOpen onClose={vi.fn()} />)

    expect(await screen.findByText('Output parameters changed')).toBeInTheDocument()
    expect(screen.queryByText('No structural changes detected.')).toBeNull()
  })

  it('counts each kind of output parameter change on its own, not one count for all three', async () => {
    mockVersions()
    vi.spyOn(api.workflows, 'diffVersions').mockResolvedValue({
      ...emptyDiff,
      outputParameterChanges: { added: ['A'], removed: ['B', 'C'], modified: ['D', 'E', 'F'] },
    })

    render(<WorkflowDiffView workflowId={WORKFLOW_ID} versionA={1} versionB={2} blockTypes={[]} isOpen onClose={vi.fn()} />)

    expect(await screen.findByText('Added: 1, Removed: 2, Modified: 3')).toBeInTheDocument()
  })

  it('names the sub-canvas an added or removed node lives on', async () => {
    mockVersions()
    vi.spyOn(api.workflows, 'diffVersions').mockResolvedValue({
      ...emptyDiff,
      addedNodes: [{ id: 'a1', blockTypeId: 'Log', name: '', canvasPath: [{ nodeId: 'container-1', subCanvas: 'Then' }] }],
      removedNodes: [{ id: 'r1', blockTypeId: 'Delay', name: '', canvasPath: [{ nodeId: 'container-1', subCanvas: 'Else' }] }],
    })

    render(<WorkflowDiffView workflowId={WORKFLOW_ID} versionA={1} versionB={2} blockTypes={[]} isOpen onClose={vi.fn()} />)

    expect(await screen.findByText('Log — Then of container-1')).toBeInTheDocument()
    expect(screen.getByText('Delay — Else of container-1')).toBeInTheDocument()
  })

  it('shows why a canvas changed, not just that it did', async () => {
    mockVersions()
    vi.spyOn(api.workflows, 'diffVersions').mockResolvedValue({
      ...emptyDiff,
      modifiedCanvases: [canvas({ changedFields: ['nodes', 'outputMappings'] })],
    })

    render(<WorkflowDiffView workflowId={WORKFLOW_ID} versionA={1} versionB={2} blockTypes={[]} isOpen onClose={vi.fn()} />)

    expect(await screen.findByText('node order, output mappings')).toBeInTheDocument()
  })

  it('gives two modified nodes sharing an id across canvases distinct React keys, not a duplicate-key warning', async () => {
    mockVersions()
    const errorSpy = vi.spyOn(console, 'error').mockImplementation(() => {})
    vi.spyOn(api.workflows, 'diffVersions').mockResolvedValue({
      ...emptyDiff,
      modifiedNodes: [
        node({ id: 'n1', canvasPath: [] }),
        node({ id: 'n1', canvasPath: [{ nodeId: 'container-1', subCanvas: 'Then' }] }),
      ],
    })

    render(<WorkflowDiffView workflowId={WORKFLOW_ID} versionA={1} versionB={2} blockTypes={[]} isOpen onClose={vi.fn()} />)

    await waitFor(() => expect(screen.getAllByText("Modified: n1")).toHaveLength(2))
    expect(errorSpy.mock.calls.some((call) => String(call[0]).includes('same key'))).toBe(false)
  })

  it('shows both a root node and a sub-canvas node that happen to share an id as distinct entries', async () => {
    mockVersions()
    vi.spyOn(api.workflows, 'diffVersions').mockResolvedValue({
      ...emptyDiff,
      modifiedNodes: [
        node({ id: 'n1', canvasPath: [], changedFields: ['blockTypeId'] }),
        node({ id: 'n1', canvasPath: [{ nodeId: 'container-1', subCanvas: 'Then' }], changedFields: ['configuration'], configChanges: { Url: { from: '"a"', to: '"b"' } } }),
      ],
    })

    render(<WorkflowDiffView workflowId={WORKFLOW_ID} versionA={1} versionB={2} blockTypes={[]} isOpen onClose={vi.fn()} />)

    await waitFor(() => {
      expect(screen.getAllByText("Modified: n1")).toHaveLength(2)
    })
    expect(screen.getByText('block type')).toBeInTheDocument()
    expect(screen.getByText('1 config — Then of container-1')).toBeInTheDocument()
  })

  it('counts a rewired edge as one connection added and one removed', async () => {
    mockVersions()
    vi.spyOn(api.workflows, 'diffVersions').mockResolvedValue({
      ...emptyDiff,
      addedEdges: [{ id: 'e1', sourceNodeId: 'n1', targetNodeId: 'n2', mappingsJson: '[]', canvasPath: [] }],
      removedEdges: [{ id: 'e1', sourceNodeId: 'n1', targetNodeId: 'n3', mappingsJson: '[]', canvasPath: [] }],
    })

    render(<WorkflowDiffView workflowId={WORKFLOW_ID} versionA={1} versionB={2} blockTypes={[]} isOpen onClose={vi.fn()} />)

    expect(await screen.findByText('1 connection added')).toBeInTheDocument()
    expect(screen.getByText('1 connection removed')).toBeInTheDocument()
  })
})

describe('WorkflowDiffView — naming blocks', () => {
  const blockTypes = [
    { blockTypeId: 'Delay', displayName: 'Delay', inputs: [], outputs: [], subCanvasNames: [] },
    { blockTypeId: 'ForLoop', displayName: 'For Loop', inputs: [], outputs: [], subCanvasNames: ['Body'] },
  ] as never
  const placed = (id: string, blockTypeId: string, extra: object = {}) =>
    ({ id, blockTypeId, position: { x: 0, y: 0 }, configuration: {}, ...extra })
  const definitionJson = JSON.stringify({
    nodes: [
      placed('loop', 'ForLoop', {
        displayName: 'Every room',
        subCanvases: { Body: { nodes: [placed('inner', 'Delay', { displayName: 'Settle' })], edges: [] } },
      }),
      placed('plain', 'Delay'),
    ],
    edges: [],
  })
  const body = [{ nodeId: 'loop', subCanvas: 'Body' }]

  afterEach(() => {
    vi.restoreAllMocks()
    queryClient.clear()
  })

  it('shows names, and the type where there is none', async () => {
    vi.spyOn(api.workflows, 'getVersion').mockResolvedValue({
      definitionJson, inputParametersJson: '[]', outputParametersJson: '[]',
    } as WorkflowVersionResponse)
    vi.spyOn(api.workflows, 'diffVersions').mockResolvedValue({
      addedNodes: [{ id: 'plain', blockTypeId: 'Delay', name: '', canvasPath: [] }],
      removedNodes: [{ id: 'inner', blockTypeId: 'Delay', name: 'Settle', canvasPath: body }],
      modifiedNodes: [node({ id: 'inner', canvasPath: body }), node({ id: 'plain' })],
      addedEdges: [],
      removedEdges: [],
      parameterChanges: { added: [], removed: [], modified: [] },
      modifiedCanvases: [canvas({ canvasPath: body, changedFields: ['nodes'] })],
      outputParameterChanges: { added: [], removed: [], modified: [] },
    })

    render(<WorkflowDiffView workflowId="wf" versionA={1} versionB={2} blockTypes={blockTypes} isOpen onClose={vi.fn()} />)

    expect(await screen.findByText('Added: Delay')).toBeInTheDocument()
    expect(screen.getByText('Removed: Settle')).toBeInTheDocument()
    expect(screen.getByText('Modified: Settle')).toBeInTheDocument()
    expect(screen.getByText('Modified: Delay')).toBeInTheDocument()
    expect(screen.getByText('Canvas changed: Body of Every room')).toBeInTheDocument()
  })
})
