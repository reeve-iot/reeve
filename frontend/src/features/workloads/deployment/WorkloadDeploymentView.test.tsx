import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { apiClient } from '../../../lib/api'
import { useAuthStore } from '../../auth/authStore'
import { buildPluginInstance, buildUser } from '../../../test/fixtures'
import { WorkloadDeploymentView } from './WorkloadDeploymentView'
import type {
  WorkloadInstanceListResponse,
  WorkloadInstanceSummary,
} from '../../../contracts/generated/workloads'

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

const MODULE_INSTANCE_ID = '11111111-1111-1111-1111-111111111111'

function instance(overrides: Partial<WorkloadInstanceSummary>): WorkloadInstanceSummary {
  return {
    id: overrides.id ?? '22222222-2222-2222-2222-222222222222',
    pluginInstanceId: MODULE_INSTANCE_ID,
    pluginTypeId: 'acme/zwave',
    workloadId: overrides.workloadId ?? 'zwave',
    kind: null,
    provider: 'kubernetes',
    state: overrides.state ?? 'Healthy',
    stateReason: overrides.stateReason ?? 'HealthObserved',
    stateMessage: null,
    provisioningPercent: null,
    desiredSpecHash: null,
    appliedSpecHash: null,
    degradations: [],
    observeOnly: false,
    restartCount: 0,
    lastHealthyAtUtc: null,
    resolvedParameters: overrides.resolvedParameters ?? { LOG_LEVEL: 'info', devicePath: '/dev/ttyUSB0' },
    ...overrides,
  }
}

function stubReads(list: WorkloadInstanceListResponse) {
  vi.spyOn(apiClient.workloads, 'list').mockResolvedValue(list)
  vi.spyOn(apiClient.workloads, 'detail').mockResolvedValue({
    instance: list.instances[0],
    status: null,
    recentEvents: [],
    reservedParameters: [],
  })
  vi.spyOn(apiClient.workloads, 'logs').mockResolvedValue({
    providerAvailable: true,
    lines: [],
    truncated: false,
    message: null,
  })
  vi.spyOn(apiClient.workloads, 'volumes').mockResolvedValue({
    providerAvailable: false,
    volumes: [],
    message: null,
  })
  vi.spyOn(apiClient.workloads.updates, 'parked').mockResolvedValue(null)
  vi.spyOn(apiClient.workloads.updates, 'list').mockResolvedValue({
    pluginInstanceId: MODULE_INSTANCE_ID,
    activeIntentId: null,
    intents: [],
  })
}

describe('WorkloadDeploymentView — worst-first ordering', () => {
  it('orders the workload panels worst state first', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
    const healthyFirst = instance({
      id: '22222222-2222-2222-2222-222222222222',
      workloadId: 'aaa-healthy',
      state: 'Healthy',
    })
    const failed = instance({
      id: '33333333-3333-3333-3333-333333333333',
      workloadId: 'zzz-failed',
      state: 'Failed',
    })
    stubReads({
      instances: [healthyFirst, failed],
      pluginHealth: [{ pluginInstanceId: MODULE_INSTANCE_ID, aggregateState: 'Failed', anySuspended: false }],
    })

    wrap(<WorkloadDeploymentView moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={vi.fn()} />)

    await screen.findByTestId('workload-instance-panel-zzz-failed')
    const panels = screen.getAllByTestId(/^workload-instance-panel-/)
    expect(panels[0]).toHaveAttribute('data-testid', 'workload-instance-panel-zzz-failed')
    expect(panels[1]).toHaveAttribute('data-testid', 'workload-instance-panel-aaa-healthy')
  })
})

const DEPLOYMENT_MANIFEST_JSON = JSON.stringify({
  deployment: {
    schemaVersion: 1,
    workloads: [
      {
        id: 'zwave',
        parameters: [
          { name: 'LOG_LEVEL', type: 'text', displayName: 'Log level' },
          { name: 'devicePath', type: 'devicePath', displayName: 'Serial device' },
          { name: 'existingClaim.data', type: 'text', displayName: 'Existing claim' },
        ],
      },
    ],
  },
})

