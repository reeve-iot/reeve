import { cleanup, render, screen, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { AppThemeProvider } from '../../../lib/theme-provider'
import * as viewMode from '../../viewMode/useViewMode'
import { WorkloadObservationBadge } from './WorkloadObservationBadge'
import type { WorkloadObservationDiagnosticsResponse } from '../../../contracts/generated/devices'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

function stubViewMode(mode: 'basic' | 'advanced') {
  vi.spyOn(viewMode, 'useViewMode').mockReturnValue({
    mode,
    canUseAdvanced: mode === 'advanced',
    setMode: vi.fn(),
  })
}

function wrap(ui: React.ReactElement) {
  return render(<AppThemeProvider>{ui}</AppThemeProvider>)
}

function row(overrides: Partial<WorkloadObservationDiagnosticsResponse> = {}): WorkloadObservationDiagnosticsResponse {
  return {
    workloadInstanceId: '55555555-5555-5555-5555-555555555555',
    workloadId: 'adapter',
    availability: 'Replicated',
    complete: true,
    behindOwnerMs: 1500,
    ownerPaused: false,
    ...overrides,
  }
}

async function openDetail() {
  await setupUser().click(screen.getByTestId('workload-observation-badge'))
}

describe('WorkloadObservationBadge — how fresh this replica is', () => {
  it('shows a complete replicated workload as Complete with how far behind the owner it is, and lists it on click', async () => {
    stubViewMode('advanced')

    wrap(<WorkloadObservationBadge observation={[row()]} />)

    expect(screen.getByTestId('workload-observation-badge')).toHaveTextContent('Complete · 1.5 s behind')
    await openDetail()
    const card = screen.getByTestId('workload-observation-adapter')
    expect(within(card).getByText('Replicated')).toBeInTheDocument()
    expect(within(card).getByText(/1\.5 s behind the owner/)).toBeInTheDocument()
  })

  it('shows Incomplete for a replicated instance that has not caught up', async () => {
    stubViewMode('advanced')

    wrap(<WorkloadObservationBadge observation={[row({ complete: false })]} />)

    expect(screen.getByTestId('workload-observation-badge')).toHaveTextContent('Incomplete')
    await openDetail()
    expect(within(screen.getByTestId('workload-observation-adapter')).getByText('Incomplete')).toBeInTheDocument()
  })

  it('reads a local instance as complete, with no lag to report', () => {
    stubViewMode('advanced')

    wrap(<WorkloadObservationBadge observation={[row({ availability: 'Local', behindOwnerMs: null })]} />)

    const badge = screen.getByTestId('workload-observation-badge')
    expect(badge).toHaveTextContent('Complete')
    expect(badge).not.toHaveTextContent(/behind/)
  })

  it('reads an unavailable instance as "not replicated", never as an error or as incomplete', async () => {
    stubViewMode('advanced')

    wrap(
      <WorkloadObservationBadge
        observation={[row({ availability: 'Unavailable', complete: false, behindOwnerMs: null })]}
      />,
    )

    const badge = screen.getByTestId('workload-observation-badge')
    expect(badge).toHaveTextContent('Not replicated')
    expect(badge).not.toHaveTextContent('Incomplete')
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('says when the owner has paused replication, ahead of a workload that is merely complete', () => {
    stubViewMode('advanced')

    wrap(
      <WorkloadObservationBadge
        observation={[
          row({ workloadInstanceId: '66666666-6666-6666-6666-666666666666', workloadId: 'other' }),
          row({ ownerPaused: true }),
        ]}
      />,
    )

    expect(screen.getByTestId('workload-observation-badge')).toHaveTextContent('Owner paused')
  })

  it('shows the worst of several workloads and lists every one of them', async () => {
    stubViewMode('advanced')

    wrap(
      <WorkloadObservationBadge
        observation={[
          row({ workloadInstanceId: '66666666-6666-6666-6666-666666666666', workloadId: 'other' }),
          row({ complete: false }),
        ]}
      />,
    )

    expect(screen.getByTestId('workload-observation-badge')).toHaveTextContent('Incomplete')
    await openDetail()
    expect(screen.getByTestId('workload-observation-adapter')).toBeInTheDocument()
    expect(screen.getByTestId('workload-observation-other')).toBeInTheDocument()
  })

  it('reads a complete workload beside an unreplicated one as Not replicated', () => {
    stubViewMode('advanced')

    wrap(
      <WorkloadObservationBadge
        observation={[
          row({ workloadInstanceId: '66666666-6666-6666-6666-666666666666', workloadId: 'other' }),
          row({ availability: 'Unavailable', complete: false, behindOwnerMs: null }),
        ]}
      />,
    )

    expect(screen.getByTestId('workload-observation-badge')).toHaveTextContent('Not replicated')
  })

  it('reads an unreplicated workload beside an incomplete one as Incomplete', () => {
    stubViewMode('advanced')

    wrap(
      <WorkloadObservationBadge
        observation={[
          row({ workloadInstanceId: '66666666-6666-6666-6666-666666666666', workloadId: 'other', availability: 'Unavailable', complete: false, behindOwnerMs: null }),
          row({ complete: false }),
        ]}
      />,
    )

    expect(screen.getByTestId('workload-observation-badge')).toHaveTextContent('Incomplete')
  })

  it('reports the largest lag among workloads in the same state', () => {
    stubViewMode('advanced')

    wrap(
      <WorkloadObservationBadge
        observation={[
          row({ workloadInstanceId: '66666666-6666-6666-6666-666666666666', workloadId: 'other', complete: false, behindOwnerMs: 500 }),
          row({ complete: false, behindOwnerMs: 3000 }),
        ]}
      />,
    )

    expect(screen.getByTestId('workload-observation-badge')).toHaveTextContent('Incomplete · 3.0 s behind')
  })

  it('shows nothing when the source runs no workloads', () => {
    stubViewMode('advanced')

    wrap(<WorkloadObservationBadge observation={[]} />)

    expect(screen.queryByTestId('workload-observation-badge')).not.toBeInTheDocument()
    expect(screen.queryByText(/replication/i)).not.toBeInTheDocument()
  })

  it('shows nothing outside Advanced mode', () => {
    stubViewMode('basic')

    wrap(<WorkloadObservationBadge observation={[row()]} />)

    expect(screen.queryByTestId('workload-observation-badge')).not.toBeInTheDocument()
  })

  it('shows nothing when the caller may not see the diagnostics', () => {
    stubViewMode('advanced')

    wrap(<WorkloadObservationBadge observation={null} />)

    expect(screen.queryByTestId('workload-observation-badge')).not.toBeInTheDocument()
  })
})
