import { cleanup, render, screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { PluginInstallAnomalyModal } from '../PluginInstallAnomalyModal'
import { theme } from '../../../lib/theme'
import type { PluginUpdateAnomaly } from '../../../contracts/generated/plugins'


function makeQueryClient() {
  return new QueryClient({
    defaultOptions: {
      queries: { retry: false },
      mutations: { retry: false },
    },
  })
}

interface WrapperProps {
  children: React.ReactNode
  queryClient: QueryClient
}

function Wrapper({ children, queryClient: qc }: WrapperProps) {
  return (
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={qc}>
        <MemoryRouter>{children}</MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>
  )
}

const DLL_ANOMALY: PluginUpdateAnomaly = {
  code: 'dll_name_changed',
  severity: 'warning',
  previous: 'Old.dll',
  candidate: 'New.dll',
}

const SIGNING_KEY_ANOMALY: PluginUpdateAnomaly = {
  code: 'signing_key_changed',
  severity: 'critical',
  previous: 'KEYA',
  candidate: 'KEYB',
}

afterEach(() => cleanup())


describe('PluginInstallAnomalyModal — anomaly display', () => {
  it('renders human labels and previous→candidate values for each anomaly', () => {
    const qc = makeQueryClient()
    render(
      <Wrapper queryClient={qc}>
        <PluginInstallAnomalyModal
          open={true}
          anomalies={[DLL_ANOMALY, SIGNING_KEY_ANOMALY]}
          onConfirm={vi.fn()}
          onClose={vi.fn()}
        />
      </Wrapper>,
    )

    expect(screen.getByText(/DLL file name changed/i)).toBeDefined()
    expect(screen.getByText(/Signing key changed/i)).toBeDefined()

    const dllRow = screen.getByTestId('anomaly-dll_name_changed')
    expect(dllRow.textContent).toContain('Old.dll')
    expect(dllRow.textContent).toContain('New.dll')

    const keyRow = screen.getByTestId('anomaly-signing_key_changed')
    expect(keyRow.textContent).toContain('KEYA')
    expect(keyRow.textContent).toContain('KEYB')
  })
})

describe('PluginInstallAnomalyModal — confirmation gate', () => {
  it('Confirm button is disabled until the acknowledge checkbox is checked', () => {
    const qc = makeQueryClient()
    render(
      <Wrapper queryClient={qc}>
        <PluginInstallAnomalyModal
          open={true}
          anomalies={[DLL_ANOMALY]}
          onConfirm={vi.fn()}
          onClose={vi.fn()}
        />
      </Wrapper>,
    )

    const confirmButton = screen.getByTestId('anomaly-confirm')
    expect(confirmButton).toBeDisabled()
  })

  it('calls onConfirm with all anomaly codes after checking the checkbox and clicking Confirm', async () => {
    const user = setupUser()
    const onConfirm = vi.fn()
    const qc = makeQueryClient()

    render(
      <Wrapper queryClient={qc}>
        <PluginInstallAnomalyModal
          open={true}
          anomalies={[DLL_ANOMALY, SIGNING_KEY_ANOMALY]}
          onConfirm={onConfirm}
          onClose={vi.fn()}
        />
      </Wrapper>,
    )

    const confirmButton = screen.getByTestId('anomaly-confirm')
    expect(confirmButton).toBeDisabled()

    const checkbox = screen.getByTestId('anomaly-ack').querySelector('input[type="checkbox"]')
    expect(checkbox).not.toBeNull()
    await user.click(checkbox!)

    expect(confirmButton).not.toBeDisabled()
    await user.click(confirmButton)

    expect(onConfirm).toHaveBeenCalledOnce()
    expect(onConfirm).toHaveBeenCalledWith(['dll_name_changed', 'signing_key_changed'])
  })
})

describe('PluginInstallAnomalyModal — cancel', () => {
  it('calls onClose when Cancel is clicked', async () => {
    const user = setupUser()
    const onClose = vi.fn()
    const qc = makeQueryClient()

    render(
      <Wrapper queryClient={qc}>
        <PluginInstallAnomalyModal
          open={true}
          anomalies={[DLL_ANOMALY]}
          onConfirm={vi.fn()}
          onClose={onClose}
        />
      </Wrapper>,
    )

    const cancelButton = screen.getByRole('button', { name: /Cancel/i })
    await user.click(cancelButton)

    expect(onClose).toHaveBeenCalledOnce()
  })
})

describe('PluginInstallAnomalyModal — severity alert', () => {
  it('shows error severity alert when any anomaly is critical', () => {
    const qc = makeQueryClient()
    render(
      <Wrapper queryClient={qc}>
        <PluginInstallAnomalyModal
          open={true}
          anomalies={[DLL_ANOMALY, SIGNING_KEY_ANOMALY]}
          onConfirm={vi.fn()}
          onClose={vi.fn()}
        />
      </Wrapper>,
    )

    const alert = screen.getByTestId('anomaly-alert')
    expect(alert.getAttribute('data-severity')).toBe('error')
  })

  it('shows warning severity alert when all anomalies are warnings', () => {
    const qc = makeQueryClient()
    render(
      <Wrapper queryClient={qc}>
        <PluginInstallAnomalyModal
          open={true}
          anomalies={[DLL_ANOMALY]}
          onConfirm={vi.fn()}
          onClose={vi.fn()}
        />
      </Wrapper>,
    )

    const alert = screen.getByTestId('anomaly-alert')
    expect(alert.getAttribute('data-severity')).toBe('warning')
  })
})
