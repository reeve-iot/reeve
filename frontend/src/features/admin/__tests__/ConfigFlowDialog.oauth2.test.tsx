import { act, cleanup, render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { ConfigFlowDialog } from '../ConfigFlowDialog'
import { theme } from '../../../lib/theme'
import { server } from '../../../test/server'

const INSTANCE_ID = '17aa03e6-018b-4af2-ac73-72cacd1c894d'

function oauth2StartResponse() {
  return {
    flowId: 'oauth-flow',
    step: {
      id: 'connect',
      title: 'Connect your account',
      description: null,
      mode: 'OAuth2',
      fields: null,
      oAuthAuthorizationUrl: 'https://accounts.example.com/authorize?state=s1',
      pollIntervalMs: null,
      allowBack: false,
    },
  }
}

describe('ConfigFlowDialog — host-owned OAuth2 step', () => {
  let originalOpen: typeof window.open
  let submits: unknown[]

  beforeEach(() => {
    originalOpen = window.open
    window.open = vi.fn().mockReturnValue({ close: vi.fn(), closed: false } as unknown as Window)
    submits = []
    server.use(
      http.post('/api/plugins/config-flow/start', () => HttpResponse.json(oauth2StartResponse())),
      http.post('/api/plugins/config-flow/:flowId/submit', async ({ request, params }) => {
        submits.push({ flowId: params.flowId, body: await request.json() })
        return HttpResponse.json({ done: true, pluginInstanceId: INSTANCE_ID })
      }),
    )
  })

  afterEach(() => {
    window.open = originalOpen
    cleanup()
  })

  it('renders the step and finishes the flow when the callback page reports completion', async () => {
    const user = setupUser()
    const onComplete = vi.fn()
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
    render(
      <ThemeProvider theme={theme}>
        <QueryClientProvider client={qc}>
          <MemoryRouter>
            <ConfigFlowDialog open pluginTypeId="spotify" pluginDisplayName="Spotify" onClose={vi.fn()} onComplete={onComplete} />
          </MemoryRouter>
        </QueryClientProvider>
      </ThemeProvider>,
    )

    await user.click(await screen.findByRole('button', { name: /^authorize$/i }))
    expect(screen.queryByText(/unknown step mode/i)).toBeNull()
    expect(window.open).toHaveBeenCalledWith('https://accounts.example.com/authorize?state=s1', 'reeve_oauth', expect.any(String))

    act(() => {
      window.dispatchEvent(
        new MessageEvent('message', {
          data: { type: 'oauth-complete', flowId: 'oauth-flow', stepId: 'connect' },
          origin: window.location.origin,
        }),
      )
    })

    await waitFor(() => expect(onComplete).toHaveBeenCalledWith(INSTANCE_ID))
    expect(submits).toEqual([{ flowId: 'oauth-flow', body: { stepId: 'connect', answers: {} } }])
  })
})
