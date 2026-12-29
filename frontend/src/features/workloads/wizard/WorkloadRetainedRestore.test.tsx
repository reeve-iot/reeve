import { useState } from 'react'
import { act, cleanup, render, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { server } from '../../../test/server'
import type {
  RetainedVolumeListResponse,
  RetainedVolumeSummary,
} from '../../../contracts/generated/workloads'
import { WorkloadRetainedRestore } from './WorkloadRetainedRestore'
import type { WorkloadWizardState } from './wizardTypes'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
  return qc
}

const EMPTY_STATE: WorkloadWizardState = {
  deploymentConsentAcknowledged: false,
  provider: null,
  parameters: {},
  retainedRestore: {},
}

const RETAINED_VOLUME: RetainedVolumeSummary = {
  id: '11111111-1111-1111-1111-111111111111',
  volumeId: 'zwave-data',
  pluginTypeId: 'acme/zwave',
  workloadId: 'zwave-adapter',
  resourceName: 'reeve-zwave-adapter-zwave-data',
  criticality: 'Critical',
  criticalityDescription: 'Losing it orphans bonded devices and networks.',
  size: '256Mi',
  provider: 'Kubernetes',
  sourceWorkloadInstanceId: '22222222-2222-2222-2222-222222222222',
  retainedAtUtc: '2026-07-01T00:00:00Z',
}

function respondWith(items: RetainedVolumeSummary[]) {
  server.use(
    http.get('/api/workloads/retained-volumes', () =>
      HttpResponse.json<RetainedVolumeListResponse>({ items }),
    ),
  )
}

function StatefulHarness({
  moduleId,
  patchSpy,
}: {
  moduleId: string
  patchSpy: (partial: Partial<WorkloadWizardState>) => void
}) {
  const [state, setState] = useState<WorkloadWizardState>(EMPTY_STATE)
  const patch = (partial: Partial<WorkloadWizardState>) => {
    patchSpy(partial)
    setState((current) => ({ ...current, ...partial }))
  }
  return <WorkloadRetainedRestore moduleId={moduleId} state={state} patch={patch} />
}