function stubInstance(overrides: { manifestJson?: string | null } = {}) {
  vi.spyOn(apiClient.plugins, 'getInstance').mockResolvedValue(buildPluginInstance({
    id: MODULE_INSTANCE_ID,
    pluginTypeId: 'acme/zwave',
    pluginDisplayName: 'Z-Wave',
    displayName: 'My Z-Wave',
    isEnabled: true,
    healthStatus: 'Healthy',
    lastSuccessfulCheckAtUtc: null,
    healthMessage: null,
    replicaId: null,
    createdAtUtc: new Date('2026-01-01').toISOString(),
    config: { LOG_LEVEL: 'info', devicePath: '/dev/ttyUSB0' },
    installedVersion: null,
    healthReplicaId: null,
    updateAvailable: false,
    restartReason: null,
    hostUpgradeReason: null,
    artifactRejectedReason: null,
    manifestJson: 'manifestJson' in overrides ? (overrides.manifestJson ?? null) : DEPLOYMENT_MANIFEST_JSON,
  }))
}

const WORKLOAD_INSTANCE_ID = '22222222-2222-2222-2222-222222222222'

describe('WorkloadDeploymentView — day-2 parameter form is per WORKLOAD instance', () => {
  it('renders the editable deployment parameters (scoped to the workload) and excludes existingClaim.*', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
    stubReads({
      instances: [instance({ id: WORKLOAD_INSTANCE_ID, workloadId: 'zwave' })],
      pluginHealth: [{ pluginInstanceId: MODULE_INSTANCE_ID, aggregateState: 'Healthy', anySuspended: false }],
    })
    stubInstance()

    wrap(<WorkloadDeploymentView moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={vi.fn()} />)

    await userEvent.click(await screen.findByTestId(`workload-parameters-toggle-${WORKLOAD_INSTANCE_ID}`))

    await screen.findByTestId(`workload-parameter-edit-form-${WORKLOAD_INSTANCE_ID}`)
    expect(screen.getByTestId('param-field-LOG_LEVEL')).toBeInTheDocument()
    expect(screen.getByTestId('param-field-devicePath')).toBeInTheDocument()
    expect(screen.queryByTestId('param-field-existingClaim.data')).toBeNull()
    expect(
      screen.queryByText(/No editable deployment parameters are available/i),
    ).toBeNull()
  })

  it('seeds currentValues from the workload instance resolvedParameters (not the plugin config)', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
    stubReads({
      instances: [
        instance({
          id: WORKLOAD_INSTANCE_ID,
          workloadId: 'zwave',
          resolvedParameters: { LOG_LEVEL: 'trace', devicePath: '/dev/ttyACM9' },
        }),
      ],
      pluginHealth: [{ pluginInstanceId: MODULE_INSTANCE_ID, aggregateState: 'Healthy', anySuspended: false }],
    })
    stubInstance()

    wrap(<WorkloadDeploymentView moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={vi.fn()} />)

    await userEvent.click(await screen.findByTestId(`workload-parameters-toggle-${WORKLOAD_INSTANCE_ID}`))
    await screen.findByTestId(`workload-parameter-edit-form-${WORKLOAD_INSTANCE_ID}`)

    const logLevel = within(screen.getByTestId('param-field-LOG_LEVEL')).getByRole('textbox') as HTMLInputElement
    expect(logLevel.value).toBe('trace')
  })

  it('PUTs the parameter map to the WORKLOAD-INSTANCE id, not the pluginInstanceId', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
    stubReads({
      instances: [instance({ id: WORKLOAD_INSTANCE_ID, workloadId: 'zwave' })],
      pluginHealth: [{ pluginInstanceId: MODULE_INSTANCE_ID, aggregateState: 'Healthy', anySuspended: false }],
    })
    stubInstance()
    const update = vi.spyOn(apiClient.workloads, 'updateParameters').mockResolvedValue(undefined)

    wrap(<WorkloadDeploymentView moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={vi.fn()} />)

    await userEvent.click(await screen.findByTestId(`workload-parameters-toggle-${WORKLOAD_INSTANCE_ID}`))
    await userEvent.click(await screen.findByTestId(`workload-param-save-${WORKLOAD_INSTANCE_ID}`))

    await waitFor(() => expect(update).toHaveBeenCalledTimes(1))
    expect(update.mock.calls[0][0]).toBe(WORKLOAD_INSTANCE_ID)
    expect(update.mock.calls[0][0]).not.toBe(MODULE_INSTANCE_ID)
  })

  it('shows the empty-state placeholder when the instance carries no deployment manifest (null manifestJson)', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
    stubReads({
      instances: [instance({ id: WORKLOAD_INSTANCE_ID, workloadId: 'zwave' })],
      pluginHealth: [{ pluginInstanceId: MODULE_INSTANCE_ID, aggregateState: 'Healthy', anySuspended: false }],
    })
    stubInstance({ manifestJson: null })

    wrap(<WorkloadDeploymentView moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={vi.fn()} />)

    await userEvent.click(await screen.findByTestId(`workload-parameters-toggle-${WORKLOAD_INSTANCE_ID}`))
    expect(
      await screen.findByText(/No editable deployment parameters are available/i),
    ).toBeInTheDocument()
    expect(screen.queryByTestId(`workload-parameter-edit-form-${WORKLOAD_INSTANCE_ID}`)).toBeNull()
  })
})

