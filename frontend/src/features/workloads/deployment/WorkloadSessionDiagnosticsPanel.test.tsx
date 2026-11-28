import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { apiClient } from '../../../lib/api'
import { WorkloadSessionDiagnosticsPanel } from './WorkloadSessionDiagnosticsPanel'
import type { WorkloadSessionDiagnosticsResponse } from '../../../contracts/generated/workloads'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

const ID = '44444444-4444-4444-4444-444444444444'

function diagnostics(
  overrides: Partial<WorkloadSessionDiagnosticsResponse> = {},
): WorkloadSessionDiagnosticsResponse {
  return {
    instanceId: ID,
    lastAttemptState: 'Failed',
    lastAttemptAtUtc: '2026-07-08T10:00:00Z',
    lastAttemptDetail: 'handshake rejected',
    lastDisconnectCause: 'AuthFailed',
    lastDisconnectAtUtc: '2026-07-08T09:59:00Z',
    lastDisconnectDetail: 'invalid token',
    updatedAtUtc: '2026-07-08T10:00:01Z',
    curlProbe: 'curl --include -H "Authorization: Bearer <REEVE_WORKLOAD_TOKEN>" wss://gw',
    ...overrides,
  }
}

describe('WorkloadSessionDiagnosticsPanel — manual-mode troubleshooting', () => {
  it('renders the last connect/disconnect diagnostics and the copy-paste curl probe', async () => {
    vi.spyOn(apiClient.workloads, 'sessionDiagnostics').mockResolvedValue(diagnostics())

    wrap(<WorkloadSessionDiagnosticsPanel id={ID} />)

    expect(await screen.findByText(/handshake rejected/)).toBeInTheDocument()
    expect(screen.getByText(/AuthFailed/)).toBeInTheDocument()
    expect(screen.getByText(/REEVE_WORKLOAD_TOKEN/)).toBeInTheDocument()
  })

  it('offers a copy affordance for the curl probe', async () => {
    vi.spyOn(apiClient.workloads, 'sessionDiagnostics').mockResolvedValue(diagnostics())

    wrap(<WorkloadSessionDiagnosticsPanel id={ID} />)

    expect(await screen.findByLabelText(/copy/i)).toBeInTheDocument()
  })

  it('renders a "no attempts yet" state when the diagnostics are empty', async () => {
    vi.spyOn(apiClient.workloads, 'sessionDiagnostics').mockResolvedValue(
      diagnostics({
        lastAttemptState: null,
        lastAttemptAtUtc: null,
        lastAttemptDetail: null,
        lastDisconnectCause: null,
        lastDisconnectAtUtc: null,
        lastDisconnectDetail: null,
      }),
    )

    wrap(<WorkloadSessionDiagnosticsPanel id={ID} />)

    expect(await screen.findByText(/no gateway session activity/i)).toBeInTheDocument()
  })
})
