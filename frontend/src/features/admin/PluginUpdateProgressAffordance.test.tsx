import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../lib/theme-provider'
import { apiClient } from '../../lib/api'
import { workloadQueryKeys } from '../workloads/queryKeys'
import { PluginUpdateProgressAffordance } from './PluginUpdateProgressAffordance'
import type {
  WorkloadUpdateIntentSummary,
  WorkloadUpdateStatusResponse,
} from '../../contracts/generated/workloads'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const PLUGIN_INSTANCE_ID = '11111111-1111-1111-1111-111111111111'
const I1 = '44444444-4444-4444-4444-444444444444'
const I2 = '55555555-5555-5555-5555-555555555555'

function mkIntent(
  over: Partial<WorkloadUpdateIntentSummary> & { id: string; toVersion: string; phase: string },
): WorkloadUpdateIntentSummary {
  return {
    fromVersion: '2.0.0',
    error: null,
    completedAtUtc: null,
    isTerminal: false,
    createdAtUtc: '2026-07-01T00:00:00Z',
    phaseEnteredAtUtc: '2026-07-01T00:00:00Z',
    stepCount: 3,
    completedStepCount: 1,
    ...over,
  }
}

function status(
  activeIntentId: string | null,
  intents: WorkloadUpdateIntentSummary[],
): WorkloadUpdateStatusResponse {
  return { pluginInstanceId: PLUGIN_INSTANCE_ID, activeIntentId, intents }
}

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const result = render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
  return { qc, ...result }
}

async function poll(qc: QueryClient) {
  await qc.invalidateQueries({ queryKey: workloadQueryKeys.updatesList(PLUGIN_INSTANCE_ID) })
}