describe('WorkloadRetainedRestore', () => {
  it('renders a restore/fresh choice per retained volume, quoting the criticality description + caveat', async () => {
    respondWith([RETAINED_VOLUME])
    const patch = vi.fn()
    wrap(
      <WorkloadRetainedRestore moduleId="acme/zwave" state={EMPTY_STATE} patch={patch} />,
    )

    const block = await screen.findByTestId(`retained-restore-${RETAINED_VOLUME.id}`)
    expect(within(block).getByRole('radio', { name: /restore previous data/i })).toBeInTheDocument()
    expect(within(block).getByRole('radio', { name: /start fresh/i })).toBeInTheDocument()
    expect(within(block).getByText(/Losing it orphans bonded devices and networks\./)).toBeInTheDocument()
    expect(within(block).getByText(/may contain state from different hardware/i)).toBeInTheDocument()
  })

  it('choosing "Restore previous data" SNAPSHOTS { volumeId, resourceName } keyed by volume id', async () => {
    respondWith([RETAINED_VOLUME])
    const user = setupUser()
    const patch = vi.fn()
    wrap(<WorkloadRetainedRestore moduleId="acme/zwave" state={EMPTY_STATE} patch={patch} />)

    const block = await screen.findByTestId(`retained-restore-${RETAINED_VOLUME.id}`)
    await user.click(within(block).getByRole('radio', { name: /restore previous data/i }))

    await waitFor(() => expect(patch).toHaveBeenCalled())
    const last = patch.mock.calls.at(-1)![0] as Partial<WorkloadWizardState>
    expect(last.retainedRestore).toEqual({
      [RETAINED_VOLUME.id]: { volumeId: 'zwave-data', resourceName: 'reeve-zwave-adapter-zwave-data' },
    })
  })

  it('choosing "Start fresh" writes the string \'fresh\' into retainedRestore keyed by volume id', async () => {
    respondWith([RETAINED_VOLUME])
    const user = setupUser()
    const patch = vi.fn()
    wrap(<WorkloadRetainedRestore moduleId="acme/zwave" state={EMPTY_STATE} patch={patch} />)

    const block = await screen.findByTestId(`retained-restore-${RETAINED_VOLUME.id}`)
    await user.click(within(block).getByRole('radio', { name: /start fresh/i }))

    await waitFor(() => expect(patch).toHaveBeenCalled())
    const last = patch.mock.calls.at(-1)![0] as Partial<WorkloadWizardState>
    expect(last.retainedRestore).toEqual({ [RETAINED_VOLUME.id]: 'fresh' })
  })

  it('keeps independent restore choices for two volumes of the SAME workload (different volume ids)', async () => {
    const STATE_VOL: RetainedVolumeSummary = {
      id: 'aaaaaaaa-0000-0000-0000-000000000001',
      volumeId: 'state',
      pluginTypeId: 'acme/zwave',
      workloadId: 'zwave-adapter',
      resourceName: 'reeve-zwave-adapter-state',
      criticality: 'Critical',
      criticalityDescription: 'the network mesh',
      size: '256Mi',
      provider: 'Kubernetes',
      sourceWorkloadInstanceId: '22222222-2222-2222-2222-222222222222',
      retainedAtUtc: '2026-07-01T00:00:00Z',
    }
    const CACHE_VOL = {
      ...STATE_VOL,
      id: 'aaaaaaaa-0000-0000-0000-000000000002',
      volumeId: 'cache',
      resourceName: 'reeve-zwave-adapter-cache',
      criticality: 'Ephemeral',
      criticalityDescription: 'a rebuildable cache',
    }
    respondWith([STATE_VOL, CACHE_VOL])
    const user = setupUser()
    const patchSpy = vi.fn<(partial: Partial<WorkloadWizardState>) => void>()
    wrap(<StatefulHarness moduleId="acme/zwave" patchSpy={patchSpy} />)

    const stateCard = await screen.findByTestId(`retained-restore-${STATE_VOL.id}`)
    const cacheCard = await screen.findByTestId(`retained-restore-${CACHE_VOL.id}`)

    await user.click(within(stateCard).getByRole('radio', { name: /restore previous data/i }))
    await user.click(within(cacheCard).getByRole('radio', { name: /start fresh/i }))

    await waitFor(() => {
      const last = patchSpy.mock.calls.at(-1)![0] as Partial<WorkloadWizardState>
      expect(last.retainedRestore).toEqual({
        [STATE_VOL.id]: { volumeId: 'state', resourceName: 'reeve-zwave-adapter-state' },
        [CACHE_VOL.id]: 'fresh',
      })
    })

    expect(within(stateCard).getByRole('radio', { name: /restore previous data/i })).toBeChecked()
    expect(within(stateCard).getByRole('radio', { name: /start fresh/i })).not.toBeChecked()
    expect(within(cacheCard).getByRole('radio', { name: /start fresh/i })).toBeChecked()
    expect(within(cacheCard).getByRole('radio', { name: /restore previous data/i })).not.toBeChecked()
  })

  it('treats two rows sharing a volumeId as mutually-exclusive restore alternatives (keeps the chosen resourceName)', async () => {
    const OLDER: RetainedVolumeSummary = {
      id: 'bbbbbbbb-0000-0000-0000-000000000001',
      volumeId: 'zwave-data',
      pluginTypeId: 'acme/zwave',
      workloadId: 'zwave-adapter',
      resourceName: 'reeve-zwave-adapter-zwave-data-OLDER',
      criticality: 'Critical',
      criticalityDescription: 'older snapshot',
      size: '256Mi',
      provider: 'Kubernetes',
      sourceWorkloadInstanceId: '22222222-2222-2222-2222-222222222222',
      retainedAtUtc: '2026-06-01T00:00:00Z',
    }
    const NEWER = {
      ...OLDER,
      id: 'bbbbbbbb-0000-0000-0000-000000000002',
      resourceName: 'reeve-zwave-adapter-zwave-data-NEWER',
      criticalityDescription: 'newer snapshot',
      retainedAtUtc: '2026-07-01T00:00:00Z',
    }
    respondWith([OLDER, NEWER])
    const user = setupUser()
    const patchSpy = vi.fn<(partial: Partial<WorkloadWizardState>) => void>()
    wrap(<StatefulHarness moduleId="acme/zwave" patchSpy={patchSpy} />)

    const olderCard = await screen.findByTestId(`retained-restore-${OLDER.id}`)
    const newerCard = await screen.findByTestId(`retained-restore-${NEWER.id}`)

    await user.click(within(olderCard).getByRole('radio', { name: /restore previous data/i }))
    await user.click(within(newerCard).getByRole('radio', { name: /restore previous data/i }))

    await waitFor(() => {
      expect(within(newerCard).getByRole('radio', { name: /restore previous data/i })).toBeChecked()
      expect(within(olderCard).getByRole('radio', { name: /restore previous data/i })).not.toBeChecked()
    })

    const last = patchSpy.mock.calls.at(-1)![0] as Partial<WorkloadWizardState>
    const restoreChoices = Object.values(last.retainedRestore ?? {}).filter(
      (c): c is { volumeId: string; resourceName: string } => c !== 'fresh' && typeof c === 'object',
    )
    expect(restoreChoices).toHaveLength(1)
    expect(restoreChoices[0]).toEqual({ volumeId: 'zwave-data', resourceName: 'reeve-zwave-adapter-zwave-data-NEWER' })
  })

  it('renders an honest "couldn’t check" note (not "no previous data") on a fetch error', async () => {
    server.use(http.get('/api/workloads/retained-volumes', () => HttpResponse.json({ detail: 'boom' }, { status: 500 })))
    const patch = vi.fn()
    wrap(<WorkloadRetainedRestore moduleId="acme/zwave" state={EMPTY_STATE} patch={patch} />)

    const empty = await screen.findByTestId('retained-restore-empty')
    await waitFor(() => expect(empty).toHaveTextContent(/couldn.?t check for retained data/i))
    expect(empty).not.toHaveTextContent(/no previous data/i)
    expect(patch).not.toHaveBeenCalled()
  })

  it('does not claim there is no previous data when a later read of an empty list fails', async () => {
    respondWith([])
    const qc = wrap(<WorkloadRetainedRestore moduleId="acme/zwave" state={EMPTY_STATE} patch={vi.fn()} />)
    await screen.findByText(/no previous data/i)

    server.use(http.get('/api/workloads/retained-volumes', () => HttpResponse.json({ detail: 'boom' }, { status: 500 })))
    await act(() => qc.refetchQueries())

    expect(await screen.findByText(/couldn.?t check for retained data/i)).toBeInTheDocument()
    expect(screen.queryByText(/no previous data/i)).not.toBeInTheDocument()
  })

  it('renders no restore choice when the plugin type has no retained volumes', async () => {
    respondWith([])
    const patch = vi.fn()
    wrap(<WorkloadRetainedRestore moduleId="acme/zwave" state={EMPTY_STATE} patch={patch} />)

    await screen.findByTestId('retained-restore-empty')
    expect(screen.queryByRole('radio', { name: /restore previous data/i })).not.toBeInTheDocument()
    expect(patch).not.toHaveBeenCalled()
  })
})
