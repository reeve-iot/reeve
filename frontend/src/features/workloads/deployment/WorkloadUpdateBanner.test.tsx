import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { setupServer } from 'msw/node'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { apiClient } from '../../../lib/api'
import { WorkloadUpdateBanner } from './WorkloadUpdateBanner'
import { workloadQueryKeys } from '../queryKeys'
import type {
  WorkloadUpdateParkedResponse,
  WorkloadUpdateStatusResponse,
} from '../../../contracts/generated/workloads'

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

const MODULE_INSTANCE_ID = '11111111-1111-1111-1111-111111111111'
const INTENT_ID = '44444444-4444-4444-4444-444444444444'
const PLUGIN_TYPE_ID = 'acme-coordinator'

function stubInstanceLookup() {
  return vi
    .spyOn(apiClient.plugins, 'getInstance')
    .mockResolvedValue({ id: MODULE_INSTANCE_ID, pluginTypeId: PLUGIN_TYPE_ID } as never)
}

const PARKED: WorkloadUpdateParkedResponse = {
  pluginInstanceId: MODULE_INSTANCE_ID,
  pendingApprovalVersion: '2.1.0',
  parkReasons: ['SecurityEscalation'],
  detectedAtUtc: '2026-07-01T00:00:00Z',
}

const NO_ACTIVE: WorkloadUpdateStatusResponse = {
  pluginInstanceId: MODULE_INSTANCE_ID,
  activeIntentId: null,
  intents: [],
}

describe('WorkloadUpdateBanner — parked-update seam', () => {
  it('renders a review banner when an update is parked and fires onReviewUpdate with the target version', async () => {
    vi.spyOn(apiClient.workloads.updates, 'parked').mockResolvedValue(PARKED)
    vi.spyOn(apiClient.workloads.updates, 'list').mockResolvedValue(NO_ACTIVE)
    stubInstanceLookup()
    const onReviewUpdate = vi.fn()

    wrap(<WorkloadUpdateBanner moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={onReviewUpdate} canManage />)

    const banner = await screen.findByTestId('workload-update-parked-banner')
    expect(banner).toHaveTextContent(/review.*approve/i)
    expect(banner).toHaveTextContent('2.1.0')

    await waitFor(() => expect(screen.getByRole('button', { name: /review/i })).toBeEnabled())
    await userEvent.click(screen.getByRole('button', { name: /review/i }))

    expect(onReviewUpdate).toHaveBeenCalledTimes(1)
    expect(onReviewUpdate).toHaveBeenCalledWith({
      moduleInstanceId: MODULE_INSTANCE_ID,
      pluginTypeId: PLUGIN_TYPE_ID,
      toVersion: '2.1.0',
    })
  })

  it('keeps Review disabled — and fires nothing — while the plugin type is unknown', async () => {
    vi.spyOn(apiClient.workloads.updates, 'parked').mockResolvedValue(PARKED)
    vi.spyOn(apiClient.workloads.updates, 'list').mockResolvedValue(NO_ACTIVE)
    vi.spyOn(apiClient.plugins, 'getInstance').mockReturnValue(new Promise(() => {}) as never)
    const onReviewUpdate = vi.fn()

    wrap(<WorkloadUpdateBanner moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={onReviewUpdate} canManage />)

    await screen.findByTestId('workload-update-parked-banner')
    expect(screen.getByRole('button', { name: /review/i })).toBeDisabled()
    expect(onReviewUpdate).not.toHaveBeenCalled()
  })

  it('renders nothing when nothing is parked and no intent is active', async () => {
    vi.spyOn(apiClient.workloads.updates, 'parked').mockResolvedValue(null)
    vi.spyOn(apiClient.workloads.updates, 'list').mockResolvedValue(NO_ACTIVE)

    const { container } = wrap(
      <WorkloadUpdateBanner moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={vi.fn()} canManage />,
    )

    await waitFor(() => {
      expect(screen.queryByTestId('workload-update-parked-banner')).toBeNull()
      expect(screen.queryByTestId('workload-update-active-banner')).toBeNull()
    })
    expect(container.querySelector('[data-testid^="workload-update-"]')).toBeNull()
  })

  describe('against the real client (204 not-parked)', () => {
    const server = setupServer(
      http.get('/api/workloads/updates/parked', () => new HttpResponse(null, { status: 204 })),
      http.get('/api/workloads/updates', () => HttpResponse.json(NO_ACTIVE)),
    )
    beforeAll(() => server.listen({ onUnhandledFrame: 'error' }))
    afterEach(() => server.resetHandlers())
    afterAll(() => server.close())

    it('renders nothing (no error, no retry) when the parked endpoint 204s', async () => {
      const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
      const { container } = render(
        <AppThemeProvider>
          <QueryClientProvider client={qc}>
            <WorkloadUpdateBanner moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={vi.fn()} canManage />
          </QueryClientProvider>
        </AppThemeProvider>,
      )

      const parkedKey = workloadQueryKeys.updatesParked(MODULE_INSTANCE_ID)
      await waitFor(() => {
        expect(qc.getQueryState(parkedKey)?.status).toBe('success')
      })
      expect(qc.getQueryData(parkedKey)).toBeNull()
      expect(container.querySelector('[data-testid^="workload-update-"]')).toBeNull()
    })
  })

  it('renders an in-progress affordance firing the same seam when an intent is active', async () => {
    vi.spyOn(apiClient.workloads.updates, 'parked').mockResolvedValue(null)
    vi.spyOn(apiClient.workloads.updates, 'list').mockResolvedValue({
      pluginInstanceId: MODULE_INSTANCE_ID,
      activeIntentId: INTENT_ID,
      intents: [
        {
          id: INTENT_ID,
          walkFault: null,
          walkFaultSinceUtc: null,
          fromVersion: '2.0.0',
          toVersion: '2.1.0',
          phase: 'Applying',
          currentStage: null,
          direction: 'Forward',
          outcome: 'InProgress',
          isTerminal: false,
          error: null,
          createdAtUtc: '2026-07-01T00:00:00Z',
          phaseEnteredAtUtc: '2026-07-01T00:00:00Z',
          completedAtUtc: null,
          stepCount: 3,
          completedStepCount: 1,
        },
      ],
    })
    stubInstanceLookup()
    const onReviewUpdate = vi.fn()

    wrap(<WorkloadUpdateBanner moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={onReviewUpdate} canManage />)

    const banner = await screen.findByTestId('workload-update-active-banner')
    expect(banner).toHaveTextContent(/in progress/i)

    await waitFor(() => expect(screen.getByRole('button', { name: /view/i })).toBeEnabled())
    await userEvent.click(screen.getByRole('button', { name: /view/i }))
    expect(onReviewUpdate).toHaveBeenCalledWith({
      moduleInstanceId: MODULE_INSTANCE_ID,
      pluginTypeId: PLUGIN_TYPE_ID,
      toVersion: '2.1.0',
    })
  })
})
