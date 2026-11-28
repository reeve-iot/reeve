import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { WorkloadRelocateDialog } from './WorkloadRelocateDialog'
import type { RelocatePlanResponse } from '../../../contracts/generated/workloads'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'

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

const PLAN_WITH_NODE_BOUND: RelocatePlanResponse = {
  workloadInstanceId: ID,
  newNodeSelector: { 'kubernetes.io/hostname': 'node-b' },
  nodeBoundVolumes: [
    {
      volumeId: 'zwave-state',
      criticality: 'Critical',
      description: 'Holds the Z-Wave network keys; losing it re-pairs every device from scratch.',
      pvcName: 'pvc-zwave-state',
      boundNode: 'node-a',
    },
  ],
  unverifiedVolumes: [],
}

const PLAN_CLEAR: RelocatePlanResponse = { ...PLAN_WITH_NODE_BOUND, nodeBoundVolumes: [] }

async function openAndPlan() {
  await userEvent.click(screen.getByRole('button', { name: /relocate/i }))
  const dialog = await screen.findByRole('dialog')
  const selector = within(dialog).getByRole('textbox', { name: /node selector/i })
  await userEvent.clear(selector)
  await userEvent.type(selector, 'kubernetes.io/hostname=node-b')
  await userEvent.click(within(dialog).getByRole('button', { name: /plan relocation/i }))
  return dialog
}

describe('WorkloadRelocateDialog — node-bound volumes are a warning, never a gate', () => {
  it('warns about a node-bound volume and executes without any confirmation', async () => {
    vi.spyOn(apiClient.workloads.relocate, 'plan').mockResolvedValue(PLAN_WITH_NODE_BOUND)
    const executeSpy = vi.spyOn(apiClient.workloads.relocate, 'execute').mockResolvedValue({
      workloadInstanceId: ID,
      newNodeSelector: { 'kubernetes.io/hostname': 'node-b' },
      nodeBoundVolumes: PLAN_WITH_NODE_BOUND.nodeBoundVolumes,
      redeployTriggered: true,
    })

    wrap(<WorkloadRelocateDialog id={ID} canApprove={true} />)
    const dialog = await openAndPlan()

    const warning = await within(dialog).findByTestId('relocate-node-bound-warning')
    expect(warning).toHaveClass('MuiAlert-colorWarning')
    expect(within(warning).getByText('zwave-state')).toBeInTheDocument()
    expect(within(warning).getByText('Critical')).toBeInTheDocument()
    expect(within(warning).getByText(/pvc-zwave-state on node node-a/)).toBeInTheDocument()
    expect(within(warning).getByText(/will not start on the new node/i)).toBeInTheDocument()

    expect(within(dialog).queryByRole('checkbox')).toBeNull()
    const executeButton = within(dialog).getByRole('button', { name: /^relocate$/i })
    expect(executeButton).toBeEnabled()

    await userEvent.click(executeButton)
    await waitFor(() => expect(executeSpy).toHaveBeenCalledTimes(1))
    expect(executeSpy).toHaveBeenCalledWith(ID, { nodeSelector: { 'kubernetes.io/hostname': 'node-b' } })

    const done = await within(dialog).findByTestId('workload-relocate-done')
    expect(done).toHaveClass('MuiAlert-colorWarning')
    expect(within(done).getByText(/pvc-zwave-state on node node-a/)).toBeInTheDocument()
    expect(within(dialog).queryByRole('button', { name: /^relocate$/i })).toBeNull()
  })

  it('shows a plain success when no volume stays behind', async () => {
    vi.spyOn(apiClient.workloads.relocate, 'plan').mockResolvedValue(PLAN_CLEAR)
    vi.spyOn(apiClient.workloads.relocate, 'execute').mockResolvedValue({
      workloadInstanceId: ID,
      newNodeSelector: { 'kubernetes.io/hostname': 'node-b' },
      nodeBoundVolumes: [],
      redeployTriggered: true,
    })

    wrap(<WorkloadRelocateDialog id={ID} canApprove={true} />)
    const dialog = await openAndPlan()

    expect(within(dialog).queryByTestId('relocate-node-bound-warning')).toBeNull()
    await userEvent.click(await within(dialog).findByRole('button', { name: /^relocate$/i }))

    const done = await within(dialog).findByTestId('workload-relocate-done')
    expect(done).toHaveClass('MuiAlert-colorSuccess')
    expect(done).toHaveTextContent(/^Relocated\.$/)
  })

  it('renders a clear operator message for an AdoptedClaimNotRelocatable 409 on execute', async () => {
    vi.spyOn(apiClient.workloads.relocate, 'plan').mockResolvedValue(PLAN_CLEAR)
    vi.spyOn(apiClient.workloads.relocate, 'execute').mockRejectedValue(
      new ApiError('conflict', 409, 'AdoptedClaimNotRelocatable', {}),
    )

    wrap(<WorkloadRelocateDialog id={ID} canApprove={true} />)
    const dialog = await openAndPlan()

    await userEvent.click(await within(dialog).findByRole('button', { name: /^relocate$/i }))

    expect(await within(dialog).findByText(/adopted.*claim/i)).toBeInTheDocument()
  })
})

