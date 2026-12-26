import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import { WorkloadCommandButtons } from './WorkloadCommandButtons'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

const ID = '22222222-2222-2222-2222-222222222222'
const INTENT_ID = '33333333-3333-3333-3333-333333333333'

describe('WorkloadCommandButtons — 409 conflict handling', () => {
  it('surfaces the "update in progress" message when restart returns a 409 command conflict', async () => {
    const conflict = new ApiError('conflict', 409, undefined, {
      workloadInstanceId: ID,
      activeIntentId: INTENT_ID,
      message: 'An update intent is active.',
    })
    vi.spyOn(apiClient.workloads, 'restart').mockRejectedValue(conflict)

    wrap(<WorkloadCommandButtons id={ID} canManage={true} state="Healthy" />)

    await userEvent.click(screen.getByRole('button', { name: /restart/i }))

    const alert = await screen.findByTestId('workload-command-error')
    expect(alert).toHaveTextContent(/update is in progress/i)
  })
})

describe('WorkloadCommandButtons — confirm gate for destructive commands', () => {
  it('requires confirmation before redeploy and only fires the command after confirm', async () => {
    const spy = vi.spyOn(apiClient.workloads, 'redeploy').mockResolvedValue({
      workloadInstanceId: ID,
      state: 'Deploying',
      message: null,
    })

    wrap(<WorkloadCommandButtons id={ID} canManage={true} state="Healthy" />)

    await userEvent.click(screen.getByRole('button', { name: /redeploy/i }))

    const dialog = await screen.findByRole('dialog')
    expect(spy).not.toHaveBeenCalled()

    await userEvent.click(within(dialog).getByRole('button', { name: /redeploy/i }))
    await waitFor(() => expect(spy).toHaveBeenCalledTimes(1))
    expect(spy).toHaveBeenCalledWith(ID)
  })

  it('the Redeploy confirm says what Redeploy does: re-apply in place, replace only a mismatched unbound claim', async () => {
    wrap(<WorkloadCommandButtons id={ID} canManage={true} state="Healthy" />)
    await userEvent.click(screen.getByRole('button', { name: /redeploy/i }))

    const dialog = await screen.findByRole('dialog')
    expect(dialog).toHaveTextContent(/replaced only if that spec differs/i)
    expect(dialog).toHaveTextContent(/pending \(unbound\)/i)
    expect(dialog).toHaveTextContent(/class its manifest names, else the default/i)
    expect(dialog).toHaveTextContent(/a bound claim, a claim adopted from a restore, and a claim whose volume resolves to no class are never replaced/i)
    expect(dialog).not.toHaveTextContent(/recreates the workload/i)
  })

  it('does not fire the command when the confirm dialog is cancelled', async () => {
    const spy = vi.spyOn(apiClient.workloads, 'redeploy').mockResolvedValue({
      workloadInstanceId: ID,
      state: 'Deploying',
      message: null,
    })

    wrap(<WorkloadCommandButtons id={ID} canManage={true} state="Healthy" />)
    await userEvent.click(screen.getByRole('button', { name: /redeploy/i }))
    const dialog = await screen.findByRole('dialog')
    await userEvent.click(within(dialog).getByRole('button', { name: /cancel/i }))

    expect(spy).not.toHaveBeenCalled()
  })

  it('the Pause confirm copy is HONEST about suspend = scaled-to-zero, not "suspends reconciliation"', async () => {
    wrap(<WorkloadCommandButtons id={ID} canManage={true} state="Healthy" />)
    await userEvent.click(screen.getByRole('button', { name: /pause/i }))

    const dialog = await screen.findByRole('dialog')
    expect(dialog).toHaveTextContent(/scaled to zero/i)
    expect(dialog).toHaveTextContent(/stops running/i)
    expect(dialog).not.toHaveTextContent(/suspends reconciliation/i)
  })
})

