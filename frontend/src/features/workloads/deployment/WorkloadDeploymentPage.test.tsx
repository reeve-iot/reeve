import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { apiClient } from '../../../lib/api'
import { useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'
import WorkloadDeploymentPage from './WorkloadDeploymentPage'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const MODULE_INSTANCE_ID = '11111111-1111-1111-1111-111111111111'

function renderAtRoute(onReviewUpdate = vi.fn()) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>
        <MemoryRouter initialEntries={[`/app/admin/plugins/${MODULE_INSTANCE_ID}/deployment`]}>
          <Routes>
            <Route
              path="/app/admin/plugins/:instanceId/deployment"
              element={<WorkloadDeploymentPage onReviewUpdate={onReviewUpdate} />}
            />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </AppThemeProvider>,
  )
}

describe('WorkloadDeploymentPage (default export) — route + seam', () => {
  it('extracts :instanceId from the route and drives the parked-update seam end-to-end', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue({
      instances: [],
      pluginHealth: [{ pluginInstanceId: MODULE_INSTANCE_ID, aggregateState: 'Healthy', anySuspended: false }],
    })
    vi.spyOn(apiClient.workloads.updates, 'parked').mockResolvedValue({
      pluginInstanceId: MODULE_INSTANCE_ID,
      pendingApprovalVersion: '3.0.0',
      parkReasons: ['SecurityEscalation'],
      detectedAtUtc: '2026-07-01T00:00:00Z',
    })
    vi.spyOn(apiClient.workloads.updates, 'list').mockResolvedValue({
      pluginInstanceId: MODULE_INSTANCE_ID,
      activeIntentId: null,
      intents: [],
    })
    vi.spyOn(apiClient.plugins, 'getInstance').mockResolvedValue(
      { id: MODULE_INSTANCE_ID, pluginTypeId: 'acme-coordinator' } as never,
    )
    const onReviewUpdate = vi.fn()

    renderAtRoute(onReviewUpdate)

    await screen.findByTestId('workload-update-parked-banner')
    await waitFor(() => expect(screen.getByRole('button', { name: /review/i })).toBeEnabled())
    await userEvent.click(screen.getByRole('button', { name: /review/i }))
    expect(onReviewUpdate).toHaveBeenCalledWith({
      moduleInstanceId: MODULE_INSTANCE_ID,
      pluginTypeId: 'acme-coordinator',
      toVersion: '3.0.0',
    })
  })
})
