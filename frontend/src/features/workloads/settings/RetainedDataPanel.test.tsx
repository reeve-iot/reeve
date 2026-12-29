import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { server } from '../../../test/server'
import type {
  RetainedVolumeListResponse,
  RetainedVolumePurgeResponse,
  RetainedVolumeSummary,
} from '../../../contracts/generated/workloads'
import { RetainedDataPanel } from './RetainedDataPanel'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

beforeEach(() => {
  vi.useRealTimers()
})

function wrap(canApprove: boolean) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>
        <RetainedDataPanel canApprove={canApprove} canManage />
      </QueryClientProvider>
    </AppThemeProvider>,
  )
}

function isoDaysAgo(days: number): string {
  return new Date(Date.now() - days * 24 * 60 * 60 * 1000).toISOString()
}

const OLD_VOLUME: RetainedVolumeSummary = {
  id: '55555555-5555-5555-5555-555555555555',
  volumeId: 'zwave-data',
  pluginTypeId: 'acme/zwave',
  workloadId: 'zwave-adapter',
  resourceName: 'reeve-zwave-adapter-zwave-data',
  criticality: 'Critical',
  criticalityDescription: 'Losing it orphans bonded devices and networks.',
  size: '256Mi',
  provider: 'Kubernetes',
  sourceWorkloadInstanceId: '22222222-2222-2222-2222-222222222222',
  retainedAtUtc: isoDaysAgo(120),
}
const FRESH_VOLUME = {
  ...OLD_VOLUME,
  id: '66666666-6666-6666-6666-666666666666',
  resourceName: 'reeve-mqtt-broker-cache',
  workloadId: 'mqtt-broker',
  criticality: 'Cache',
  retainedAtUtc: isoDaysAgo(3),
}

function respondList(items: RetainedVolumeSummary[]) {
  server.use(
    http.get('/api/workloads/retained-volumes', () =>
      HttpResponse.json<RetainedVolumeListResponse>({ items }),
    ),
  )
}

describe('RetainedDataPanel', () => {
  it('flags a retained volume ≥90 days old and does not flag a fresh one', async () => {
    respondList([OLD_VOLUME, FRESH_VOLUME])
    wrap(true)

    const oldRow = await screen.findByTestId(`retained-row-${OLD_VOLUME.id}`)
    const freshRow = await screen.findByTestId(`retained-row-${FRESH_VOLUME.id}`)

    expect(within(oldRow).getByTestId('retained-stale-flag')).toBeInTheDocument()
    expect(within(freshRow).queryByTestId('retained-stale-flag')).not.toBeInTheDocument()
  })

  it('disables Purge without workloads.approve (server enforces; FE pre-checks)', async () => {
    respondList([OLD_VOLUME])
    wrap(false)

    const row = await screen.findByTestId(`retained-row-${OLD_VOLUME.id}`)
    expect(within(row).getByRole('button', { name: /purge/i })).toBeDisabled()
  })

  it('purge opens a confirm dialog quoting the criticality, then calls the purge endpoint on confirm', async () => {
    respondList([OLD_VOLUME])
    let purgeCalled = false
    server.use(
      http.post('/api/workloads/retained-volumes/:id/purge', ({ params }) => {
        purgeCalled = true
        return HttpResponse.json<RetainedVolumePurgeResponse>({
          id: String(params.id),
          purgedAtUtc: new Date().toISOString(),
        })
      }),
    )
    const user = setupUser()
    wrap(true)

    const row = await screen.findByTestId(`retained-row-${OLD_VOLUME.id}`)
    await user.click(within(row).getByRole('button', { name: /purge/i }))

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText(/Losing it orphans bonded devices and networks\./)).toBeInTheDocument()
    expect(purgeCalled).toBe(false)

    await user.click(within(dialog).getByRole('button', { name: /purge/i }))
    await waitFor(() => expect(purgeCalled).toBe(true))
  })

  it('surfaces a 409 "claimed by an in-flight restore" on purge honestly', async () => {
    respondList([OLD_VOLUME])
    server.use(
      http.post('/api/workloads/retained-volumes/:id/purge', () =>
        HttpResponse.json({ detail: 'This volume is claimed by an in-flight restore.' }, { status: 409 }),
      ),
    )
    const user = setupUser()
    wrap(true)

    const row = await screen.findByTestId(`retained-row-${OLD_VOLUME.id}`)
    await user.click(within(row).getByRole('button', { name: /purge/i }))
    const dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('button', { name: /purge/i }))

    expect(await screen.findByText(/claimed by an in-flight restore/i)).toBeInTheDocument()
  })

  it('dismiss requires a confirm dialog before calling the reattach/dismiss endpoint', async () => {
    respondList([OLD_VOLUME])
    let reattachCalled = false
    server.use(
      http.post('/api/workloads/retained-volumes/:id/reattach', () => {
        reattachCalled = true
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const user = setupUser()
    wrap(true)

    const row = await screen.findByTestId(`retained-row-${OLD_VOLUME.id}`)
    await user.click(within(row).getByRole('button', { name: /dismiss/i }))
    expect(reattachCalled).toBe(false)

    const dialog = await screen.findByRole('dialog')
    expect(dialog).toHaveTextContent(/removes this volume from the reinstall Restore offers/i)
    await user.click(within(dialog).getByTestId('dismiss-confirm-button'))
    await waitFor(() => expect(reattachCalled).toBe(true))
  })

  it('dismiss confirm copy is HONEST — it does not promise a Restore-step reuse path dismiss destroys', async () => {
    respondList([OLD_VOLUME])
    const user = setupUser()
    wrap(true)

    const row = await screen.findByTestId(`retained-row-${OLD_VOLUME.id}`)
    await user.click(within(row).getByRole('button', { name: /dismiss/i }))
    const dialog = await screen.findByRole('dialog')

    expect(dialog).toHaveTextContent(/won'?t be able to pick it/i)
    expect(dialog).toHaveTextContent(/stored data is untouched/i)
    expect(dialog.textContent ?? '').not.toMatch(/pick it on the wizard'?s Restore step/i)
    expect(dialog.textContent ?? '').not.toMatch(/reinstall the plugin and pick it/i)
  })
})

describe('RetainedDataPanel with workload operations switched off', () => {
  it('keeps the volumes and disables Purge and Dismiss with the notice', async () => {
    respondList([OLD_VOLUME])
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], workloadOperations: false }),
    })

    try {
      wrap(true)

      const row = await screen.findByTestId(`retained-row-${OLD_VOLUME.id}`)
      expect(within(row).getByRole('button', { name: 'Purge' })).toBeDisabled()
      expect(within(row).getByRole('button', { name: 'Dismiss' })).toBeDisabled()
      expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    } finally {
      useAuthStore.setState({ status: 'unknown', user: null })
    }
  })
})
