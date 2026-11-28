import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { WorkloadForgetAction } from './WorkloadForgetAction'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const ID = '22222222-2222-2222-2222-222222222222'

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>
        {ui}
      </QueryClientProvider>
    </AppThemeProvider>,
  )
}

function availability(available: boolean) {
  return vi.spyOn(apiClient.workloads, 'forgetAvailability').mockResolvedValue({
    workloadInstanceId: ID,
    available,
    eligibleAtUtc: null,
    reason: null,
  })
}

const LEFT_BEHIND = {
  workloadInstanceId: ID,
  pluginInstanceId: '33333333-3333-3333-3333-333333333333',
  pluginTypeId: 'bridge',
  workloadId: 'main',
  provider: 'docker',
  retention: 'RetainAll',
  terminatingSinceUtc: '2026-11-21T10:00:00Z',
  lastTeardownMessage: 'the daemon is gone',
  volumes: [{ volumeId: 'state', resourceName: 'reeve-bridge-state' }],
  restoreClaims: ['reeve-bridge-old'],
  credentialRevokeError: 'store down',
}

const onForgotten = vi.fn()

const panel = (state: string, canManage = true) => (
  <WorkloadForgetAction id={ID} workloadId="main" canManage={canManage} state={state} onForgotten={onForgotten} />
)

describe('WorkloadForgetAction', () => {
  it('offers the action only for a stuck Terminating workload the operator may manage', async () => {
    availability(true)
    wrap(panel('Terminating'))
    expect(await screen.findByRole('button', { name: /forget workload/i })).toBeInTheDocument()
  })

  it('does not offer the action when the teardown is not stuck yet', async () => {
    const spy = availability(false)
    wrap(panel('Terminating'))
    await waitFor(() => expect(spy).toHaveBeenCalled())
    expect(screen.queryByRole('button', { name: /forget workload/i })).not.toBeInTheDocument()
  })

  it('never asks or offers for a workload that is not Terminating, or without permission', () => {
    const spy = availability(true)
    wrap(panel('Healthy'))
    cleanup()
    wrap(panel('Terminating', false))
    expect(spy).not.toHaveBeenCalled()
    expect(screen.queryByRole('button', { name: /forget workload/i })).not.toBeInTheDocument()
  })

  it('warns and forgets nothing until the operator confirms', async () => {
    availability(true)
    const forget = vi.spyOn(apiClient.workloads, 'forget').mockResolvedValue(LEFT_BEHIND)
    wrap(panel('Terminating'))

    await userEvent.click(await screen.findByRole('button', { name: /forget workload/i }))
    const dialog = await screen.findByRole('dialog')
    expect(dialog).toHaveTextContent(/stops tracking this workload/i)
    expect(dialog).toHaveTextContent(/yours to clean up/i)
    expect(forget).not.toHaveBeenCalled()

    await userEvent.click(within(dialog).getByRole('button', { name: /cancel/i }))
    expect(forget).not.toHaveBeenCalled()
  })

  it('hands the result to the parent after a confirmed forget', async () => {
    availability(true)
    const forget = vi.spyOn(apiClient.workloads, 'forget').mockResolvedValue(LEFT_BEHIND)
    wrap(panel('Terminating'))

    await userEvent.click(await screen.findByRole('button', { name: /forget workload/i }))
    const confirm = await screen.findByRole('dialog')
    await userEvent.click(within(confirm).getByRole('button', { name: /forget workload/i }))

    await waitFor(() => expect(forget).toHaveBeenCalledWith(ID))
    await waitFor(() => expect(onForgotten).toHaveBeenCalledWith(LEFT_BEHIND))
  })

  it('says why a stuck workload cannot be forgotten yet instead of offering the button', async () => {
    vi.spyOn(apiClient.workloads, 'forgetAvailability').mockResolvedValue({
      workloadInstanceId: ID,
      available: false,
      eligibleAtUtc: null,
      reason: 'An update of this workload\'s plugin is still in progress.',
    })
    wrap(panel('Terminating'))

    expect(await screen.findByTestId('workload-forget-blocked')).toHaveTextContent(/update/i)
    expect(screen.queryByRole('button', { name: /forget workload/i })).not.toBeInTheDocument()
  })

  it('shows the refusal message when the server answers 409', async () => {
    availability(true)
    vi.spyOn(apiClient.workloads, 'forget').mockRejectedValue(
      new ApiError('An update of this workload\'s plugin is still in progress.', 409),
    )
    wrap(panel('Terminating'))

    await userEvent.click(await screen.findByRole('button', { name: /forget workload/i }))
    const confirm = await screen.findByRole('dialog')
    await userEvent.click(within(confirm).getByRole('button', { name: /forget workload/i }))

    expect(await screen.findByTestId('workload-forget-error')).toHaveTextContent(/update of this workload/i)
  })
})
