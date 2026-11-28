import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { WorkloadObserveOnlyToggle } from './WorkloadObserveOnlyToggle'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  const invalidateSpy = vi.spyOn(qc, 'invalidateQueries')
  const utils = render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
  return { ...utils, invalidateSpy }
}

const ID = '22222222-2222-2222-2222-222222222222'
const INTENT_ID = '33333333-3333-3333-3333-333333333333'

describe('WorkloadObserveOnlyToggle', () => {
  it('is hidden for an operator without integrations.manage', () => {
    const { container } = wrap(
      <WorkloadObserveOnlyToggle id={ID} observeOnly={false} canManage={false} />,
    )
    expect(container).toBeEmptyDOMElement()
  })

  it('posts the id + the flipped value and invalidates the workloads root on success', async () => {
    const spy = vi
      .spyOn(apiClient.workloads, 'setObserveOnly')
      .mockResolvedValue({ workloadInstanceId: ID, state: 'Healthy', message: null })

    const { invalidateSpy } = wrap(
      <WorkloadObserveOnlyToggle id={ID} observeOnly={false} canManage={true} />,
    )

    await userEvent.click(screen.getByTestId('workload-observe-only-toggle'))

    await waitFor(() => expect(spy).toHaveBeenCalledTimes(1))
    expect(spy).toHaveBeenCalledWith(ID, true)
    await waitFor(() =>
      expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ['workloads'] }),
    )
  })

  it('posts false when toggled OFF from an observing state', async () => {
    const spy = vi
      .spyOn(apiClient.workloads, 'setObserveOnly')
      .mockResolvedValue({ workloadInstanceId: ID, state: 'Healthy', message: null })

    wrap(<WorkloadObserveOnlyToggle id={ID} observeOnly={true} canManage={true} />)

    await userEvent.click(screen.getByTestId('workload-observe-only-toggle'))

    await waitFor(() => expect(spy).toHaveBeenCalledWith(ID, false))
  })

  it('surfaces the shared "update in progress" copy on a 409 command conflict', async () => {
    const conflict = new ApiError('conflict', 409, undefined, {
      workloadInstanceId: ID,
      activeIntentId: INTENT_ID,
      message: 'An update intent is active.',
    })
    vi.spyOn(apiClient.workloads, 'setObserveOnly').mockRejectedValue(conflict)

    wrap(<WorkloadObserveOnlyToggle id={ID} observeOnly={false} canManage={true} />)

    await userEvent.click(screen.getByTestId('workload-observe-only-toggle'))

    const alert = await screen.findByTestId('workload-observe-only-error')
    expect(alert).toHaveTextContent(/update is in progress/i)
  })

  it('is HONEST that observe-only does not stop the workload (unlike pause)', () => {
    wrap(<WorkloadObserveOnlyToggle id={ID} observeOnly={true} canManage={true} />)
    expect(screen.getByText(/drift is not corrected/i)).toBeInTheDocument()
    expect(screen.getByText(/does NOT stop it/i)).toBeInTheDocument()
  })
})

describe('WorkloadObserveOnlyToggle with workload operations switched off', () => {
  it('shows the state and disables the toggle', () => {
    const spy = vi.spyOn(apiClient.workloads, 'setObserveOnly')
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], workloadOperations: false }),
    })

    try {
      wrap(<WorkloadObserveOnlyToggle id={ID} observeOnly={true} canManage={true} />)

      const toggle = screen.getByTestId('workload-observe-only-toggle').querySelector('input')!
      expect(toggle).toBeChecked()
      expect(toggle).toBeDisabled()
      expect(spy).not.toHaveBeenCalled()
    } finally {
      useAuthStore.setState({ status: 'unknown', user: null })
    }
  })
})
