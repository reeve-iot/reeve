import { cleanup, fireEvent, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it } from 'vitest'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { buildPluginInstance } from '../../../test/fixtures'
import { InstanceActionButtons } from '../InstanceActionButtons'

const INSTANCE_ID = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'

function formStep(id: string, title: string) {
  return {
    id,
    title,
    description: null,
    mode: 'Form' as const,
    fields: [
      { name: 'Code', label: 'Setup code', type: 'Text', required: true, sensitive: false, defaultValue: null, description: null },
    ],
    oAuthAuthorizationUrl: null,
    pollIntervalMs: null,
    allowBack: false,
  }
}

const instance = buildPluginInstance({
  id: INSTANCE_ID,
  pluginTypeId: 'matter',
  pluginDisplayName: 'Matter',
  instanceActions: [
    { kind: 'Flow', label: 'Commission a device', actionId: 'commission', supportedDeviceTypes: [] },
  ],
})

afterEach(() => cleanup())

describe('InstanceActionButtons — action flow dialog', () => {
  it('titles the dialog with the action label, never the flow id', async () => {
    server.use(
      http.post(`/api/plugins/${INSTANCE_ID}/actions/commission/start`, () =>
        HttpResponse.json({ flowId: 'flow-1', step: formStep('enter-code', 'Enter the code') }),
      ),
    )
    render(<InstanceActionButtons instance={instance} />)

    await userEvent.click(screen.getByRole('button', { name: 'Commission a device' }))

    const heading = await screen.findByRole('heading', { name: 'Commission a device' })
    expect(heading).toBeInTheDocument()
    expect(screen.queryByText(/commission — Setup/i)).not.toBeInTheDocument()
  })

  it('starts a new flow on Try again after an error and submits only to the new flow', async () => {
    const started: string[] = []
    const submittedTo: string[] = []
    server.use(
      http.post(`/api/plugins/${INSTANCE_ID}/actions/commission/start`, () => {
        const flowId = `flow-${started.length + 1}`
        started.push(flowId)
        return HttpResponse.json({ flowId, step: formStep(`enter-code-${flowId}`, `Enter the code (${flowId})`) })
      }),
      http.post('/api/plugins/config-flow/:flowId/submit', ({ params }) => {
        submittedTo.push(String(params.flowId))
        return HttpResponse.json({ error: true, message: `Rejected by ${String(params.flowId)}.` })
      }),
    )
    render(<InstanceActionButtons instance={instance} />)

    await userEvent.click(screen.getByRole('button', { name: 'Commission a device' }))
    await userEvent.type(await screen.findByLabelText(/Setup code/i), 'wrong')
    await userEvent.click(screen.getByRole('button', { name: /^next$/i }))
    expect(await screen.findByText('Rejected by flow-1.')).toBeInTheDocument()

    await userEvent.click(screen.getByRole('button', { name: /try again/i }))

    expect(await screen.findByText('Enter the code (flow-2)')).toBeInTheDocument()
    await userEvent.type(await screen.findByLabelText(/Setup code/i), 'again')
    await userEvent.click(screen.getByRole('button', { name: /^next$/i }))
    expect(await screen.findByText('Rejected by flow-2.')).toBeInTheDocument()
    expect(started).toEqual(['flow-1', 'flow-2'])
    expect(submittedTo).toEqual(['flow-1', 'flow-2'])
  })

  it('aborts the old flow on Try again when the submit threw, since the server may still hold it', async () => {
    const aborted: string[] = []
    let starts = 0
    server.use(
      http.post(`/api/plugins/${INSTANCE_ID}/actions/commission/start`, () => {
        const flowId = `flow-${++starts}`
        return HttpResponse.json({ flowId, step: formStep(`enter-code-${flowId}`, `Enter the code (${flowId})`) })
      }),
      http.post('/api/plugins/config-flow/:flowId/submit', () =>
        HttpResponse.json({ title: 'Bad gateway', status: 502, detail: 'Upstream went away.' }, { status: 502 }),
      ),
      http.post('/api/plugins/config-flow/:flowId/abort', ({ params }) => {
        aborted.push(String(params.flowId))
        return new HttpResponse(null, { status: 204 })
      }),
    )
    render(<InstanceActionButtons instance={instance} />)

    await userEvent.click(screen.getByRole('button', { name: 'Commission a device' }))
    await userEvent.type(await screen.findByLabelText(/Setup code/i), 'x')
    await userEvent.click(screen.getByRole('button', { name: /^next$/i }))
    await userEvent.click(await screen.findByRole('button', { name: /try again/i }))

    expect(await screen.findByText('Enter the code (flow-2)')).toBeInTheDocument()
    await waitFor(() => expect(aborted).toEqual(['flow-1']))
  })

  it('does not abort the old flow after a body-level error, which the server already deleted', async () => {
    const aborted: string[] = []
    let starts = 0
    server.use(
      http.post(`/api/plugins/${INSTANCE_ID}/actions/commission/start`, () => {
        const flowId = `flow-${++starts}`
        return HttpResponse.json({ flowId, step: formStep(`enter-code-${flowId}`, `Enter the code (${flowId})`) })
      }),
      http.post('/api/plugins/config-flow/:flowId/submit', () =>
        HttpResponse.json({ error: true, message: 'The code was rejected.' }),
      ),
      http.post('/api/plugins/config-flow/:flowId/abort', ({ params }) => {
        aborted.push(String(params.flowId))
        return new HttpResponse(null, { status: 204 })
      }),
    )
    render(<InstanceActionButtons instance={instance} />)

    await userEvent.click(screen.getByRole('button', { name: 'Commission a device' }))
    await userEvent.type(await screen.findByLabelText(/Setup code/i), 'x')
    await userEvent.click(screen.getByRole('button', { name: /^next$/i }))
    await userEvent.click(await screen.findByRole('button', { name: /try again/i }))

    expect(await screen.findByText('Enter the code (flow-2)')).toBeInTheDocument()
    expect(aborted).toEqual([])
  })

  it('aborts a restarted flow whose start finishes after the dialog was dismissed', async () => {
    const aborted: string[] = []
    let starts = 0
    let release: () => void = () => {}
    const gate = new Promise<void>((resolve) => {
      release = resolve
    })
    server.use(
      http.post(`/api/plugins/${INSTANCE_ID}/actions/commission/start`, async () => {
        const flowId = `flow-${++starts}`
        if (starts === 2) await gate
        return HttpResponse.json({ flowId, step: formStep(`enter-code-${flowId}`, `Enter the code (${flowId})`) })
      }),
      http.post('/api/plugins/config-flow/:flowId/submit', () =>
        HttpResponse.json({ error: true, message: 'The code was rejected.' }),
      ),
      http.post('/api/plugins/config-flow/:flowId/abort', ({ params }) => {
        aborted.push(String(params.flowId))
        return new HttpResponse(null, { status: 204 })
      }),
    )
    render(<InstanceActionButtons instance={instance} />)

    await userEvent.click(screen.getByRole('button', { name: 'Commission a device' }))
    await userEvent.type(await screen.findByLabelText(/Setup code/i), 'x')
    await userEvent.click(screen.getByRole('button', { name: /^next$/i }))
    await userEvent.click(await screen.findByRole('button', { name: /try again/i }))
    await waitFor(() => expect(starts).toBe(2))
    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' })
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    release()

    await waitFor(() => expect(aborted).toContain('flow-2'))
  })
})