describe('WorkloadDeploymentView — parameter edit 409', () => {
  it('surfaces the "update in progress" message when the parameter PUT returns a 409 conflict', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
    stubReads({
      instances: [instance({ id: WORKLOAD_INSTANCE_ID, workloadId: 'zwave' })],
      pluginHealth: [{ pluginInstanceId: MODULE_INSTANCE_ID, aggregateState: 'Healthy', anySuspended: false }],
    })
    stubInstance()
    const { ApiError } = await import('../../../lib/http')
    vi.spyOn(apiClient.workloads, 'updateParameters').mockRejectedValue(
      new ApiError('conflict', 409, undefined, {
        workloadInstanceId: WORKLOAD_INSTANCE_ID,
        activeIntentId: '44444444-4444-4444-4444-444444444444',
        message: 'An update intent is active.',
      }),
    )

    wrap(<WorkloadDeploymentView moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={vi.fn()} />)

    await userEvent.click(await screen.findByTestId(`workload-parameters-toggle-${WORKLOAD_INSTANCE_ID}`))
    const save = await screen.findByTestId(`workload-param-save-${WORKLOAD_INSTANCE_ID}`)
    await userEvent.click(save)

    await waitFor(() => {
      expect(screen.getByTestId(`workload-parameters-error-${WORKLOAD_INSTANCE_ID}`)).toHaveTextContent(
        /update is in progress/i,
      )
    })
  })
})

describe('WorkloadDeploymentView — a refused save is shown beside Save', () => {
  it('renders the refusal in the form, directly above the Save button, not above the whole form', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
    stubReads({
      instances: [instance({ id: WORKLOAD_INSTANCE_ID, workloadId: 'zwave' })],
      pluginHealth: [{ pluginInstanceId: MODULE_INSTANCE_ID, aggregateState: 'Healthy', anySuspended: false }],
    })
    stubInstance()
    const { ApiError } = await import('../../../lib/http')
    vi.spyOn(apiClient.workloads, 'updateParameters').mockRejectedValue(
      new ApiError('refused', 400, undefined, { title: 'Refused', detail: 'The network gate refused this edit.' }),
    )

    wrap(<WorkloadDeploymentView moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={vi.fn()} />)

    await userEvent.click(await screen.findByTestId(`workload-parameters-toggle-${WORKLOAD_INSTANCE_ID}`))
    await userEvent.click(await screen.findByTestId(`workload-param-save-${WORKLOAD_INSTANCE_ID}`))

    const error = await screen.findByTestId(`workload-parameters-error-${WORKLOAD_INSTANCE_ID}`)
    const form = screen.getByTestId(`workload-parameter-edit-form-${WORKLOAD_INSTANCE_ID}`)
    const field = screen.getByTestId('param-field-LOG_LEVEL')
    const save = screen.getByTestId(`workload-param-save-${WORKLOAD_INSTANCE_ID}`)
    expect(form).toContainElement(error)
    expect(field.compareDocumentPosition(error) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    expect(error.compareDocumentPosition(save) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  })
})

describe('WorkloadDeploymentView — Relocate current placement', () => {
  it('threads the manifest + resolved params so the Relocate dialog shows the current nodeSelector', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage', 'workloads.approve']))
    const manifestJson = JSON.stringify({
      deployment: {
        schemaVersion: 1,
        workloads: [
          {
            id: 'zwave',
            parameters: [
              { name: 'LOG_LEVEL', type: 'text', displayName: 'Log level' },
              { name: 'placement', type: 'nodeSelector', displayName: 'Node placement' },
            ],
          },
        ],
      },
    })
    stubReads({
      instances: [
        instance({
          id: WORKLOAD_INSTANCE_ID,
          workloadId: 'zwave',
          provider: 'kubernetes',
          resolvedParameters: { LOG_LEVEL: 'info', placement: 'kubernetes.io/hostname=node-a' },
        }),
      ],
      pluginHealth: [{ pluginInstanceId: MODULE_INSTANCE_ID, aggregateState: 'Healthy', anySuspended: false }],
    })
    stubInstance({ manifestJson })

    wrap(<WorkloadDeploymentView moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={vi.fn()} />)

    await userEvent.click(await screen.findByTestId('workload-relocate-open'))
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByTestId('relocate-current-selector')).toHaveTextContent(
      'kubernetes.io/hostname=node-a',
    )
    const input = within(dialog).getByRole('textbox', { name: /node selector/i }) as HTMLTextAreaElement
    expect(input.value).toContain('kubernetes.io/hostname=node-a')
  })
})