describe('PluginUpdateProgressAffordance', () => {
  it('renders the in-progress affordance (version + phase + View) while an intent is active, no parked affordance', async () => {
    vi.spyOn(apiClient.workloads.updates, 'list').mockResolvedValue(
      status(I1, [mkIntent({ id: I1, toVersion: '2.1.0', phase: 'Applying' })]),
    )
    const onView = vi.fn()

    wrap(
      <PluginUpdateProgressAffordance pluginInstanceId={PLUGIN_INSTANCE_ID} onView={onView} />,
    )

    const alert = await screen.findByTestId('plugin-update-inprogress')
    expect(alert).toHaveTextContent('2.1.0')
    expect(alert).toHaveTextContent('Applying')
    expect(alert).not.toHaveTextContent(/review.*approve/i)
    expect(screen.queryByTestId('plugin-update-failed')).toBeNull()

    await userEvent.click(screen.getByTestId('plugin-update-inprogress-view'))
    expect(onView).toHaveBeenCalledWith({
      pluginInstanceId: PLUGIN_INSTANCE_ID,
      toVersion: '2.1.0',
      intentId: I1,
    })
  })

  it('drives refetchInterval off activeIntentId (3000 while active, false when idle)', async () => {
    vi.spyOn(apiClient.workloads.updates, 'list').mockResolvedValue(status(null, []))
    const { qc } = wrap(
      <PluginUpdateProgressAffordance pluginInstanceId={PLUGIN_INSTANCE_ID} onView={vi.fn()} />,
    )
    const key = workloadQueryKeys.updatesList(PLUGIN_INSTANCE_ID)
    await waitFor(() => expect(qc.getQueryState(key)?.status).toBe('success'))

    const observer = qc
      .getQueryCache()
      .find({ queryKey: key })!
      .observers[0] as unknown as {
      options: { refetchInterval: (q: { state: { data?: WorkloadUpdateStatusResponse } }) => number | false }
    }
    expect(observer.options.refetchInterval({ state: { data: status(null, []) } })).toBe(false)
    expect(
      observer.options.refetchInterval({
        state: { data: status(I1, [mkIntent({ id: I1, toVersion: '2.1.0', phase: 'Applying' })]) },
      }),
    ).toBe(3000)
  })

  it('surfaces a session-scoped failure on active->RolledBack, persists across polls, and Dismiss hides it', async () => {
    const spy = vi
      .spyOn(apiClient.workloads.updates, 'list')
      .mockResolvedValueOnce(status(I1, [mkIntent({ id: I1, toVersion: '2.1.0', phase: 'Applying' })]))
      .mockResolvedValue(
        status(null, [mkIntent({ id: I1, toVersion: '2.1.0', phase: 'RolledBack', isTerminal: true })]),
      )
    const onView = vi.fn()

    const { qc } = wrap(
      <PluginUpdateProgressAffordance pluginInstanceId={PLUGIN_INSTANCE_ID} onView={onView} />,
    )

    await screen.findByTestId('plugin-update-inprogress')

    await poll(qc)
    const failed = await screen.findByTestId('plugin-update-failed')
    expect(failed).toHaveTextContent('2.1.0')
    expect(failed).toHaveTextContent('RolledBack')
    expect(screen.queryByTestId('plugin-update-inprogress')).toBeNull()

    await userEvent.click(screen.getByTestId('plugin-update-failed-view'))
    expect(onView).toHaveBeenCalledWith({
      pluginInstanceId: PLUGIN_INSTANCE_ID,
      toVersion: '2.1.0',
      intentId: I1,
    })

    await poll(qc)
    expect(screen.getByTestId('plugin-update-failed')).toBeInTheDocument()

    await userEvent.click(screen.getByTestId('plugin-update-failed-dismiss'))
    await waitFor(() => expect(screen.queryByTestId('plugin-update-failed')).toBeNull())

    expect(spy).toHaveBeenCalled()
  })

  it('fires onTerminalSuccess and shows nothing on active->Completed', async () => {
    vi.spyOn(apiClient.workloads.updates, 'list')
      .mockResolvedValueOnce(status(I1, [mkIntent({ id: I1, toVersion: '2.1.0', phase: 'Applying' })]))
      .mockResolvedValue(
        status(null, [mkIntent({ id: I1, toVersion: '2.1.0', phase: 'Completed', isTerminal: true })]),
      )
    const onTerminalSuccess = vi.fn()

    const { qc } = wrap(
      <PluginUpdateProgressAffordance
        pluginInstanceId={PLUGIN_INSTANCE_ID}
        onView={vi.fn()}
        onTerminalSuccess={onTerminalSuccess}
      />,
    )

    await screen.findByTestId('plugin-update-inprogress')
    await poll(qc)

    await waitFor(() => expect(onTerminalSuccess).toHaveBeenCalledTimes(1))
    expect(screen.queryByTestId('plugin-update-inprogress')).toBeNull()
    expect(screen.queryByTestId('plugin-update-failed')).toBeNull()
  })

  it('does NOT resurrect a historical terminal-failure on a fresh mount', async () => {
    vi.spyOn(apiClient.workloads.updates, 'list').mockResolvedValue(
      status(null, [mkIntent({ id: I1, toVersion: '2.1.0', phase: 'Failed', isTerminal: true })]),
    )

    const { qc, container } = wrap(
      <PluginUpdateProgressAffordance pluginInstanceId={PLUGIN_INSTANCE_ID} onView={vi.fn()} />,
    )
    const key = workloadQueryKeys.updatesList(PLUGIN_INSTANCE_ID)
    await waitFor(() => expect(qc.getQueryState(key)?.status).toBe('success'))

    expect(screen.queryByTestId('plugin-update-failed')).toBeNull()
    expect(screen.queryByTestId('plugin-update-inprogress')).toBeNull()
    expect(container.querySelector('[data-testid^="plugin-update-"]')).toBeNull()
  })

  it('reconciles a new active intent over a shown failure (single affordance), then hides on Completed', async () => {
    vi.spyOn(apiClient.workloads.updates, 'list')
      .mockResolvedValueOnce(status(I1, [mkIntent({ id: I1, toVersion: '2.1.0', phase: 'Applying' })]))
      .mockResolvedValueOnce(
        status(null, [mkIntent({ id: I1, toVersion: '2.1.0', phase: 'RolledBack', isTerminal: true })]),
      )
      .mockResolvedValueOnce(
        status(I2, [
          mkIntent({ id: I1, toVersion: '2.1.0', phase: 'RolledBack', isTerminal: true }),
          mkIntent({ id: I2, toVersion: '2.2.0', phase: 'Applying' }),
        ]),
      )
      .mockResolvedValue(
        status(null, [
          mkIntent({ id: I1, toVersion: '2.1.0', phase: 'RolledBack', isTerminal: true }),
          mkIntent({ id: I2, toVersion: '2.2.0', phase: 'Completed', isTerminal: true }),
        ]),
      )
    const onTerminalSuccess = vi.fn()

    const { qc } = wrap(
      <PluginUpdateProgressAffordance
        pluginInstanceId={PLUGIN_INSTANCE_ID}
        onView={vi.fn()}
        onTerminalSuccess={onTerminalSuccess}
      />,
    )

    await screen.findByTestId('plugin-update-inprogress')

    await poll(qc)
    await screen.findByTestId('plugin-update-failed')

    await poll(qc)
    const active = await screen.findByTestId('plugin-update-inprogress')
    expect(active).toHaveTextContent('2.2.0')
    expect(screen.queryByTestId('plugin-update-failed')).toBeNull()

    await poll(qc)
    await waitFor(() => expect(onTerminalSuccess).toHaveBeenCalledTimes(1))
    expect(screen.queryByTestId('plugin-update-inprogress')).toBeNull()
    expect(screen.queryByTestId('plugin-update-failed')).toBeNull()
  })

  it('resolves a Completed intent on a direct active->active handoff (no null poll in between)', async () => {
    vi.spyOn(apiClient.workloads.updates, 'list')
      .mockResolvedValueOnce(status(I1, [mkIntent({ id: I1, toVersion: '2.1.0', phase: 'Applying' })]))
      .mockResolvedValue(
        status(I2, [
          mkIntent({ id: I1, toVersion: '2.1.0', phase: 'Completed', isTerminal: true }),
          mkIntent({ id: I2, toVersion: '2.2.0', phase: 'Applying' }),
        ]),
      )
    const onTerminalSuccess = vi.fn()

    const { qc } = wrap(
      <PluginUpdateProgressAffordance
        pluginInstanceId={PLUGIN_INSTANCE_ID}
        onView={vi.fn()}
        onTerminalSuccess={onTerminalSuccess}
      />,
    )

    const active1 = await screen.findByTestId('plugin-update-inprogress')
    expect(active1).toHaveTextContent('2.1.0')

    await poll(qc)
    await waitFor(() => expect(onTerminalSuccess).toHaveBeenCalledTimes(1))
    const active2 = await screen.findByTestId('plugin-update-inprogress')
    expect(active2).toHaveTextContent('2.2.0')
    expect(screen.queryByTestId('plugin-update-failed')).toBeNull()
  })

  it("does NOT surface a failure affordance for a terminal intent phase of 'Failed'", async () => {
    vi.spyOn(apiClient.workloads.updates, 'list')
      .mockResolvedValueOnce(status(I1, [mkIntent({ id: I1, toVersion: '2.1.0', phase: 'Applying' })]))
      .mockResolvedValue(
        status(null, [mkIntent({ id: I1, toVersion: '2.1.0', phase: 'Failed', isTerminal: true })]),
      )
    const onTerminalSuccess = vi.fn()

    const { qc } = wrap(
      <PluginUpdateProgressAffordance
        pluginInstanceId={PLUGIN_INSTANCE_ID}
        onView={vi.fn()}
        onTerminalSuccess={onTerminalSuccess}
      />,
    )

    await screen.findByTestId('plugin-update-inprogress')
    await poll(qc)

    await waitFor(() =>
      expect(screen.queryByTestId('plugin-update-inprogress')).toBeNull(),
    )
    expect(screen.queryByTestId('plugin-update-failed')).toBeNull()
    expect(onTerminalSuccess).not.toHaveBeenCalled()
  })
})