describe('WorkloadRelocateDialog — approve gate', () => {
  it('does not render the relocate action when the operator lacks workloads.approve', () => {
    wrap(<WorkloadRelocateDialog id={ID} canApprove={false} />)
    expect(screen.queryByRole('button', { name: /relocate/i })).toBeNull()
  })
})

describe('WorkloadRelocateDialog — current placement', () => {
  it('shows the current node selector AND seeds the editable field from it', async () => {
    wrap(
      <WorkloadRelocateDialog
        id={ID}
        canApprove
        currentSelector={{ 'kubernetes.io/hostname': 'node-a' }}
      />,
    )
    await userEvent.click(screen.getByRole('button', { name: /relocate workload/i }))
    const dialog = await screen.findByRole('dialog')

    const current = within(dialog).getByTestId('relocate-current-selector')
    expect(current).toHaveTextContent('kubernetes.io/hostname=node-a')

    const input = within(dialog).getByRole('textbox', { name: /node selector/i }) as HTMLTextAreaElement
    expect(input.value).toContain('kubernetes.io/hostname=node-a')
  })

  it('renders no current-placement block and keeps the field blank when the selector is unknown', async () => {
    wrap(<WorkloadRelocateDialog id={ID} canApprove currentSelector={{}} />)
    await userEvent.click(screen.getByRole('button', { name: /relocate workload/i }))
    const dialog = await screen.findByRole('dialog')

    expect(within(dialog).queryByTestId('relocate-current-selector')).toBeNull()
    const input = within(dialog).getByRole('textbox', { name: /node selector/i }) as HTMLTextAreaElement
    expect(input.value).toBe('')
  })
})

