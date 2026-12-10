import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { apiClient } from '../../../lib/api'
import { WorkloadStatusPanel } from './WorkloadStatusPanel'
import type { WorkloadInstanceDetailResponse } from '../../../contracts/generated/workloads'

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

const ID = '77777777-7777-7777-7777-777777777777'

function detail(
  overrides: Partial<WorkloadInstanceDetailResponse> = {},
): WorkloadInstanceDetailResponse {
  return {
    instance: {
      id: ID,
      pluginInstanceId: ID,
      pluginTypeId: 'acme/demo',
      workloadId: 'main',
      provider: 'kubernetes',
      state: 'Healthy',
      stateReason: 'Running',
      stateMessage: null,
      observeOnly: false,
      restartCount: 0,
    } as WorkloadInstanceDetailResponse['instance'],
    status: {
      phase: 'Ready',
      providerReady: true,
      restartCount: 0,
      message: null,
      observedImage: null,
    },
    recentEvents: [],
    reservedParameters: [],
    ...overrides,
  }
}

describe('WorkloadStatusPanel — Docker reachability', () => {
  it('tells the operator on Docker that Reeve reaches the workload and they do not need to', async () => {
    vi.spyOn(apiClient.workloads, 'detail').mockResolvedValue(
      detail({ instance: { ...detail().instance, provider: 'docker' } }),
    )
    wrap(<WorkloadStatusPanel id={ID} />)

    const note = await screen.findByTestId(`workload-docker-reachability-${ID}`)
    expect(note).toHaveTextContent(/Reeve talks to this workload directly/i)
    expect(note).toHaveTextContent(/no port setting to configure/i)
  })

  it('says nothing of the sort on kubernetes, where the constraint does not exist', async () => {
    vi.spyOn(apiClient.workloads, 'detail').mockResolvedValue(detail())
    wrap(<WorkloadStatusPanel id={ID} />)

    await screen.findByText(/Ready/i)
    expect(screen.queryByTestId(`workload-docker-reachability-${ID}`)).not.toBeInTheDocument()
  })
})

describe('WorkloadStatusPanel — provider events', () => {
  it('renders the recent provider events (reason/type + message + time)', async () => {
    vi.spyOn(apiClient.workloads, 'detail').mockResolvedValue(
      detail({
        recentEvents: [
          {
            timestampUtc: '2026-07-08T10:00:00Z',
            type: 'Warning',
            reason: 'BackOff',
            message: 'Back-off restarting failed container',
          },
          {
            timestampUtc: '2026-07-08T09:59:00Z',
            type: 'Normal',
            reason: 'Pulled',
            message: 'Successfully pulled image demo:1.0',
          },
        ],
      }),
    )

    wrap(<WorkloadStatusPanel id={ID} />)

    expect(await screen.findByText(/BackOff/)).toBeInTheDocument()
    expect(screen.getByText(/Back-off restarting failed container/)).toBeInTheDocument()
    expect(screen.getByText(/Pulled/)).toBeInTheDocument()
    expect(screen.getByText(/Successfully pulled image demo:1.0/)).toBeInTheDocument()
  })

  it('renders a no-events state when the provider reported none', async () => {
    vi.spyOn(apiClient.workloads, 'detail').mockResolvedValue(detail({ recentEvents: [] }))

    wrap(<WorkloadStatusPanel id={ID} />)

    expect(await screen.findByText(/no recent (provider )?events/i)).toBeInTheDocument()
  })

  it('caps the rendered events at the last 20', async () => {
    const events = Array.from({ length: 30 }, (_, i) => ({
      timestampUtc: '2026-07-08T10:00:00Z',
      type: 'Normal',
      reason: `Event${i}`,
      message: `message ${i}`,
    }))
    vi.spyOn(apiClient.workloads, 'detail').mockResolvedValue(detail({ recentEvents: events }))

    wrap(<WorkloadStatusPanel id={ID} />)

    await screen.findByText(/Event0/)
    const rows = screen.getAllByTestId('workload-event')
    expect(rows).toHaveLength(20)
  })
})
