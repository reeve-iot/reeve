import { cleanup, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { ConfigFlowDialog } from '../ConfigFlowDialog'

afterEach(() => cleanup())

describe('ConfigFlowDialog — restarting a plain config flow', () => {
  it('starts a new flow on Try again after the start request failed', async () => {
    let starts = 0
    server.use(
      http.post('/api/plugins/config-flow/start', () => {
        starts++
        if (starts === 1) return HttpResponse.json({ title: 'Boom', status: 500, detail: 'Start failed.' }, { status: 500 })
        return HttpResponse.json({
          flowId: 'flow-2',
          step: {
            id: 'step1',
            title: 'Step 1',
            description: null,
            mode: 'Form',
            fields: [
              { name: 'username', label: 'Username', type: 'Text', required: true, sensitive: false, defaultValue: null, description: null },
            ],
            oAuthAuthorizationUrl: null,
            pollIntervalMs: null,
            allowBack: false,
          },
        })
      }),
    )

    render(
      <ConfigFlowDialog open pluginTypeId="stub" pluginDisplayName="Stub" onClose={vi.fn()} onComplete={vi.fn()} />,
    )

    await userEvent.click(await screen.findByRole('button', { name: /try again/i }))

    expect(await screen.findByLabelText(/Username/i)).toBeInTheDocument()
    expect(starts).toBe(2)
  })

  it('aborts a flow whose start is still in flight when the dialog unmounts', async () => {
    const aborted: string[] = []
    let started = false
    let release: () => void = () => {}
    const gate = new Promise<void>((resolve) => {
      release = resolve
    })
    server.use(
      http.post('/api/plugins/config-flow/start', async () => {
        started = true
        await gate
        return HttpResponse.json({
          flowId: 'late-flow',
          step: { id: 's', title: 'S', description: null, mode: 'Form', fields: [], oAuthAuthorizationUrl: null, pollIntervalMs: null, allowBack: false },
        })
      }),
      http.post('/api/plugins/config-flow/:flowId/abort', ({ params }) => {
        aborted.push(String(params.flowId))
        return new HttpResponse(null, { status: 204 })
      }),
    )

    const { unmount } = render(
      <ConfigFlowDialog open pluginTypeId="stub" pluginDisplayName="Stub" onClose={vi.fn()} onComplete={vi.fn()} />,
    )
    await waitFor(() => expect(started).toBe(true))
    unmount()
    release()

    await waitFor(() => expect(aborted).toEqual(['late-flow']))
  })
})
