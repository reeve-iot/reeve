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

function startResponse() {
  return {
    flowId: 'test-flow-id',
    step: {
      id: 'step1',
      title: 'Step 1',
      description: null,
      mode: 'Form' as const,
      fields: [
        {
          name: 'username',
          label: 'Username',
          type: 'Text',
          required: true,
          sensitive: false,
          defaultValue: null,
          description: null,
        },
      ],
      oAuthAuthorizationUrl: null,
      pollIntervalMs: null,
      allowBack: false,
    },
  }
}

afterEach(() => cleanup())

describe('ConfigFlowDialog — arbitrary message + errorCode', () => {
  beforeEach(() => {
    server.use(
      http.post('/api/plugins/config-flow/start', () => HttpResponse.json(startResponse())),
    )
  })

  it('reaches expired state when detail text is "vanished" but errorCode is CONFIG_FLOW_EXPIRED', async () => {
    server.use(
      http.post('/api/plugins/config-flow/:flowId/submit', () =>
        HttpResponse.json(
          {
            title: 'Action blocked',
            status: 410,
            detail: 'vanished',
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
    await user.click(screen.getByRole('button', { name: /^next$/i }))

    await waitFor(() => {
      expect(screen.getByText(/Your setup session has expired/i)).toBeInTheDocument()
    })

    expect(screen.queryByText(/vanished/i)).not.toBeInTheDocument()
  })
})

describe('ConfigFlowDialog — wrong errorCode value', () => {
  beforeEach(() => {
    server.use(
      http.post('/api/plugins/config-flow/start', () => HttpResponse.json(startResponse())),
    )
  })

  it('falls through to generic error when errorCode is a different value (not CONFIG_FLOW_EXPIRED)', async () => {
    server.use(
      http.post('/api/plugins/config-flow/:flowId/submit', () =>
        HttpResponse.json(
          {
            title: 'Action blocked',
            status: 410,
            detail: 'This operation is not available right now.',
            errorCode: 'SOME_OTHER_ERROR_CODE',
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
    await user.click(screen.getByRole('button', { name: /^next$/i }))

    await waitFor(() => {
      expect(screen.getByText(/This operation is not available right now/i)).toBeInTheDocument()
    })
    expect(screen.queryByText(/Your setup session has expired/i)).not.toBeInTheDocument()
  })
})