describe('WorkloadDeploymentView — permission gating', () => {
  it('hides the parameter edit section and command buttons for a non-manager', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.read']))
    stubReads({
      instances: [instance({})],
      pluginHealth: [{ pluginInstanceId: MODULE_INSTANCE_ID, aggregateState: 'Healthy', anySuspended: false }],
    })

    wrap(<WorkloadDeploymentView moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={vi.fn()} />)

    await screen.findByTestId('workload-instance-panel-zwave')
    expect(screen.queryByTestId('workload-parameters-toggle')).toBeNull()
    const panel = screen.getByTestId('workload-instance-panel-zwave')
    expect(within(panel).queryByTestId('workload-command-restart')).toBeNull()
  })
})

describe('WorkloadDeploymentView — the reserved network descriptors reach the edit form', () => {
  it('renders the network-mode control from the workload detail read, for a manifest declaring no network parameter', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage', 'workloads.approve']))
    const only = instance({
      id: WORKLOAD_INSTANCE_ID,
      workloadId: 'zwave',
      resolvedParameters: { LOG_LEVEL: 'info', 'network.mode': 'cluster' },
    })
    stubReads({
      instances: [only],
      pluginHealth: [{ pluginInstanceId: MODULE_INSTANCE_ID, aggregateState: 'Healthy', anySuspended: false }],
    })
    vi.spyOn(apiClient.workloads, 'detail').mockResolvedValue({
      instance: only,
      status: null,
      recentEvents: [],
      reservedParameters: [
        {
          name: 'network.mode',
          type: 'enum',
          enumValues: ['cluster', 'hostNetwork', 'operatorNetwork'],
          default: 'cluster',
          hint: null,
          applicableModes: ['cluster', 'hostNetwork', 'operatorNetwork'],
          providerApplicable: true,
          renderable: true,
        },
      ],
    })
    stubInstance()

    wrap(<WorkloadDeploymentView moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={vi.fn()} />)

    await userEvent.click(await screen.findByTestId(`workload-parameters-toggle-${WORKLOAD_INSTANCE_ID}`))
    await screen.findByTestId(`workload-parameter-edit-form-${WORKLOAD_INSTANCE_ID}`)

    expect(await screen.findByTestId('param-field-network.mode')).toBeInTheDocument()
    expect(screen.getByTestId('param-field-network.mode-option-operatorNetwork')).toBeInTheDocument()
  })

  it('still renders the declared parameters when the detail read fails (the projection never blocks an edit)', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage', 'workloads.approve']))
    stubReads({
      instances: [instance({ id: WORKLOAD_INSTANCE_ID, workloadId: 'zwave' })],
      pluginHealth: [{ pluginInstanceId: MODULE_INSTANCE_ID, aggregateState: 'Healthy', anySuspended: false }],
    })
    vi.spyOn(apiClient.workloads, 'detail').mockRejectedValue(new Error('detail unavailable'))
    stubInstance()

    wrap(<WorkloadDeploymentView moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={vi.fn()} />)

    await userEvent.click(await screen.findByTestId(`workload-parameters-toggle-${WORKLOAD_INSTANCE_ID}`))
    await screen.findByTestId(`workload-parameter-edit-form-${WORKLOAD_INSTANCE_ID}`)

    expect(screen.getByTestId('param-field-LOG_LEVEL')).toBeInTheDocument()
    await waitFor(() => expect(screen.queryByTestId('param-field-network.mode')).toBeNull())
  })
})

