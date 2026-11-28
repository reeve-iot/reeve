import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { usePortTypes } from '@reeve-iot/workflow-core'
import { render } from '../../../../test/render'
import { server } from '../../../../test/server'
import { SERVED_PORT_TYPE_VOCABULARY } from '../../../../test/portTypeVocabulary'
import { queryClient, tearDownSessionState } from '../../../../lib/queryClient'
import { PortTypeVocabularyGate } from './PortTypeVocabularyGate'
import { portTypeVocabularyQuery } from './portTypes'
import {
  currentWorkflowEditorSession, resetWorkflowEditorStore, useWorkflowEditorStore,
} from '../store/workflowEditorStore'

const VOCABULARY_URL = '/api/workflows/port-types'

function EditorProbe() {
  const portTypes = usePortTypes()
  const nodes = useWorkflowEditorStore((s) => s.nodes)
  return (
    <div data-testid="editor-probe">
      {portTypes.has('Scene') ? 'knows Scene' : 'no Scene'}, {nodes.length} nodes
    </div>
  )
}

function serveVocabulary(answer: (read: number) => Response | Promise<Response>) {
  let reads = 0
  server.use(http.get(VOCABULARY_URL, () => answer(++reads)))
  return () => reads
}

const renderGate = () =>
  render(
    <PortTypeVocabularyGate>
      <EditorProbe />
    </PortTypeVocabularyGate>,
  )

