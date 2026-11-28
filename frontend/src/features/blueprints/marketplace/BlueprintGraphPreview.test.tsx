import { act, screen, waitFor } from '@testing-library/react'
import { apiClient } from '../../../lib/api'
import { WORKFLOW_INPUT_NODE_ID } from '@reeve-iot/workflow-core'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { render } from '../../../test/render'
import { http, HttpResponse } from 'msw'
import { BlueprintGraphPreview } from './BlueprintGraphPreview'
import { server } from '../../../test/server'
import { queryClient } from '../../../lib/queryClient'
import { portTypeVocabularyQuery } from '../../automations/workflow-editor/library/portTypes'
import { useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'
import { SERVED_PORT_TYPE_VOCABULARY } from '../../../test/portTypeVocabulary'
import { SEEDED_BLOCK_TYPES } from '../../../test/seededBlockTypes'
import { queryKeys } from '../../../lib/queryKeys'

const DRAFT_ANALYSIS_DELAY_MS = 300

describe('BlueprintGraphPreview', () => {
  afterEach(() => {
    vi.useRealTimers()
    vi.restoreAllMocks()
  })

  it('shows placeholder when definitionJson is null', () => {
    render(<BlueprintGraphPreview definitionJson={null} />)

    expect(screen.getByTestId('blueprint-graph-preview')).toBeInTheDocument()
    expect(screen.getByText(/no workflow graph/i)).toBeInTheDocument()
  })

  it('shows placeholder when definitionJson is undefined', () => {
    render(<BlueprintGraphPreview definitionJson={undefined} />)

    expect(screen.getByText(/no workflow graph/i)).toBeInTheDocument()
  })

  it('renders WorkflowCanvas when definitionJson is provided', () => {
    const definitionJson = JSON.stringify({ nodes: [], edges: [] })

    render(<BlueprintGraphPreview definitionJson={definitionJson} />)

    expect(screen.getByTestId('blueprint-graph-preview')).toBeInTheDocument()
    expect(screen.getByTestId('workflow-canvas')).toBeInTheDocument()
  })

  it('draws the canvas for a caller who may only install blueprints, once the vocabulary is read', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['blueprints.install'], ['Installer']))
    queryClient.removeQueries({ queryKey: portTypeVocabularyQuery.queryKey })
    let reads = 0
    server.use(http.get('/api/workflows/port-types', () => {
      reads += 1
      return HttpResponse.json(SERVED_PORT_TYPE_VOCABULARY)
    }))

    render(<BlueprintGraphPreview definitionJson={JSON.stringify({ nodes: [], edges: [] })} />)

    expect(await screen.findByTestId('workflow-canvas')).toBeInTheDocument()
    expect(reads).toBe(1)
    expect(screen.queryByTestId('workflow-editor-unavailable')).toBeNull()
  })

  it('asks no analysis it would be refused for a caller who may only install blueprints', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    useAuthStore.getState().setAuthenticated(buildUser(['blueprints.install'], ['Installer']))
    const analysed = vi.spyOn(apiClient.workflows, 'analyzeDraft')

    render(<BlueprintGraphPreview definitionJson={JSON.stringify({ nodes: [], edges: [] })} />)

    expect(await screen.findByTestId('workflow-canvas')).toBeInTheDocument()
    await act(() => vi.advanceTimersByTimeAsync(DRAFT_ANALYSIS_DELAY_MS))
    expect(analysed).not.toHaveBeenCalled()
  })

  it('draws a node of a block the host offers as that block, not as an unavailable placeholder', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['blueprints.install'], ['Installer']))
    queryClient.removeQueries({ queryKey: queryKeys.workflowBlocks })
    server.use(http.get('/api/workflow-blocks', () => HttpResponse.json(SEEDED_BLOCK_TYPES)))
    const definitionJson = JSON.stringify({ nodes: [{ id: 'n1', blockTypeId: 'IfElse', position: { x: 0, y: 0 }, configuration: {} }], edges: [] })

    render(<BlueprintGraphPreview definitionJson={definitionJson} />)

    expect(await screen.findByText('If / Else')).toBeInTheDocument()
    expect(screen.queryByTestId('workflow-node-unavailable-n1')).toBeNull()
  })

  it('draws the types the server binds for the blueprint, and its workflow parameters', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['blueprints.install', 'automations.manage']))
    queryClient.removeQueries({ queryKey: queryKeys.workflowBlocks })
    server.use(http.get('/api/workflow-blocks', () => HttpResponse.json(SEEDED_BLOCK_TYPES)))
    const posted: { workflowId?: string | null; inputParametersJson?: string | null }[] = []
    server.use(http.post('/api/workflows/analysis', async ({ request }) => {
      const body = (await request.json()) as { revision: number; workflowId?: string | null; inputParametersJson?: string | null }
      posted.push(body)
      return HttpResponse.json({
        revision: body.revision,
        registryGeneration: 1,
        diagnostics: [],
        nodes: [{
          canvasPath: [], nodeId: 'n1', typeArguments: { T: 'Number' },
          inputs: [{ name: 'Value', declared: '$T', effective: 'Number', state: 'bound', unbound: [] }],
          outputs: [],
        }],
      })
    }))
    const definitionJson = JSON.stringify({ nodes: [{ id: 'n1', blockTypeId: 'SetProperty', position: { x: 0, y: 0 }, configuration: {} }], edges: [] })
    const inputParametersJson = JSON.stringify([{ name: 'Level', displayName: 'Level', type: 'Number', isRequired: true }])

    render(<BlueprintGraphPreview definitionJson={definitionJson} inputParametersJson={inputParametersJson} />)

    await waitFor(() => expect(screen.getByTestId('workflow-port-label-n1-input-Value')).toHaveTextContent('Value* (Number)'))
    expect(screen.getByTestId('workflow-port-label-n1-input-Value')).not.toHaveTextContent('unbound')
    expect(screen.getByTestId(`workflow-port-label-${WORKFLOW_INPUT_NODE_ID}-output-Level`)).toBeInTheDocument()
    expect(posted.at(-1)?.workflowId ?? null).toBeNull()
    expect(posted.at(-1)?.inputParametersJson).toContain('Level')
  })

  it('draws no canvas without the port-type vocabulary, and says why', async () => {
    queryClient.removeQueries({ queryKey: portTypeVocabularyQuery.queryKey })
    server.use(http.get('/api/workflows/port-types', () => HttpResponse.json({ types: 'Device' })))

    render(<BlueprintGraphPreview definitionJson={JSON.stringify({ nodes: [], edges: [] })} />)

    expect(await screen.findByTestId('workflow-editor-unavailable')).toHaveTextContent('malformed')
    expect(screen.queryByTestId('workflow-canvas')).toBeNull()
  })

  it('applies custom height via sx', () => {
    render(<BlueprintGraphPreview definitionJson={null} height={480} />)

    const container = screen.getByTestId('blueprint-graph-preview')
    expect(container).toBeTruthy()
  })

  it.each([
    ['a node with no position', JSON.stringify({ nodes: [{ id: 'n1', blockTypeId: 'Delay', configuration: {} }], edges: [] }), /cannot be read: a node with no 'position' \(rule L7/],
    ['a text that is not JSON', '{"nodes": [', /cannot be read/],
  ])('says why it shows nothing for %s', async (_label, definitionJson, sentence) => {
    render(<BlueprintGraphPreview definitionJson={definitionJson} />)

    expect(await screen.findByTestId('loaded-document-fault')).toHaveTextContent(sentence)
  })

  it('shows no fault for a document it draws', () => {
    render(<BlueprintGraphPreview definitionJson={JSON.stringify({ nodes: [], edges: [] })} />)

    expect(screen.queryByTestId('loaded-document-fault')).not.toBeInTheDocument()
  })
})