describe('WorkloadCommandButtons — on-demand scan', () => {
  it('renders a Scan button for a manageable workload and clicking calls apiClient.workloads.scan(id)', async () => {
    const spy = vi.spyOn(apiClient.workloads, 'scan').mockResolvedValue({
      workloadInstanceId: ID,
      state: 'Deploying',
      message: null,
    })

    wrap(<WorkloadCommandButtons id={ID} canManage={true} state="Healthy" kind="scan-per-node" />)

    await userEvent.click(screen.getByTestId('workload-command-scan'))

    await waitFor(() => expect(spy).toHaveBeenCalledTimes(1))
    expect(spy).toHaveBeenCalledWith(ID)
  })

  it('surfaces an informational "no eligible nodes scanned" message on the NoTargets outcome', async () => {
    vi.spyOn(apiClient.workloads, 'scan').mockResolvedValue({
      workloadInstanceId: ID,
      state: 'NoTargets',
      message: 'no eligible nodes scanned',
    })

    wrap(<WorkloadCommandButtons id={ID} canManage={true} state="Healthy" kind="scan-per-node" />)
    await userEvent.click(screen.getByTestId('workload-command-scan'))

    const info = await screen.findByTestId('workload-command-info')
    expect(info).toHaveTextContent(/no eligible nodes scanned/i)
    expect(screen.queryByTestId('workload-command-error')).toBeNull()
  })

  it('surfaces the server "scan already in progress" detail on a 409 (NOT the update-in-progress copy)', async () => {
    const conflict = new ApiError(
      'A scan run is already in progress on this workload instance — the trigger is idempotent and no new run was started.',
      409,
    )
    vi.spyOn(apiClient.workloads, 'scan').mockRejectedValue(conflict)

    wrap(<WorkloadCommandButtons id={ID} canManage={true} state="Healthy" kind="scan-per-node" />)
    await userEvent.click(screen.getByTestId('workload-command-scan'))

    const alert = await screen.findByTestId('workload-command-error')
    expect(alert).toHaveTextContent(/already in progress/i)
    expect(alert).not.toHaveTextContent(/update is in progress/i)
  })

  it.each(['service', 'single-node', 'per-node', null, undefined] as const)(
    'offers no Scan for a workload whose kind is %s',
    (kind) => {
      wrap(<WorkloadCommandButtons id={ID} canManage={true} state="Healthy" kind={kind} />)

      expect(screen.queryByTestId('workload-command-scan')).toBeNull()
      expect(screen.getByTestId('workload-command-restart')).toBeInTheDocument()
    },
  )

  it('offers no Scan for a paused scan-per-node workload', () => {
    wrap(<WorkloadCommandButtons id={ID} canManage={true} state="Suspended" kind="scan-per-node" />)

    expect(screen.queryByTestId('workload-command-scan')).toBeNull()
  })
})

describe('WorkloadCommandButtons — manual provider', () => {
  it('disables restart, redeploy and pause but not scan for a manual-provider workload', () => {
    wrap(<WorkloadCommandButtons id={ID} canManage={true} state="Healthy" kind="scan-per-node" provider="manual" />)

    expect(screen.getByTestId('workload-command-restart')).toBeDisabled()
    expect(screen.getByTestId('workload-command-redeploy')).toBeDisabled()
    expect(screen.getByTestId('workload-command-pause')).toBeDisabled()
    expect(screen.getByTestId('workload-command-scan')).toBeEnabled()
  })

  it('keeps the commands enabled for a managed provider', () => {
    wrap(<WorkloadCommandButtons id={ID} canManage={true} state="Healthy" provider="docker" />)

    expect(screen.getByTestId('workload-command-restart')).toBeEnabled()
  })
})

describe('WorkloadCommandButtons — workload operations switched off', () => {
  afterEach(() => useAuthStore.setState({ status: 'unknown', user: null }))

  it.each([
    { state: 'Healthy', names: ['Restart', 'Redeploy', 'Pause', 'Scan'] },
    { state: 'Suspended', names: ['Resume'] },
  ])('disables every command of a $state workload with the reason', ({ state, names }) => {
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], workloadOperations: false }),
    })

    wrap(<WorkloadCommandButtons id={ID} canManage={true} state={state} kind="scan-per-node" />)

    for (const name of names) {
      expect(screen.getByRole('button', { name })).toBeDisabled()
      expect(screen.getByRole('button', { name })).toHaveAttribute('title', 'Switched off by the deployment')
    }
  })
})
