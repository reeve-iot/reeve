import { cleanup, render, screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { ConfigFlowDialog } from '../ConfigFlowDialog'
import type { ConfigFlowStep } from '../../../contracts/generated/configFlow'
import { theme } from '../../../lib/theme'
import { server } from '../../../test/server'

function makeQueryClient() {
  return new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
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

const deviceStep: ConfigFlowStep = {
  id: 'device',
  title: 'Device',
  description: null,
  mode: 'Form',
  fields: [
    { name: 'host', label: 'Address', type: 'Text', required: true, sensitive: false, defaultValue: null, description: null },
    { name: 'port', label: 'Port', type: 'Integer', required: false, sensitive: false, defaultValue: null, description: null },
    { name: 'verify', label: 'Check the certificate', type: 'Boolean', required: false, sensitive: false, defaultValue: 'true', description: null },
    { name: 'password', label: 'Password', type: 'Password', required: true, sensitive: true, defaultValue: null, description: null },
  ],
  oAuthAuthorizationUrl: null,
  pollIntervalMs: null,
  allowBack: false,
}

const codeStep: ConfigFlowStep = {
  ...deviceStep,
  id: 'code',
  title: 'Enter the code',
  fields: [
    { name: 'code', label: 'Code', type: 'Text', required: true, sensitive: false, defaultValue: null, description: null },
  ],
  allowBack: true,
}

afterEach(() => cleanup())

describe('ConfigFlowDialog — going back to an answered step', () => {
  it('shows what was entered there, except the password', async () => {
    server.use(http.post('/api/plugins/config-flow/:flowId/submit', () => HttpResponse.json({ step: codeStep })))
    const user = setupUser()
    render(
      <Wrapper queryClient={makeQueryClient()}>
        <ConfigFlowDialog
          open={true}
          pluginTypeId="nas"
          pluginDisplayName="NAS"
          onClose={vi.fn()}
          onComplete={vi.fn()}
          initialFlow={{ flowId: 'flow-1', step: deviceStep }}
        />
      </Wrapper>,
    )

    await user.type(await screen.findByLabelText(/Address/), '192.0.2.20')
    await user.type(screen.getByLabelText(/Port/), '5001')
    await user.click(screen.getByLabelText(/Check the certificate/))
    await user.type(screen.getByLabelText(/Password/), 'secret')
    await user.click(screen.getByRole('button', { name: /^next$/i }))
    await screen.findByLabelText(/Code/)
    await user.click(screen.getByRole('button', { name: /^back$/i }))

    expect(await screen.findByLabelText(/Address/)).toHaveValue('192.0.2.20')
    expect(screen.getByLabelText(/Port/)).toHaveDisplayValue('5001')
    expect(screen.getByLabelText(/Check the certificate/)).not.toBeChecked()
    expect(screen.getByLabelText(/Password/)).toHaveValue('')
  })
})