describe('WorkloadDeploymentView — forget result', () => {
  it('keeps the left-behind dialog open after the list refetch drops the forgotten row', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
    const stuck = instance({ workloadId: 'bridge', state: 'Terminating', stateReason: 'Uninstalling' })
    stubReads({ instances: [stuck], pluginHealth: [] })
    vi.spyOn(apiClient.workloads, 'forgetAvailability').mockResolvedValue({
      workloadInstanceId: stuck.id,
      available: true,
      eligibleAtUtc: null,
      reason: null,
    })
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
    vi.spyOn(apiClient.workloads, 'forget').mockImplementation(async () => {
      vi.spyOn(apiClient.workloads, 'list').mockResolvedValue({ instances: [], pluginHealth: [] })
      void qc.invalidateQueries({ queryKey: ['workloads'] })
      return {
        workloadInstanceId: stuck.id,
        pluginInstanceId: MODULE_INSTANCE_ID,
        pluginTypeId: 'acme/zwave',
        workloadId: 'bridge',
        provider: 'docker',
        retention: 'RetainAll',
        terminatingSinceUtc: '2026-11-21T10:00:00Z',
        lastTeardownMessage: null,
        volumes: [{ volumeId: 'state', resourceName: 'reeve-bridge-state' }],
        restoreClaims: [],
        credentialRevokeError: null,
      }
    })
    const onForgotten = vi.fn()
    render(
      <AppThemeProvider>
        <QueryClientProvider client={qc}>
          <WorkloadDeploymentView moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={vi.fn()} onForgotten={onForgotten} />
        </QueryClientProvider>
      </AppThemeProvider>,
    )

    await userEvent.click(await screen.findByTestId('workload-forget-button'))
    const confirm = await screen.findByRole('dialog')
    await userEvent.click(within(confirm).getByRole('button', { name: /forget workload/i }))

    const result = await screen.findByTestId('workload-forget-result')
    await waitFor(() => expect(screen.queryByTestId('workload-instance-panel-bridge')).not.toBeInTheDocument())
    expect(result).toHaveTextContent('reeve-bridge-state')
    expect(result).toHaveTextContent(stuck.id)
    expect(result).toHaveTextContent('RetainAll')
    expect(onForgotten).not.toHaveBeenCalled()

    await userEvent.click(within(result).getByRole('button', { name: /close/i }))
    expect(onForgotten).toHaveBeenCalledTimes(1)
  })

  it('keeps the left-behind dialog open when the list refetch after a forget fails', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
    const stuck = instance({ workloadId: 'bridge', state: 'Terminating', stateReason: 'Uninstalling' })
    stubReads({ instances: [stuck], pluginHealth: [] })
    vi.spyOn(apiClient.workloads, 'forgetAvailability').mockResolvedValue({
      workloadInstanceId: stuck.id,
      available: true,
      eligibleAtUtc: null,
      reason: null,
    })
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
    vi.spyOn(apiClient.workloads, 'forget').mockImplementation(async () => {
      vi.spyOn(apiClient.workloads, 'list').mockRejectedValue(new Error('list unavailable'))
      void qc.invalidateQueries({ queryKey: ['workloads'] })
      return {
        workloadInstanceId: stuck.id,
        pluginInstanceId: MODULE_INSTANCE_ID,
        pluginTypeId: 'acme/zwave',
        workloadId: 'bridge',
        provider: 'docker',
        retention: 'RetainAll',
        terminatingSinceUtc: '2026-11-21T10:00:00Z',
        lastTeardownMessage: null,
        volumes: [{ volumeId: 'state', resourceName: 'reeve-bridge-state' }],
        restoreClaims: [],
        credentialRevokeError: null,
      }
    })
    const onForgotten = vi.fn()
    render(
      <AppThemeProvider>
        <QueryClientProvider client={qc}>
          <WorkloadDeploymentView moduleInstanceId={MODULE_INSTANCE_ID} onReviewUpdate={vi.fn()} onForgotten={onForgotten} />
        </QueryClientProvider>
      </AppThemeProvider>,
    )

    await userEvent.click(await screen.findByTestId('workload-forget-button'))
    const confirm = await screen.findByRole('dialog')
    await userEvent.click(within(confirm).getByRole('button', { name: /forget workload/i }))

    const result = await screen.findByTestId('workload-forget-result')
    await screen.findByText('list unavailable')
    expect(result).toHaveTextContent('reeve-bridge-state')
    expect(result).toHaveTextContent(stuck.id)
    expect(result).toHaveTextContent('RetainAll')
    expect(onForgotten).not.toHaveBeenCalled()

    await userEvent.click(within(result).getByRole('button', { name: /close/i }))
    expect(onForgotten).toHaveBeenCalledTimes(1)
  })
})
