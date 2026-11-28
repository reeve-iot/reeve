import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { ConfigFlowDialog } from '../ConfigFlowDialog'
import { theme } from '../../../lib/theme'
import { server } from '../../../test/server'

function makeQueryClient() {
  return new QueryClient({
    defaultOptions: {
      queries: { retry: false },
      mutations: { retry: false },
    },
  })
}

function Wrapper({ children, queryClient: qc }: { children: React.ReactNode; queryClient: QueryClient }) {
  return (
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={qc}>
        <MemoryRouter>{children}</MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>
  )
}

function startResponseWithFormStep() {
  return {
    flowId: 'test-flow-id',
    step: {
      id: 'step1',
      title: 'Step 1',
      description: null,
      mode: 'Form' as const,
      fields: [
        { name: 'username', label: 'Username', type: 'Text', required: true, sensitive: false, defaultValue: null, description: null },
      ],
      oAuthAuthorizationUrl: null,
      pollIntervalMs: null,
      allowBack: false,
    },
  }
}

afterEach(() => cleanup())

describe('ConfigFlowDialog — structured expired error code', () => {
  beforeEach(() => {
    server.use(
      http.post('/api/plugins/config-flow/start', () => HttpResponse.json(startResponseWithFormStep())),
    )
  })

  it('switches to expired state when the 410 ProblemDetails carries errorCode=CONFIG_FLOW_EXPIRED (regardless of detail text)', async () => {
    server.use(
      http.post('/api/plugins/config-flow/:flowId/submit', () =>
        HttpResponse.json(
          {
            title: 'Action blocked',
            status: 410,
            detail: 'This flow is no longer available.',
            errorCode: 'CONFIG_FLOW_EXPIRED',
          },
          { status: 410 },
        ),
      ),
    )

    const user = setupUser()
    const qc = makeQueryClient()

    render(
      <Wrapper queryClient={qc}>
        <ConfigFlowDialog
          open={true}
          pluginTypeId="stub-config-flow"
          pluginDisplayName="Test Plugin"
          onClose={vi.fn()}
          onComplete={vi.fn()}
        />
      </Wrapper>,
    )

    const usernameInput = await screen.findByLabelText(/Username/i)
    await user.type(usernameInput, 'alice')

    const submitButton = screen.getByRole('button', { name: /^next$/i })
    await user.click(submitButton)

    await waitFor(() => {
      expect(screen.getByText(/Your setup session has expired/i)).toBeInTheDocument()
    })

    expect(screen.queryByText(/This flow is no longer available/i)).not.toBeInTheDocument()
  })

  it('falls through to generic error when the 410 response carries no structured errorCode', async () => {
    server.use(
      http.post('/api/plugins/config-flow/:flowId/submit', () =>
        HttpResponse.json(
          {
            title: 'Action blocked',
            status: 410,
            detail: 'Some other 410 reason that the UI does not recognise.',
          },
          { status: 410 },
        ),
      ),
    )

    const user = setupUser()
    const qc = makeQueryClient()

    render(
      <Wrapper queryClient={qc}>
        <ConfigFlowDialog
          open={true}
          pluginTypeId="stub-config-flow"
          pluginDisplayName="Test Plugin"
          onClose={vi.fn()}
          onComplete={vi.fn()}
        />
      </Wrapper>,
    )

    const usernameInput = await screen.findByLabelText(/Username/i)
    await user.type(usernameInput, 'alice')
    const submitButton = screen.getByRole('button', { name: /^next$/i })
    await user.click(submitButton)

    await waitFor(() => {
      expect(screen.getByText(/Some other 410 reason/i)).toBeInTheDocument()
    })
    expect(screen.queryByText(/Your setup session has expired/i)).not.toBeInTheDocument()
  })
})