describe('WorkloadRelocateDialog — stale-plan reset', () => {
  it('discards a prior plan and its warning when the selector is edited after planning', async () => {
    vi.spyOn(apiClient.workloads.relocate, 'plan').mockResolvedValue(PLAN_WITH_NODE_BOUND)
    wrap(<WorkloadRelocateDialog id={ID} canApprove={true} />)
    const dialog = await openAndPlan()

    expect(await within(dialog).findByText(/Z-Wave network keys/i)).toBeInTheDocument()

    const selector = within(dialog).getByRole('textbox', { name: /node selector/i })
    await userEvent.type(selector, ',tier=fast')

    await waitFor(() =>
      expect(within(dialog).queryByText(/Z-Wave network keys/i)).not.toBeInTheDocument(),
    )
    expect(within(dialog).queryByRole('button', { name: /^relocate$/i })).toBeNull()
  })

  it('drops a plan that answers a selector the operator edited away from while it was in flight', async () => {
    let answer: (plan: RelocatePlanResponse) => void = () => {}
    vi.spyOn(apiClient.workloads.relocate, 'plan').mockReturnValue(
      new Promise<RelocatePlanResponse>((resolve) => {
        answer = resolve
      }),
    )
    wrap(<WorkloadRelocateDialog id={ID} canApprove={true} />)
    const dialog = await openAndPlan()

    await userEvent.type(within(dialog).getByRole('textbox', { name: /node selector/i }), ',tier=fast')
    answer(PLAN_WITH_NODE_BOUND)

    await waitFor(() => expect(within(dialog).getByTestId('workload-relocate-plan')).toBeEnabled())
    expect(within(dialog).queryByTestId('workload-relocate-plan-result')).toBeNull()
    expect(within(dialog).queryByRole('button', { name: /^relocate$/i })).toBeNull()
  })

  it('clears the previous outcome when a new plan is requested', async () => {
    vi.spyOn(apiClient.workloads.relocate, 'plan').mockResolvedValue(PLAN_CLEAR)
    vi.spyOn(apiClient.workloads.relocate, 'execute').mockResolvedValue({
      workloadInstanceId: ID,
      newNodeSelector: { 'kubernetes.io/hostname': 'node-b' },
      nodeBoundVolumes: [],
      redeployTriggered: true,
    })
    wrap(<WorkloadRelocateDialog id={ID} canApprove={true} />)
    const dialog = await openAndPlan()
    await userEvent.click(await within(dialog).findByRole('button', { name: /^relocate$/i }))
    expect(await within(dialog).findByTestId('workload-relocate-done')).toBeInTheDocument()

    await userEvent.click(within(dialog).getByTestId('workload-relocate-plan'))

    await waitFor(() => expect(within(dialog).queryByTestId('workload-relocate-done')).toBeNull())
  })
})

describe('WorkloadRelocateDialog — node-picker writes reeve-iot.dev/* labels', () => {
  it('renders the picker for a kubernetes instance and submits the chosen reeve-iot.dev/* label as the relocate node selector', async () => {
    vi.spyOn(apiClient.workloads.relocate, 'plan').mockResolvedValue({
      workloadInstanceId: ID,
      newNodeSelector: { 'reeve-iot.dev/has-zwave-radio': 'true' },
      nodeBoundVolumes: [],
      unverifiedVolumes: [],
    })
    const executeSpy = vi.spyOn(apiClient.workloads.relocate, 'execute').mockResolvedValue({
      workloadInstanceId: ID,
      newNodeSelector: { 'reeve-iot.dev/has-zwave-radio': 'true' },
      nodeBoundVolumes: [],
      redeployTriggered: true,
    })

    wrap(<WorkloadRelocateDialog id={ID} canApprove />)

    await userEvent.click(screen.getByRole('button', { name: /relocate workload/i }))
    const dialog = await screen.findByRole('dialog')
    const selector = within(dialog).getByRole('textbox', { name: /node selector/i })

    await userEvent.clear(selector)
    await userEvent.type(selector, 'reeve-iot.dev/has-zwave-radio=true')
    await userEvent.click(within(dialog).getByRole('button', { name: /plan relocation/i }))

    await userEvent.click(await within(dialog).findByRole('button', { name: /^relocate$/i }))
    await waitFor(() => expect(executeSpy).toHaveBeenCalledTimes(1))
    expect(executeSpy).toHaveBeenCalledWith(ID, { nodeSelector: { 'reeve-iot.dev/has-zwave-radio': 'true' } })
  })
})