describe('PortTypeVocabularyGate', () => {
  beforeEach(() => {
    resetWorkflowEditorStore()
    queryClient.removeQueries({ queryKey: portTypeVocabularyQuery.queryKey })
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('renders no editor before the vocabulary is read, then one seeded from what the server served', async () => {
    let release: () => void = () => {}
    const held = new Promise<void>((resolve) => { release = resolve })
    const withoutScene = { ...SERVED_PORT_TYPE_VOCABULARY, types: SERVED_PORT_TYPE_VOCABULARY.types.filter((t) => t.name !== 'Scene') }
    serveVocabulary(async () => {
      await held
      return HttpResponse.json(withoutScene)
    })

    renderGate()

    expect(await screen.findByTestId('workflow-editor-vocabulary-loading')).toBeInTheDocument()
    expect(screen.queryByTestId('editor-probe')).toBeNull()
    expect(() => currentWorkflowEditorSession()).toThrow()

    release()

    expect(await screen.findByTestId('editor-probe')).toHaveTextContent('no Scene, 0 nodes')
    expect(currentWorkflowEditorSession().portTypes.has('Scene')).toBe(false)
  })

  it('says the editor is unavailable when the read fails, and a retry reads again', async () => {
    const user = setupUser()
    const reads = serveVocabulary((read) =>
      read === 1
        ? HttpResponse.json({ title: 'Service Unavailable', status: 503, detail: 'The compiler is warming up.' }, { status: 503 })
        : HttpResponse.json(SERVED_PORT_TYPE_VOCABULARY),
    )

    renderGate()

    const unavailable = await screen.findByTestId('workflow-editor-unavailable')
    expect(unavailable).toHaveTextContent('The workflow editor is unavailable')
    expect(unavailable).toHaveTextContent('The compiler is warming up.')
    expect(screen.queryByTestId('editor-probe')).toBeNull()

    await user.click(screen.getByRole('button', { name: 'Retry' }))

    expect(await screen.findByTestId('editor-probe')).toHaveTextContent('knows Scene')
    expect(reads()).toBe(2)
  })

  it('refuses a malformed vocabulary, naming what is wrong, and opens no editor', async () => {
    serveVocabulary(() => HttpResponse.json({ types: [{ name: 'Device', widensTo: [] }] }))

    renderGate()

    const unavailable = await screen.findByTestId('workflow-editor-unavailable')
    expect(unavailable).toHaveTextContent('malformed')
    expect(unavailable).toHaveTextContent('aliases')
    expect(screen.queryByTestId('editor-probe')).toBeNull()
    expect(() => currentWorkflowEditorSession()).toThrow()
  })

  it('refuses a vocabulary the registry cannot hold, with the registry’s reason', async () => {
    const twice = {
      ...SERVED_PORT_TYPE_VOCABULARY,
      types: [...SERVED_PORT_TYPE_VOCABULARY.types, { name: 'Room', owner: 'host', aliases: [], widensTo: [], implements: [], literal: null }],
    }
    serveVocabulary(() => HttpResponse.json(twice))

    renderGate()

    expect(await screen.findByTestId('workflow-editor-unavailable')).toHaveTextContent("Duplicate port type 'Room'")
    expect(screen.queryByTestId('editor-probe')).toBeNull()
  })

  it('keeps the open editor, canvas and all, when the vocabulary is read again', async () => {
    const reads = serveVocabulary(() => HttpResponse.json(SERVED_PORT_TYPE_VOCABULARY))
    renderGate()
    await screen.findByTestId('editor-probe')
    const opened = currentWorkflowEditorSession()
    opened.store.setState({ nodes: [{ id: 'n', blockTypeId: 'Delay', position: { x: 0, y: 0 }, configuration: {} }] })

    await queryClient.invalidateQueries({ queryKey: portTypeVocabularyQuery.queryKey })

    await waitFor(() => expect(reads()).toBe(2))
    expect(currentWorkflowEditorSession()).toBe(opened)
    expect(screen.getByTestId('editor-probe')).toHaveTextContent('1 nodes')
  })

  it('reads the vocabulary again for the next principal, whose editor starts empty', async () => {
    const reads = serveVocabulary(() => HttpResponse.json(SERVED_PORT_TYPE_VOCABULARY))
    const first = renderGate()
    await screen.findByTestId('editor-probe')
    const outgoing = currentWorkflowEditorSession()
    outgoing.store.setState({ nodes: [{ id: 'n', blockTypeId: 'Delay', position: { x: 0, y: 0 }, configuration: {} }] })

    tearDownSessionState()
    first.unmount()
    renderGate()

    expect(await screen.findByTestId('editor-probe')).toHaveTextContent('0 nodes')
    expect(reads()).toBe(2)
    expect(currentWorkflowEditorSession()).not.toBe(outgoing)
  })

  it('opens from the kept vocabulary, with no second read, after every canvas is unmounted past the cache’s lifetime', async () => {
    const reads = serveVocabulary((read) =>
      read === 1
        ? HttpResponse.json(SERVED_PORT_TYPE_VOCABULARY)
        : HttpResponse.json({ title: 'Service Unavailable', status: 503, detail: 'The compiler is warming up.' }, { status: 503 }),
    )
    const gate = renderGate()
    await screen.findByTestId('editor-probe')

    const defaultGcTime = queryClient.getDefaultOptions().queries?.gcTime ?? 0
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
    gate.unmount()
    await vi.advanceTimersByTimeAsync(defaultGcTime + 1_000)
    vi.useRealTimers()

    renderGate()

    expect(await screen.findByTestId('editor-probe')).toHaveTextContent('knows Scene')
    expect(reads()).toBe(1)
  })

  it('offers the way back while the vocabulary is being read', async () => {
    const user = setupUser()
    const onClose = vi.fn()
    let release: () => void = () => {}
    const held = new Promise<void>((resolve) => { release = resolve })
    serveVocabulary(async () => {
      await held
      return HttpResponse.json(SERVED_PORT_TYPE_VOCABULARY)
    })

    render(
      <PortTypeVocabularyGate onClose={onClose}>
        <EditorProbe />
      </PortTypeVocabularyGate>,
    )

    await screen.findByTestId('workflow-editor-vocabulary-loading')
    await user.click(screen.getByTestId('workflow-editor-close'))

    expect(onClose).toHaveBeenCalledTimes(1)
    release()
    expect(await screen.findByTestId('editor-probe')).toBeInTheDocument()
  })

  it('offers the way back when the vocabulary cannot be read', async () => {
    const user = setupUser()
    const onClose = vi.fn()
    serveVocabulary(() => HttpResponse.json({ title: 'Service Unavailable', status: 503, detail: 'The compiler is warming up.' }, { status: 503 }))

    render(
      <PortTypeVocabularyGate onClose={onClose}>
        <EditorProbe />
      </PortTypeVocabularyGate>,
    )

    await screen.findByTestId('workflow-editor-unavailable')
    await user.click(screen.getByTestId('workflow-editor-close'))

    expect(onClose).toHaveBeenCalledTimes(1)
  })
})
