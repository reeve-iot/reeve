import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { ConfigFlowDialog } from './ConfigFlowDialog'
import { theme } from '../../lib/theme'
import { server } from '../../test/server'
import { apiClient } from '../../lib/api'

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
    flowId: 'consent-test-flow-id',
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

function doneResponse(pluginInstanceId = 'abcabcab-0000-4000-8000-000000000001') {
  return {
    done: true,
    pluginInstanceId,
    step: null,
    error: false,
    retry: false,
    poll: false,
    message: null,
    pollIntervalMs: null,
  }
}

afterEach(() => cleanup())

describe('ConfigFlowDialog — install-time consent step', () => {
  beforeEach(() => {
    server.use(
      http.post('/api/plugins/config-flow/start', () =>
        HttpResponse.json(startResponseWithFormStep()),
      ),
      http.post('/api/plugins/config-flow/:flowId/submit', () =>
        HttpResponse.json(doneResponse('abcabcab-0000-4000-8000-000000000001')),
      ),
    )
  })

  it('shows the consent body (perm-row-http.outbound) on the done screen and calls pluginPermissions.update on Grant & finish', async () => {
    const updateSpy = vi.spyOn(apiClient.pluginPermissions, 'update').mockResolvedValue({} as never)

    const user = setupUser()
    const qc = makeQueryClient()

    render(
      <Wrapper queryClient={qc}>
        <ConfigFlowDialog
          open={true}
          pluginTypeId="stub-consent-plugin"
          pluginDisplayName="Consent Plugin"
          onClose={vi.fn()}
          onComplete={vi.fn()}
          consent={{
            requestedPermissions: [{ code: 'http.outbound', required: false }],
            requestedDeviceTypes: [],
            requestedHosts: [],
          }}
        />
      </Wrapper>,
    )

    const usernameInput = await screen.findByLabelText(/Username/i)
    await user.type(usernameInput, 'testuser')

    const nextButton = screen.getByRole('button', { name: /^next$/i })
    await user.click(nextButton)

    expect(await screen.findByTestId('perm-row-http.outbound')).toBeInTheDocument()
    expect(screen.getByLabelText('permission http.outbound')).not.toBeChecked()
    await user.click(screen.getByLabelText('permission http.outbound'))

    const grantButton = screen.getByRole('button', { name: /grant & finish/i })
    expect(grantButton).toBeInTheDocument()

    await user.click(grantButton)

    await waitFor(() => {
      expect(updateSpy).toHaveBeenCalledWith(
        'stub-consent-plugin',
        expect.objectContaining({ grantedCodes: ['http.outbound'] }),
      )
    })

    updateSpy.mockRestore()
  })

  it('does NOT show consent when initialFlow is provided (options-flow/edit mode)', async () => {
    const user = setupUser()
    const qc = makeQueryClient()

    render(
      <Wrapper queryClient={qc}>
        <ConfigFlowDialog
          open={true}
          pluginTypeId="stub-consent-plugin"
          pluginDisplayName="Consent Plugin (edit)"
          onClose={vi.fn()}
          onComplete={vi.fn()}
          initialFlow={{
            flowId: 'options-flow-id',
            step: startResponseWithFormStep().step,
          }}
          consent={{
            requestedPermissions: [{ code: 'http.outbound', required: false }],
            requestedDeviceTypes: [],
            requestedHosts: [],
          }}
        />
      </Wrapper>,
    )

    const usernameInput = await screen.findByLabelText(/Username/i)
    await user.type(usernameInput, 'testuser')

    const nextButton = screen.getByRole('button', { name: /^next$/i })
    await user.click(nextButton)

    await waitFor(() => {
      expect(screen.getByText(/Plugin instance created successfully/i)).toBeInTheDocument()
    })

    expect(screen.queryByTestId('perm-row-http.outbound')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /grant & finish/i })).not.toBeInTheDocument()
  })

  it('shows the standard done screen (no consent) when consent prop is null', async () => {
    const user = setupUser()
    const qc = makeQueryClient()

    render(
      <Wrapper queryClient={qc}>
        <ConfigFlowDialog
          open={true}
          pluginTypeId="stub-consent-plugin"
          pluginDisplayName="Consent Plugin"
          onClose={vi.fn()}
          onComplete={vi.fn()}
          consent={null}
        />
      </Wrapper>,
    )

    const usernameInput = await screen.findByLabelText(/Username/i)
    await user.type(usernameInput, 'testuser')

    const nextButton = screen.getByRole('button', { name: /^next$/i })
    await user.click(nextButton)

    await waitFor(() => {
      expect(screen.getByText(/Plugin instance created successfully/i)).toBeInTheDocument()
    })

    expect(screen.queryByRole('button', { name: /grant & finish/i })).not.toBeInTheDocument()
  })
})