describe('WorkloadRelocateDialog — clearing the pin', () => {
  it('lets the operator clear an existing selector and plan the unpin', async () => {
    const plan = vi.spyOn(apiClient.workloads.relocate, 'plan').mockResolvedValue({
      ...PLAN_CLEAR,
      newNodeSelector: {},
    })

    wrap(<WorkloadRelocateDialog id={ID} canApprove currentSelector={{ 'kubernetes.io/hostname': 'node-a' }} />)
    await userEvent.click(screen.getByRole('button', { name: /relocate workload/i }))
    const dialog = await screen.findByRole('dialog')

    const input = within(dialog).getByRole('textbox', { name: /node selector/i })
    await userEvent.clear(input)

    const planButton = within(dialog).getByTestId('workload-relocate-plan')
    expect(planButton).toBeEnabled()

    await userEvent.click(planButton)
    await waitFor(() => expect(plan).toHaveBeenCalledWith(ID, { nodeSelector: {} }))
  })

  it('says what an empty box will do, so clearing is not a guess', async () => {
    wrap(<WorkloadRelocateDialog id={ID} canApprove currentSelector={{ 'kubernetes.io/hostname': 'node-a' }} />)
    await userEvent.click(screen.getByRole('button', { name: /relocate workload/i }))
    const dialog = await screen.findByRole('dialog')

    await userEvent.clear(within(dialog).getByRole('textbox', { name: /node selector/i }))
    expect(within(dialog).getByText(/removes the node pin/i)).toBeInTheDocument()
  })

  it('still blocks text that parses to nothing, and says why', async () => {
    const plan = vi.spyOn(apiClient.workloads.relocate, 'plan')

    wrap(<WorkloadRelocateDialog id={ID} canApprove currentSelector={{ 'kubernetes.io/hostname': 'node-a' }} />)
    await userEvent.click(screen.getByRole('button', { name: /relocate workload/i }))
    const dialog = await screen.findByRole('dialog')

    const input = within(dialog).getByRole('textbox', { name: /node selector/i })
    await userEvent.clear(input)
    await userEvent.type(input, 'node-a')

    expect(within(dialog).getByTestId('workload-relocate-plan')).toBeDisabled()
    expect(within(dialog).getByText(/must be key=value/i)).toBeInTheDocument()
    expect(plan).not.toHaveBeenCalled()
  })

  it('surfaces the server’s own reason when the selector is refused as an invalid node label', async () => {
    vi.spyOn(apiClient.workloads.relocate, 'plan').mockRejectedValue(
      new ApiError(
        'The node selector is not a valid Kubernetes placement, so it could never be applied: ' +
          "intel.feature.node.kubernetes.io/gpu='true' is not a valid node label: the value is quoted — " +
          'write it bare, without the surrounding quotes.',
        400,
        'InvalidNodeSelector',
      ),
    )

    wrap(<WorkloadRelocateDialog id={ID} canApprove />)
    await userEvent.click(screen.getByRole('button', { name: /relocate workload/i }))
    const dialog = await screen.findByRole('dialog')

    const input = within(dialog).getByRole('textbox', { name: /node selector/i })
    await userEvent.type(input, "intel.feature.node.kubernetes.io/gpu='true'")
    await userEvent.click(within(dialog).getByTestId('workload-relocate-plan'))

    expect(await within(dialog).findByText(/the value is quoted/i)).toBeInTheDocument()
  })
})

describe('WorkloadRelocateDialog with workload operations switched off', () => {
  it('still plans a relocation but disables the execute button', async () => {
    vi.spyOn(apiClient.workloads.relocate, 'plan').mockResolvedValue(PLAN_CLEAR)
    const executeSpy = vi.spyOn(apiClient.workloads.relocate, 'execute')
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], workloadOperations: false }),
    })

    try {
      wrap(<WorkloadRelocateDialog id={ID} canApprove />)
      const dialog = await openAndPlan()

      expect(await within(dialog).findByTestId('workload-relocate-execute')).toBeDisabled()
      expect(within(dialog).getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
      expect(executeSpy).not.toHaveBeenCalled()
    } finally {
      useAuthStore.setState({ status: 'unknown', user: null })
    }
  })
})

describe('WorkloadRelocateDialog — volumes whose binding could not be checked', () => {
  it('lists them as a warning and still offers the relocate', async () => {
    vi.spyOn(apiClient.workloads.relocate, 'plan').mockResolvedValue({
      ...PLAN_CLEAR,
      unverifiedVolumes: [
        { volumeId: 'history', criticality: 'Recoverable', description: '', pvcName: 'pvc-history' },
      ],
    })
    wrap(<WorkloadRelocateDialog id={ID} canApprove={true} />)

    const dialog = await openAndPlan()

    const warning = await within(dialog).findByTestId('relocate-unverified-warning')
    expect(within(warning).getByTestId('relocate-unverified-volume-history')).toHaveTextContent('pvc-history')
    expect(within(dialog).queryByTestId('relocate-node-bound-warning')).toBeNull()
  })
})
