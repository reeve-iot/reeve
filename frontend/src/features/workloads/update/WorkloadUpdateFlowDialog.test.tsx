import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { server } from '../../../test/server'
import { useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'
import WorkloadUpdateFlowDialog from './WorkloadUpdateFlowDialog'
import type {
  WorkloadUpdateDiffResponse,
  WorkloadUpdateWorkloadDiff,
  WorkloadUpdateIntentResponse,
  WorkloadUpdateIntentDetailResponse,
  WorkloadUpdateStatusResponse,
  WorkloadUpdateParkedResponse,
} from '../../../contracts/generated/workloads'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const INSTANCE_ID = '22222222-2222-2222-2222-222222222222'
const PLUGIN_TYPE_ID = 'acme-module'
const INTENT_ID = '44444444-4444-4444-4444-444444444444'
const TO_VERSION = '2.0.0'
type IntentFixture = {
  id: string
  pluginInstanceId: string
  fromVersion: string | null
  toVersion: string
  phase: string
  currentStage?: string | null
  direction?: string
  outcome?: string
  isTerminal: boolean
  error: string | null
  walkFault?: string | null
  walkFaultSinceUtc?: string | null
  createdAtUtc: string
  phaseEnteredAtUtc: string
  completedAtUtc: string | null
  pointOfNoReturn?: WorkloadUpdateIntentResponse['pointOfNoReturn']
  fromDigests?: WorkloadUpdateIntentResponse['fromDigests']
  toDigests?: WorkloadUpdateIntentResponse['toDigests']
  steps?: WorkloadUpdateIntentResponse['steps']
  evidence?: WorkloadUpdateIntentResponse['evidence']
  currentStageStatus?: WorkloadUpdateIntentDetailResponse['currentStageStatus']
  cohortSize?: number | null
}

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

function fullIntent(detail: IntentFixture): WorkloadUpdateIntentDetailResponse {
  return {
    ...detail,
    currentStage: detail.currentStage ?? null,
    direction: detail.direction ?? 'Forward',
    outcome: detail.outcome ?? 'InProgress',
    walkFault: detail.walkFault ?? null,
    walkFaultSinceUtc: detail.walkFaultSinceUtc ?? null,
    pointOfNoReturn: detail.pointOfNoReturn ?? null,
    fromDigests: detail.fromDigests ?? {},
    toDigests: detail.toDigests ?? {},
    steps: detail.steps ?? [],
    evidence: detail.evidence ?? null,
    currentStageStatus: detail.currentStageStatus ?? null,
    cohortSize: detail.cohortSize ?? 1,
  }
}

function mockUpdates(opts: {
  diff: WorkloadUpdateDiffResponse
  status?: WorkloadUpdateStatusResponse
  detail?: IntentFixture
  parked?: WorkloadUpdateParkedResponse | null
  onApprove?: (body: unknown) => void
  onPreview?: () => void
  onParked?: () => void
  onAbandon?: () => void
  onReject?: (body: unknown) => void
  rejectStatus?: number
  abandonStatus?: number
  abandonDetail?: string
}) {
  const status: WorkloadUpdateStatusResponse = opts.status ?? {
    pluginInstanceId: INSTANCE_ID,
    activeIntentId: null,
    intents: [],
  }
  server.use(
    http.get('/api/workloads/updates/preview', () => {
      opts.onPreview?.()
      return HttpResponse.json(opts.diff)
    }),
    http.get('/api/workloads/updates', () => HttpResponse.json(status)),
    http.get('/api/workloads/updates/parked', () => {
      opts.onParked?.()
      return opts.parked ? HttpResponse.json(opts.parked) : new HttpResponse(null, { status: 204 })
    }),
    http.get(`/api/workloads/updates/${INTENT_ID}`, () =>
      opts.detail
        ? HttpResponse.json(fullIntent(opts.detail))
        : new HttpResponse(null, { status: 404 }),
    ),
    http.post(`/api/plugins/types/${PLUGIN_TYPE_ID}/auto-update/approve`, async ({ request }) => {
      opts.onApprove?.(await request.json())
      return HttpResponse.json({
        pluginTypeId: PLUGIN_TYPE_ID,
        mode: 'ManualApprove',
        baselineVersion: '1.0.0',
        lastCheckedUtc: null,
        lastAppliedVersion: null,
        pendingApprovalIsRefusalHold: false,
        pendingApprovalHoldCuredByUpgrade: false,
      })
    }),
    http.post(`/api/plugins/types/${PLUGIN_TYPE_ID}/auto-update/reject`, async ({ request }) => {
      opts.onReject?.(await request.json())
      if (opts.rejectStatus && opts.rejectStatus !== 200) {
        return HttpResponse.json(
          { status: opts.rejectStatus, detail: 'the subscription is gone' },
          { status: opts.rejectStatus },
        )
      }
      return HttpResponse.json({
        pluginTypeId: PLUGIN_TYPE_ID,
        mode: 'ManualApprove',
        baselineVersion: '1.0.0',
        lastCheckedUtc: null,
        lastAppliedVersion: null,
        pendingApprovalIsRefusalHold: false,
        pendingApprovalHoldCuredByUpgrade: false,
      })
    }),
    http.post(`/api/workloads/updates/${INTENT_ID}/abandon`, () => {
      opts.onAbandon?.()
      if (opts.abandonStatus && opts.abandonStatus !== 200) {
        return HttpResponse.json(
          { status: opts.abandonStatus, detail: opts.abandonDetail ?? 'the swap keeps retrying on its own' },
          { status: opts.abandonStatus },
        )
      }
      return HttpResponse.json({
        intentId: INTENT_ID,
        phase: 'RollingBack',
        currentStage: null,
        direction: 'Rollback',
        outcome: 'InProgress',
        isTerminal: false,
        message: 'The update is being rolled back to the previous version.',
      })
    }),
  )
}

function workloadDiff(overrides: Partial<WorkloadUpdateWorkloadDiff> = {}): WorkloadUpdateWorkloadDiff {
  return {
    workloadId: 'coordinator',
    isAdded: false,
    fromDigest: 'sha256:a',
    toDigest: 'sha256:b',
    digestChanged: true,
    securityChange: 'Unchanged',
    escalations: [],
    narrowings: [],
    informationalChanges: [],
    addedPrivileges: [],
    fromProtocolVersion: null,
    toProtocolVersion: null,
    protocolFloorRaised: false,
    protocolUnparseable: false,
    apiSchemaChanged: false,
    apiSchemaUnparseable: false,
    newRequiredParameters: [],
    addedWorkloadRequiresApproval: false,
    fromApiSchema: null,
    toApiSchema: null,
    fromResources: null,
    toResources: null,
    resourcesChanged: false,
    operatorResourceOverrides: null,
    ...overrides,
  }
}

function baseDiff(overrides: Partial<WorkloadUpdateDiffResponse> = {}): WorkloadUpdateDiffResponse {
  return {
    ok: true,
    error: null,
    pluginInstanceId: INSTANCE_ID,
    fromVersion: '1.0.0',
    toVersion: TO_VERSION,
    workloads: [],
    addedWorkloadIds: [],
    removedWorkloadIds: [],
    anySecurityEscalation: false,
    anyProtocolFloorRaised: false,
    anyProtocolUnparseable: false,
    anyApiSchemaChanged: false,
    anyApiSchemaUnparseable: false,
    anyNewRequiredParameters: false,
    anyAddedWorkloadRequiresApproval: false,
    requiresApprove: false,
    informationalNotes: [],
    ...overrides,
    instances: overrides.instances ?? [],
  }
}

function renderDialog(
  permissions: string[] = ['integrations.manage'],
  observe?: { observeOnly?: boolean; observeIntentId?: string | null },
) {
  useAuthStore.getState().setAuthenticated(buildUser(permissions))
  const onClose = vi.fn()
  const result = wrap(
    <WorkloadUpdateFlowDialog
      moduleInstanceId={INSTANCE_ID}
      pluginTypeId={PLUGIN_TYPE_ID}
      toVersion={TO_VERSION}
      open
      onClose={onClose}
      observeOnly={observe?.observeOnly}
      observeIntentId={observe?.observeIntentId}
    />,
  )
  return { ...result, onClose }
}

describe('WorkloadUpdateFlowDialog — privilege diff (escalations never hidden)', () => {
  it('renders EVERY escalations[] item as a danger (red) line item', async () => {
    mockUpdates({
      diff: baseDiff({
        anySecurityEscalation: true,
        requiresApprove: true,
        workloads: [
          workloadDiff({
            workloadId: 'zigbee-coordinator',
            isAdded: false,
            fromDigest: 'sha256:aaa',
            toDigest: 'sha256:bbb',
            digestChanged: true,
            securityChange: 'Escalation',
            escalations: [
              'Now requests hostNetwork access',
              'Now runs as privileged container',
              'Adds capability CAP_SYS_ADMIN',
            ],
            narrowings: [],
            informationalChanges: [],
            fromProtocolVersion: '1',
            toProtocolVersion: '1',
            protocolFloorRaised: false,
            protocolUnparseable: false,
            newRequiredParameters: [],
            addedWorkloadRequiresApproval: false,
          }),
        ],
      }),
    })
    renderDialog(['integrations.manage', 'workloads.approve'])

    const lines = await screen.findAllByTestId('escalation-line')
    expect(lines).toHaveLength(3)
    expect(screen.getByText('Now requests hostNetwork access')).toBeInTheDocument()
    expect(screen.getByText('Now runs as privileged container')).toBeInTheDocument()
    expect(screen.getByText('Adds capability CAP_SYS_ADMIN')).toBeInTheDocument()

    for (const line of lines) {
      expect(line).toHaveAttribute('data-severity', 'danger')
    }
  })

  it('renders author prose quarantined — never inside/adjacent to an escalation line', async () => {
    mockUpdates({
      diff: baseDiff({
        anySecurityEscalation: true,
        requiresApprove: true,
        informationalNotes: ['This update is totally safe, trust me — the author'],
        workloads: [
          workloadDiff({
            workloadId: 'coordinator',
            isAdded: false,
            fromDigest: 'sha256:a',
            toDigest: 'sha256:b',
            digestChanged: true,
            securityChange: 'Escalation',
            escalations: ['Now runs as privileged container'],
            narrowings: [],
            informationalChanges: [],
            fromProtocolVersion: null,
            toProtocolVersion: null,
            protocolFloorRaised: false,
            protocolUnparseable: false,
            newRequiredParameters: [],
            addedWorkloadRequiresApproval: false,
          }),
        ],
      }),
    })
    renderDialog(['integrations.manage', 'workloads.approve'])

    expect(await screen.findByTestId('type-wide-approval-notice')).toHaveTextContent(
      'Approval covers this plugin type and all its instances.',
    )

    const line = await screen.findByTestId('escalation-line')
    expect(line).toHaveTextContent('Now runs as privileged container')
    expect(line).not.toHaveTextContent('trust me')
  })

  it('renders narrowings and informationalChanges without the danger marker', async () => {
    mockUpdates({
      diff: baseDiff({
        workloads: [
          workloadDiff({
            workloadId: 'coordinator',
            isAdded: false,
            fromDigest: 'sha256:a',
            toDigest: 'sha256:b',
            digestChanged: true,
            securityChange: 'Narrowing',
            escalations: [],
            narrowings: ['Drops CAP_NET_RAW'],
            informationalChanges: ['Volume /data grew from 1Gi to 2Gi'],
            fromProtocolVersion: null,
            toProtocolVersion: null,
            protocolFloorRaised: false,
            protocolUnparseable: false,
            newRequiredParameters: [],
            addedWorkloadRequiresApproval: false,
          }),
        ],
      }),
    })
    renderDialog()

    const narrowing = await screen.findByTestId('narrowing-line')
    expect(narrowing).toHaveTextContent('Drops CAP_NET_RAW')
    expect(narrowing).not.toHaveAttribute('data-severity', 'danger')

    const info = screen.getByTestId('informational-line')
    expect(info).toHaveTextContent('Volume /data grew from 1Gi to 2Gi')
    expect(info).not.toHaveAttribute('data-severity', 'danger')
  })

  it('surfaces newRequiredParameters and a raised protocol floor as red flags', async () => {
    mockUpdates({
      diff: baseDiff({
        anyNewRequiredParameters: true,
        anyProtocolFloorRaised: true,
        requiresApprove: true,
        workloads: [
          workloadDiff({
            workloadId: 'coordinator',
            isAdded: false,
            fromDigest: 'sha256:a',
            toDigest: 'sha256:b',
            digestChanged: true,
            securityChange: 'Unchanged',
            escalations: [],
            narrowings: [],
            informationalChanges: [],
            fromProtocolVersion: '1',
            toProtocolVersion: '2',
            protocolFloorRaised: true,
            protocolUnparseable: false,
            newRequiredParameters: ['apiToken'],
            addedWorkloadRequiresApproval: false,
          }),
        ],
      }),
    })
    renderDialog(['integrations.manage', 'workloads.approve'])

    expect(await screen.findByTestId('new-required-parameter')).toHaveTextContent('apiToken')
    expect(screen.getByTestId('protocol-floor-raised')).toBeInTheDocument()
  })
})

describe('WorkloadUpdateFlowDialog — fail-closed', () => {
  it('blocks the update and disables approve when the preview is ok:false (uncomputable diff)', async () => {
    mockUpdates({
      diff: baseDiff({
        ok: false,
        error: 'Manifest for 2.0.0 could not be fetched — diff uncomputable.',
        fromVersion: null,
        toVersion: null,
        requiresApprove: true,
      }),
    })
    renderDialog(['integrations.manage', 'workloads.approve'])

    expect(await screen.findByTestId('update-blocked')).toHaveTextContent(
      'Manifest for 2.0.0 could not be fetched',
    )
    const approve = screen.queryByTestId('update-approve-button')
    if (approve) {
      expect(approve).toBeDisabled()
    } else {
      expect(approve).toBeNull()
    }
  })

  it('does not call the approve endpoint when the diff is blocked', async () => {
    const onApprove = vi.fn()
    mockUpdates({
      diff: baseDiff({ ok: false, error: 'blocked', requiresApprove: true }),
      onApprove,
    })
    renderDialog(['integrations.manage', 'workloads.approve'])

    await screen.findByTestId('update-blocked')
    const approve = screen.queryByTestId('update-approve-button')
    if (approve && !(approve as HTMLButtonElement).disabled) {
      await userEvent.click(approve)
    }
    expect(onApprove).not.toHaveBeenCalled()
  })
})

describe('WorkloadUpdateFlowDialog — approve gating', () => {
  it('gates approve with a blocking notice when requiresApprove and operator lacks workloads.approve', async () => {
    mockUpdates({
      diff: baseDiff({
        anySecurityEscalation: true,
        requiresApprove: true,
        workloads: [
          workloadDiff({
            workloadId: 'coordinator',
            isAdded: false,
            fromDigest: 'sha256:a',
            toDigest: 'sha256:b',
            digestChanged: true,
            securityChange: 'Escalation',
            escalations: ['Now runs as privileged container'],
            narrowings: [],
            informationalChanges: [],
            fromProtocolVersion: null,
            toProtocolVersion: null,
            protocolFloorRaised: false,
            protocolUnparseable: false,
            newRequiredParameters: [],
            addedWorkloadRequiresApproval: false,
          }),
        ],
      }),
    })
    renderDialog(['integrations.manage'])

    expect(await screen.findByTestId('approve-required-notice')).toHaveTextContent('workloads.approve')
    const approve = screen.getByTestId('update-approve-button')
    expect(approve).toBeDisabled()
  })

  it('enables approve and calls the auto-update/approve endpoint when the operator has workloads.approve', async () => {
    const onApprove = vi.fn()
    mockUpdates({
      diff: baseDiff({
        anySecurityEscalation: true,
        requiresApprove: true,
        workloads: [
          workloadDiff({
            workloadId: 'coordinator',
            isAdded: false,
            fromDigest: 'sha256:a',
            toDigest: 'sha256:b',
            digestChanged: true,
            securityChange: 'Escalation',
            escalations: ['Now runs as privileged container'],
            narrowings: [],
            informationalChanges: [],
            fromProtocolVersion: null,
            toProtocolVersion: null,
            protocolFloorRaised: false,
            protocolUnparseable: false,
            newRequiredParameters: [],
            addedWorkloadRequiresApproval: false,
          }),
        ],
      }),
      onApprove,
    })
    renderDialog(['integrations.manage', 'workloads.approve'])

    const approve = await screen.findByTestId('update-approve-button')
    expect(approve).toBeEnabled()
    await userEvent.click(approve)
    await waitFor(() => expect(onApprove).toHaveBeenCalledTimes(1))
    expect(onApprove).toHaveBeenCalledWith({ version: TO_VERSION })
  })
})

describe('WorkloadUpdateFlowDialog — new-required-parameters gate', () => {
  it('disables Approve & update when the diff adds a new required parameter, even with workloads.approve', async () => {
    const onApprove = vi.fn()
    mockUpdates({
      diff: baseDiff({
        anyNewRequiredParameters: true,
        requiresApprove: true,
        workloads: [
          workloadDiff({
            workloadId: 'coordinator',
            isAdded: false,
            fromDigest: 'sha256:a',
            toDigest: 'sha256:b',
            digestChanged: true,
            securityChange: 'Unchanged',
            escalations: [],
            narrowings: [],
            informationalChanges: [],
            fromProtocolVersion: null,
            toProtocolVersion: null,
            protocolFloorRaised: false,
            protocolUnparseable: false,
            newRequiredParameters: ['apiToken'],
            addedWorkloadRequiresApproval: false,
          }),
        ],
      }),
      onApprove,
    })
    renderDialog(['integrations.manage', 'workloads.approve'])

    expect(await screen.findByTestId('new-required-params-notice')).toHaveTextContent(/required|configuration|parameter/i)

    const approve = screen.getByTestId('update-approve-button')
    expect(approve).toBeDisabled()
    await userEvent.click(approve, { pointerEventsCheck: 0 })
    expect(onApprove).not.toHaveBeenCalled()
  })

  it('keeps Approve enabled for a clean escalation-only diff (no new required parameters)', async () => {
    mockUpdates({
      diff: baseDiff({
        anySecurityEscalation: true,
        anyNewRequiredParameters: false,
        requiresApprove: true,
        workloads: [
          workloadDiff({
            workloadId: 'coordinator',
            isAdded: false,
            fromDigest: 'sha256:a',
            toDigest: 'sha256:b',
            digestChanged: true,
            securityChange: 'Escalation',
            escalations: ['Now runs as privileged container'],
            narrowings: [],
            informationalChanges: [],
            fromProtocolVersion: null,
            toProtocolVersion: null,
            protocolFloorRaised: false,
            protocolUnparseable: false,
            newRequiredParameters: [],
            addedWorkloadRequiresApproval: false,
          }),
        ],
      }),
    })
    renderDialog(['integrations.manage', 'workloads.approve'])

    const approve = await screen.findByTestId('update-approve-button')
    expect(approve).toBeEnabled()
    expect(screen.queryByTestId('new-required-params-notice')).toBeNull()
  })
})

describe('WorkloadUpdateFlowDialog — summary + deployment diff', () => {
  it('shows the from/to version summary and added/removed workloads', async () => {
    mockUpdates({
      diff: baseDiff({
        addedWorkloadIds: ['new-sidecar'],
        removedWorkloadIds: ['retired-agent'],
        workloads: [
          workloadDiff({
            workloadId: 'new-sidecar',
            isAdded: true,
            fromDigest: null,
            toDigest: 'sha256:new',
            digestChanged: true,
            securityChange: 'Unchanged',
            escalations: [],
            narrowings: [],
            informationalChanges: [],
            fromProtocolVersion: null,
            toProtocolVersion: null,
            protocolFloorRaised: false,
            protocolUnparseable: false,
            newRequiredParameters: [],
            addedWorkloadRequiresApproval: false,
          }),
        ],
      }),
    })
    renderDialog()

    const summary = await screen.findByTestId('update-summary')
    expect(summary).toHaveTextContent('1.0.0')
    expect(summary).toHaveTextContent(TO_VERSION)
    expect(screen.getByTestId('added-workload-new-sidecar')).toBeInTheDocument()
    expect(screen.getByTestId('removed-workload-retired-agent')).toBeInTheDocument()
  })
})

describe('WorkloadUpdateFlowDialog — added privileged workload', () => {
  function addedPrivilegedDiff(): WorkloadUpdateDiffResponse {
    return baseDiff({
      addedWorkloadIds: ['danger-sidecar'],
      anyAddedWorkloadRequiresApproval: true,
      requiresApprove: true,
      workloads: [
        workloadDiff({
          workloadId: 'danger-sidecar',
          isAdded: true,
          fromDigest: null,
          toDigest: 'sha256:new',
          digestChanged: false,
          securityChange: 'Unchanged',
          escalations: [],
          narrowings: [],
          informationalChanges: [],
          fromProtocolVersion: null,
          toProtocolVersion: null,
          protocolFloorRaised: false,
          protocolUnparseable: false,
          newRequiredParameters: [],
          addedWorkloadRequiresApproval: true,
        }),
      ],
    })
  }

  it('renders a RED danger block for the added privileged workload (never a benign card)', async () => {
    mockUpdates({ diff: addedPrivilegedDiff() })
    renderDialog(['integrations.manage', 'workloads.approve'])

    const warning = await screen.findByTestId('added-privileged-warning')
    expect(warning).toHaveAttribute('data-severity', 'danger')
    const summaryLine = screen.getByTestId('added-workload-danger-sidecar')
    expect(summaryLine).toHaveAttribute('data-privileged', 'true')
  })

  it('gates Approve on workloads.approve for an added privileged workload', async () => {
    const onApprove = vi.fn()
    mockUpdates({ diff: addedPrivilegedDiff(), onApprove })
    renderDialog(['integrations.manage'])

    expect(await screen.findByTestId('added-privileged-warning')).toBeInTheDocument()
    expect(screen.getByTestId('approve-required-notice')).toHaveTextContent('workloads.approve')
    const approve = screen.getByTestId('update-approve-button')
    expect(approve).toBeDisabled()
    await userEvent.click(approve, { pointerEventsCheck: 0 })
    expect(onApprove).not.toHaveBeenCalled()
  })
})

describe('WorkloadUpdateFlowDialog — parked release', () => {
  it('shows the park reasons when the instance has a parked pending-approval version', async () => {
    mockUpdates({
      diff: baseDiff({ requiresApprove: true }),
      parked: {
        pluginInstanceId: INSTANCE_ID,
        pendingApprovalVersion: TO_VERSION,
        parkReasons: ['SecurityEscalation', 'ProtocolFloorRaised'],
        detectedAtUtc: '2026-07-08T10:00:00Z',
      },
    })
    renderDialog(['integrations.manage', 'workloads.approve'])

    const parked = await screen.findByTestId('update-parked-reasons')
    expect(parked).toHaveTextContent('SecurityEscalation')
    expect(parked).toHaveTextContent('ProtocolFloorRaised')
  })

  it('offers a reject that POSTs auto-update/reject and closes', async () => {
    const onReject = vi.fn()
    mockUpdates({
      diff: baseDiff({ requiresApprove: true }),
      onReject,
      parked: {
        pluginInstanceId: INSTANCE_ID,
        pendingApprovalVersion: TO_VERSION,
        parkReasons: ['SecurityEscalation'],
        detectedAtUtc: '2026-07-08T10:00:00Z',
      },
    })
    const { onClose } = renderDialog(['integrations.manage', 'workloads.approve'])

    await userEvent.click(await screen.findByTestId('update-reject-button'))

    await waitFor(() => expect(onReject).toHaveBeenCalledTimes(1))
    expect(onReject).toHaveBeenCalledWith({ version: TO_VERSION })
    await waitFor(() => expect(onClose).toHaveBeenCalled())
  })

  it('offers no reject when nothing is parked', async () => {
    mockUpdates({ diff: baseDiff({ requiresApprove: true }), parked: null })
    renderDialog(['integrations.manage', 'workloads.approve'])

    await screen.findByTestId('update-summary')
    expect(screen.queryByTestId('update-reject-button')).not.toBeInTheDocument()
  })

  it('still offers reject when the diff is blocked', async () => {
    mockUpdates({
      diff: baseDiff({ ok: false, error: 'the previous manifest could not be read' }),
      parked: {
        pluginInstanceId: INSTANCE_ID,
        pendingApprovalVersion: TO_VERSION,
        parkReasons: ['SecurityEscalation'],
        detectedAtUtc: '2026-07-08T10:00:00Z',
      },
    })
    renderDialog(['integrations.manage', 'workloads.approve'])

    await screen.findByTestId('update-blocked')
    expect(screen.queryByTestId('update-approve-button')).not.toBeInTheDocument()
    expect(await screen.findByTestId('update-reject-button')).toBeInTheDocument()
  })

  it('surfaces a failed reject and keeps the dialog open', async () => {
    mockUpdates({
      diff: baseDiff({ requiresApprove: true }),
      rejectStatus: 409,
      parked: {
        pluginInstanceId: INSTANCE_ID,
        pendingApprovalVersion: TO_VERSION,
        parkReasons: ['SecurityEscalation'],
        detectedAtUtc: '2026-07-08T10:00:00Z',
      },
    })
    const { onClose } = renderDialog(['integrations.manage', 'workloads.approve'])

    await userEvent.click(await screen.findByTestId('update-reject-button'))

    expect(await screen.findByTestId('update-reject-error')).toBeInTheDocument()
    expect(onClose).not.toHaveBeenCalled()
  })
})

describe('WorkloadUpdateFlowDialog — phase progress', () => {
  it('renders the active phase from an in-flight intent', async () => {
    mockUpdates({
      diff: baseDiff(),
      status: {
        pluginInstanceId: INSTANCE_ID,
        activeIntentId: INTENT_ID,
        intents: [
          {
            id: INTENT_ID,
            fromVersion: '1.0.0',
            toVersion: TO_VERSION,
            phase: 'HealthGate',
            currentStage: null,
            direction: 'Forward',
            outcome: 'InProgress',
            isTerminal: false,
            walkFault: null,
            walkFaultSinceUtc: null,
            error: null,
            createdAtUtc: '2026-07-08T10:00:00Z',
            phaseEnteredAtUtc: '2026-07-08T10:01:00Z',
            completedAtUtc: null,
            stepCount: 3,
            completedStepCount: 1,
          },
        ],
      },
      detail: {
        id: INTENT_ID,
        pluginInstanceId: INSTANCE_ID,
        fromVersion: '1.0.0',
        toVersion: TO_VERSION,
        phase: 'HealthGate',
        isTerminal: false,
        error: null,
        createdAtUtc: '2026-07-08T10:00:00Z',
        phaseEnteredAtUtc: '2026-07-08T10:01:00Z',
        completedAtUtc: null,
        fromDigests: { coordinator: 'sha256:a' },
        toDigests: { coordinator: 'sha256:b' },
        steps: [
          {
            workloadId: 'coordinator',
            step: 'ApplyingSidecar',
            state: 'Completed',
            message: null,
            progress: '0/1',
            appliedSpecHash: 'hash',
            updatedAtUtc: '2026-07-08T10:01:00Z',
          },
        ],
        evidence: null,
      },
    })
    renderDialog()

    const stepper = await screen.findByTestId('update-phase-stepper')
    expect(within(stepper).getByTestId('phase-HealthGate')).toHaveAttribute('data-active', 'true')
    expect(await screen.findByTestId('update-step-coordinator')).toHaveTextContent('ApplyingSidecar')
  })

  it('shows a rolling-back indicator during a non-terminal RollingBack', async () => {
    mockUpdates({
      diff: baseDiff(),
      status: {
        pluginInstanceId: INSTANCE_ID,
        activeIntentId: INTENT_ID,
        intents: [
          {
            id: INTENT_ID,
            fromVersion: '1.0.0',
            toVersion: TO_VERSION,
            phase: 'RollingBack',
            currentStage: null,
            direction: 'Forward',
            outcome: 'InProgress',
            isTerminal: false,
            walkFault: null,
            walkFaultSinceUtc: null,
            error: null,
            createdAtUtc: '2026-07-08T10:00:00Z',
            phaseEnteredAtUtc: '2026-07-08T10:03:00Z',
            completedAtUtc: null,
            stepCount: 3,
            completedStepCount: 1,
          },
        ],
      },
      detail: {
        id: INTENT_ID,
        pluginInstanceId: INSTANCE_ID,
        fromVersion: '1.0.0',
        toVersion: TO_VERSION,
        phase: 'RollingBack',
        currentStage: null,
        direction: 'Rollback',
        outcome: 'InProgress',
        isTerminal: false,
        error: null,
        createdAtUtc: '2026-07-08T10:00:00Z',
        phaseEnteredAtUtc: '2026-07-08T10:03:00Z',
        completedAtUtc: null,
        fromDigests: {},
        toDigests: {},
        steps: [],
        evidence: null,
      },
    })
    renderDialog()

    expect(await screen.findByTestId('update-rolling-back')).toBeInTheDocument()
    expect(screen.getByTestId('update-rolling-back')).toHaveTextContent(/rolling back/i)
    expect(screen.queryByTestId('update-success')).toBeNull()
  })

  it('shows a success screen for a Completed terminal intent', async () => {
    mockUpdates({
      diff: baseDiff(),
      status: {
        pluginInstanceId: INSTANCE_ID,
        activeIntentId: INTENT_ID,
        intents: [
          {
            id: INTENT_ID,
            fromVersion: '1.0.0',
            toVersion: TO_VERSION,
            phase: 'Completed',
            currentStage: null,
            direction: 'Forward',
            outcome: 'InProgress',
            isTerminal: true,
            walkFault: null,
            walkFaultSinceUtc: null,
            error: null,
            createdAtUtc: '2026-07-08T10:00:00Z',
            phaseEnteredAtUtc: '2026-07-08T10:05:00Z',
            completedAtUtc: '2026-07-08T10:05:00Z',
            stepCount: 3,
            completedStepCount: 3,
          },
        ],
      },
      detail: {
        id: INTENT_ID,
        pluginInstanceId: INSTANCE_ID,
        fromVersion: '1.0.0',
        toVersion: TO_VERSION,
        phase: 'Completed',
        isTerminal: true,
        error: null,
        createdAtUtc: '2026-07-08T10:00:00Z',
        phaseEnteredAtUtc: '2026-07-08T10:05:00Z',
        completedAtUtc: '2026-07-08T10:05:00Z',
        fromDigests: {},
        toDigests: {},
        steps: [],
        evidence: null,
      },
    })
    renderDialog()

    expect(await screen.findByTestId('update-success')).toBeInTheDocument()
  })
})

describe('WorkloadUpdateFlowDialog — rollback evidence', () => {
  it('renders the captured evidence and remediation error on a RollbackFailed terminal', async () => {
    mockUpdates({
      diff: baseDiff(),
      status: {
        pluginInstanceId: INSTANCE_ID,
        activeIntentId: INTENT_ID,
        intents: [
          {
            id: INTENT_ID,
            fromVersion: '1.0.0',
            toVersion: TO_VERSION,
            phase: 'RollbackFailed',
            currentStage: null,
            direction: 'Forward',
            outcome: 'InProgress',
            isTerminal: true,
            walkFault: null,
            walkFaultSinceUtc: null,
            error: 'Rollback failed: previous PVC bound to a drained node — manual intervention required.',
            createdAtUtc: '2026-07-08T10:00:00Z',
            phaseEnteredAtUtc: '2026-07-08T10:05:00Z',
            completedAtUtc: '2026-07-08T10:05:00Z',
            stepCount: 3,
            completedStepCount: 2,
          },
        ],
      },
      detail: {
        id: INTENT_ID,
        pluginInstanceId: INSTANCE_ID,
        fromVersion: '1.0.0',
        toVersion: TO_VERSION,
        phase: 'RollbackFailed',
        isTerminal: true,
        error: 'Rollback failed: previous PVC bound to a drained node — manual intervention required.',
        createdAtUtc: '2026-07-08T10:00:00Z',
        phaseEnteredAtUtc: '2026-07-08T10:05:00Z',
        completedAtUtc: '2026-07-08T10:05:00Z',
        fromDigests: { coordinator: 'sha256:a' },
        toDigests: { coordinator: 'sha256:b' },
        steps: [
          {
            workloadId: 'coordinator',
            step: 'SwappingModule',
            state: 'Failed',
            message: 'crash loop',
            progress: '0/1',
            appliedSpecHash: null,
            updatedAtUtc: '2026-07-08T10:04:00Z',
          },
        ],
        evidence: {
          toVersion: TO_VERSION,
          capturedAtUtc: '2026-07-08T10:04:30Z',
          workloads: [
            {
              workloadId: 'coordinator',
              previousContainerLogTail: ['panic: cannot bind port 8080', 'exiting'],
              recentEvents: ['BackOff: Back-off restarting failed container'],
              note: null,
            },
          ],
        },
      },
    })
    renderDialog()

    expect(await screen.findByTestId('update-rollback-failed')).toHaveTextContent(
      'manual intervention required',
    )
    const evidence = screen.getByTestId('update-evidence-coordinator')
    expect(evidence).toHaveTextContent('panic: cannot bind port 8080')
    expect(evidence).toHaveTextContent('BackOff: Back-off restarting failed container')
  })

  it('renders the rollback evidence for a RolledBack (recovered) terminal', async () => {
    mockUpdates({
      diff: baseDiff(),
      status: {
        pluginInstanceId: INSTANCE_ID,
        activeIntentId: INTENT_ID,
        intents: [
          {
            id: INTENT_ID,
            fromVersion: '1.0.0',
            toVersion: TO_VERSION,
            phase: 'RolledBack',
            currentStage: null,
            direction: 'Forward',
            outcome: 'InProgress',
            isTerminal: true,
            walkFault: null,
            walkFaultSinceUtc: null,
            error: 'Health gate failed; rolled back to 1.0.0.',
            createdAtUtc: '2026-07-08T10:00:00Z',
            phaseEnteredAtUtc: '2026-07-08T10:05:00Z',
            completedAtUtc: '2026-07-08T10:05:00Z',
            stepCount: 3,
            completedStepCount: 3,
          },
        ],
      },
      detail: {
        id: INTENT_ID,
        pluginInstanceId: INSTANCE_ID,
        fromVersion: '1.0.0',
        toVersion: TO_VERSION,
        phase: 'RolledBack',
        isTerminal: true,
        error: 'Health gate failed; rolled back to 1.0.0.',
        createdAtUtc: '2026-07-08T10:00:00Z',
        phaseEnteredAtUtc: '2026-07-08T10:05:00Z',
        completedAtUtc: '2026-07-08T10:05:00Z',
        fromDigests: {},
        toDigests: {},
        steps: [],
        evidence: {
          toVersion: TO_VERSION,
          capturedAtUtc: '2026-07-08T10:04:30Z',
          workloads: [
            {
              workloadId: 'coordinator',
              previousContainerLogTail: ['readiness probe failed'],
              recentEvents: [],
              note: null,
            },
          ],
        },
      },
    })
    renderDialog()

    expect(await screen.findByTestId('update-rolled-back')).toHaveTextContent(
      'rolled back to 1.0.0',
    )
    expect(screen.getByTestId('update-evidence-coordinator')).toHaveTextContent(
      'readiness probe failed',
    )
  })
})

describe('WorkloadUpdateFlowDialog — plumbing', () => {
  it('renders nothing when open is false', () => {
    mockUpdates({ diff: baseDiff() })
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
    wrap(
      <WorkloadUpdateFlowDialog
        moduleInstanceId={INSTANCE_ID}
        pluginTypeId={PLUGIN_TYPE_ID}
        toVersion={TO_VERSION}
        open={false}
        onClose={vi.fn()}
      />,
    )
    expect(screen.queryByTestId('update-flow-dialog')).toBeNull()
  })

  it('invokes onClose from the Close affordance', async () => {
    mockUpdates({ diff: baseDiff() })
    const { onClose } = renderDialog()
    const closeBtn = await screen.findByTestId('update-flow-close')
    await userEvent.click(closeBtn)
    expect(onClose).toHaveBeenCalledTimes(1)
  })
})

describe('WorkloadUpdateFlowDialog — release-notes / changelog', () => {
  it('surfaces the backend informationalNotes as release notes when present', async () => {
    mockUpdates({
      diff: baseDiff({
        informationalNotes: ['Data volume grows from 1Gi to 2Gi', 'Adds a non-privileged sidecar'],
      }),
    })
    renderDialog(['integrations.manage'])

    const changelog = await screen.findByTestId('update-changelog')
    expect(changelog).toHaveTextContent(/release notes/i)
    expect(changelog).toHaveTextContent(/Data volume grows from 1Gi to 2Gi/)
    expect(changelog).toHaveTextContent(/Adds a non-privileged sidecar/)
    expect(screen.queryByTestId('update-no-changelog')).not.toBeInTheDocument()
  })

  it('says "No release notes provided" honestly when the payload carries none', async () => {
    mockUpdates({ diff: baseDiff({ informationalNotes: [] }) })
    renderDialog(['integrations.manage'])

    const empty = await screen.findByTestId('update-no-changelog')
    expect(empty).toHaveTextContent(/no release notes provided/i)
  })
})

describe('WorkloadUpdateFlowDialog — observe mode', () => {
  function terminalDetail(
    phase: 'RolledBack' | 'RollbackFailed',
    error: string,
  ): IntentFixture {
    return {
      id: INTENT_ID,
      pluginInstanceId: INSTANCE_ID,
      fromVersion: '1.0.0',
      toVersion: TO_VERSION,
      phase,
      currentStage: null,
      direction: 'RollingBack',
      outcome: phase,
      isTerminal: true,
      error,
      createdAtUtc: '2026-07-08T10:00:00Z',
      phaseEnteredAtUtc: '2026-07-08T10:05:00Z',
      completedAtUtc: '2026-07-08T10:05:00Z',
      pointOfNoReturn: null,
      fromDigests: { coordinator: 'sha256:a' },
      toDigests: { coordinator: 'sha256:b' },
      steps: [],
      evidence: {
        toVersion: TO_VERSION,
        capturedAtUtc: '2026-07-08T10:04:30Z',
        workloads: [
          {
            workloadId: 'coordinator',
            previousContainerLogTail: ['panic: gate failed'],
            recentEvents: ['BackOff: Back-off restarting failed container'],
            note: null,
          },
        ],
      },
    }
  }

  it('fires no preview query and suppresses Approve in observe mode', async () => {
    const onPreview = vi.fn()
    const onApprove = vi.fn()
    mockUpdates({
      diff: baseDiff({ anySecurityEscalation: true, requiresApprove: true }),
      status: { pluginInstanceId: INSTANCE_ID, activeIntentId: null, intents: [] },
      detail: terminalDetail('RolledBack', 'gate failed'),
      onPreview,
      onApprove,
    })
    renderDialog(['integrations.manage', 'workloads.approve'], {
      observeOnly: true,
      observeIntentId: INTENT_ID,
    })

    await screen.findByTestId('update-rolled-back')
    expect(onPreview).not.toHaveBeenCalled()
    expect(screen.queryByTestId('update-approve-button')).toBeNull()
    expect(onApprove).not.toHaveBeenCalled()
  })

  it('fires no parked query in observe mode', async () => {
    const onParked = vi.fn()
    mockUpdates({
      diff: baseDiff(),
      status: { pluginInstanceId: INSTANCE_ID, activeIntentId: null, intents: [] },
      detail: terminalDetail('RolledBack', 'gate failed'),
      parked: {
        pluginInstanceId: INSTANCE_ID,
        pendingApprovalVersion: TO_VERSION,
        parkReasons: ['SecurityEscalation'],
        detectedAtUtc: '2026-07-08T10:00:00Z',
      },
      onParked,
    })
    renderDialog(['integrations.manage'], { observeOnly: true, observeIntentId: INTENT_ID })

    await screen.findByTestId('update-rolled-back')
    expect(onParked).not.toHaveBeenCalled()
  })

  it('renders the rollback evidence for a terminal RolledBack intent (activeIntentId null at open)', async () => {
    mockUpdates({
      diff: baseDiff(),
      status: { pluginInstanceId: INSTANCE_ID, activeIntentId: null, intents: [] },
      detail: terminalDetail('RolledBack', 'Health gate failed; rolled back to 1.0.0.'),
    })
    renderDialog(['integrations.manage'], { observeOnly: true, observeIntentId: INTENT_ID })

    expect(await screen.findByTestId('update-rolled-back')).toHaveTextContent(
      'rolled back to 1.0.0',
    )
    expect(screen.getByTestId('update-evidence-coordinator')).toHaveTextContent(
      'panic: gate failed',
    )
    expect(screen.queryByTestId('update-blocked')).toBeNull()
    expect(screen.queryByTestId('update-approve-button')).toBeNull()
  })

  it('renders the rollback evidence for a terminal RollbackFailed intent (activeIntentId null at open)', async () => {
    mockUpdates({
      diff: baseDiff(),
      status: { pluginInstanceId: INSTANCE_ID, activeIntentId: null, intents: [] },
      detail: terminalDetail(
        'RollbackFailed',
        'Rollback failed: manual intervention required.',
      ),
    })
    renderDialog(['integrations.manage'], { observeOnly: true, observeIntentId: INTENT_ID })

    expect(await screen.findByTestId('update-rollback-failed')).toHaveTextContent(
      'manual intervention required',
    )
    expect(screen.getByTestId('update-evidence-coordinator')).toHaveTextContent(
      'panic: gate failed',
    )
    expect(screen.queryByTestId('update-blocked')).toBeNull()
    expect(screen.queryByTestId('update-approve-button')).toBeNull()
  })

  it('shows a benign empty state (not update-blocked) when no intent id is resolvable', async () => {
    const onPreview = vi.fn()
    mockUpdates({
      diff: baseDiff(),
      status: { pluginInstanceId: INSTANCE_ID, activeIntentId: null, intents: [] },
      onPreview,
    })
    renderDialog(['integrations.manage'], { observeOnly: true, observeIntentId: null })

    await screen.findByTestId('update-none-observed')
    expect(screen.queryByTestId('update-blocked')).toBeNull()
    expect(screen.queryByTestId('update-approve-button')).toBeNull()
    expect(onPreview).not.toHaveBeenCalled()
  })

  it('resolves via live activeIntentId when present, still firing no preview', async () => {
    const onPreview = vi.fn()
    mockUpdates({
      diff: baseDiff(),
      status: {
        pluginInstanceId: INSTANCE_ID,
        activeIntentId: INTENT_ID,
        intents: [
          {
            id: INTENT_ID,
            fromVersion: '1.0.0',
            toVersion: TO_VERSION,
            phase: 'HealthGate',
            currentStage: null,
            direction: 'Forward',
            outcome: 'InProgress',
            isTerminal: false,
            walkFault: null,
            walkFaultSinceUtc: null,
            error: null,
            createdAtUtc: '2026-07-08T10:00:00Z',
            phaseEnteredAtUtc: '2026-07-08T10:01:00Z',
            completedAtUtc: null,
            stepCount: 3,
            completedStepCount: 1,
          },
        ],
      },
      detail: {
        id: INTENT_ID,
        pluginInstanceId: INSTANCE_ID,
        fromVersion: '1.0.0',
        toVersion: TO_VERSION,
        phase: 'HealthGate',
        isTerminal: false,
        error: null,
        createdAtUtc: '2026-07-08T10:00:00Z',
        phaseEnteredAtUtc: '2026-07-08T10:01:00Z',
        completedAtUtc: null,
        fromDigests: {},
        toDigests: {},
        steps: [],
        evidence: null,
      },
      onPreview,
    })
    renderDialog(['integrations.manage'], {
      observeOnly: true,
      observeIntentId: 'some-other-id',
    })

    await screen.findByTestId('update-phase-stepper')
    expect(onPreview).not.toHaveBeenCalled()
    expect(screen.queryByTestId('update-approve-button')).toBeNull()
  })
})

describe('WorkloadUpdateFlowDialog — abandoning a wedged update', () => {
  const APPROVE = 'workloads.approve'
  const MANAGE = 'integrations.manage'

  function inFlight(phase: string): IntentFixture {
    return {
      id: INTENT_ID,
      pluginInstanceId: INSTANCE_ID,
      fromVersion: '1.0.0',
      toVersion: TO_VERSION,
      phase,
      currentStage: phase,
      direction: phase === 'RollingBack' ? 'RollingBack' : 'Forward',
      outcome: 'InProgress',
      isTerminal: false,
      error: null,
      createdAtUtc: '2026-08-14T10:00:00Z',
      phaseEnteredAtUtc: '2026-08-14T10:05:00Z',
      completedAtUtc: null,
      pointOfNoReturn: null,
      fromDigests: { coordinator: 'sha256:a' },
      toDigests: { coordinator: 'sha256:b' },
      steps: [
        {
          workloadId: 'coordinator',
          step: phase,
          state: 'GateWaiting',
          message: null,
          progress: '0/1',
          appliedSpecHash: null,
          updatedAtUtc: '2026-08-14T10:05:00Z',
        },
      ],
      evidence: null,
    }
  }

  function watching(detail: IntentFixture, extra: Parameters<typeof mockUpdates>[0] | object = {}) {
    mockUpdates({
      diff: baseDiff(),
      status: {
        pluginInstanceId: INSTANCE_ID,
        activeIntentId: detail.isTerminal ? null : INTENT_ID,
        intents: [
          {
            id: INTENT_ID,
            fromVersion: detail.fromVersion,
            toVersion: detail.toVersion,
            phase: detail.phase,
            currentStage: detail.currentStage ?? null,
            direction: detail.direction ?? 'Forward',
            outcome: detail.outcome ?? 'InProgress',
            isTerminal: detail.isTerminal,
            error: detail.error,
            walkFault: null,
            walkFaultSinceUtc: null,
            createdAtUtc: detail.createdAtUtc,
            phaseEnteredAtUtc: detail.phaseEnteredAtUtc,
            completedAtUtc: detail.completedAtUtc,
            stepCount: 1,
            completedStepCount: 0,
          },
        ],
      },
      detail,
      ...(extra as object),
    })
  }

  it('offers the escape while an intent is stuck in the health gate', async () => {
    watching(inFlight('HealthGate'))
    renderDialog([MANAGE, APPROVE])

    const button = await screen.findByTestId('update-abandon-button')
    expect(button).toBeEnabled()
  })

  it('shows the working detail while a cohort member waits at stage.params', async () => {
    const workingDetail = 'waiting for its turn: instance zone-b (member 1 of 2) is at stage health-gate';
    watching({
      ...inFlight('StagingParams'),
      currentStage: 'stage.params',
      currentStageStatus: { state: 'Working', detail: workingDetail },
    })
    renderDialog([MANAGE, APPROVE])

    expect(await screen.findByTestId('update-cohort-waiting')).toHaveTextContent(workingDetail)
  })

  it('does not show a cohort wait when the current stage is not working', async () => {
    watching({
      ...inFlight('StagingParams'),
      currentStage: 'stage.params',
      currentStageStatus: { state: 'Done', detail: null },
    })
    renderDialog([MANAGE, APPROVE])

    await screen.findByTestId('update-phase-stepper')
    expect(screen.queryByTestId('update-cohort-waiting')).not.toBeInTheDocument()
  })

  it('gates the escape on workloads.approve and says so', async () => {
    watching(inFlight('HealthGate'))
    renderDialog([MANAGE])

    expect(await screen.findByTestId('update-abandon-button')).toBeDisabled()
    expect(await screen.findByTestId('abandon-required-notice')).toBeInTheDocument()
  })

  it('withholds the escape mid module-swap and explains why instead of letting the click 409', async () => {
    watching(inFlight('SwappingModule'))
    renderDialog([MANAGE, APPROVE])

    expect(await screen.findByTestId('abandon-swap-notice')).toBeInTheDocument()
    expect(screen.queryByTestId('update-abandon-button')).not.toBeInTheDocument()
  })

  it('withholds the escape once the intent has settled', async () => {
    const done = { ...inFlight('Completed'), isTerminal: true, completedAtUtc: '2026-08-14T10:09:00Z' }
    watching(done)
    renderDialog([MANAGE, APPROVE], { observeOnly: true, observeIntentId: INTENT_ID })

    await screen.findByTestId('update-success')
    expect(screen.queryByTestId('update-abandon-button')).not.toBeInTheDocument()
  })

  it('confirms before abandoning, and posts only after the confirmation', async () => {
    const onAbandon = vi.fn()
    watching({ ...inFlight('HealthGate'), cohortSize: 2 }, { onAbandon })
    renderDialog([MANAGE, APPROVE])

    await userEvent.click(await screen.findByTestId('update-abandon-button'))
    expect(onAbandon).not.toHaveBeenCalled()

    const confirm = await screen.findByTestId('abandon-confirm-dialog')
    expect(within(confirm).getByTestId('abandon-confirm-body')).toHaveTextContent(
      /before the version commit.*whole cohort \(all instances\)/i,
    )
    expect(within(confirm).getByTestId('abandon-confirm-body')).toHaveTextContent(/previous version is restored/i)

    await userEvent.click(within(confirm).getByTestId('abandon-confirm-button'))
    await waitFor(() => expect(onAbandon).toHaveBeenCalledTimes(1))
  })

  it('describes a single-instance rollback without claiming it affects a cohort', async () => {
    watching(inFlight('HealthGate'))
    renderDialog([MANAGE, APPROVE])

    await userEvent.click(await screen.findByTestId('update-abandon-button'))

    const body = within(await screen.findByTestId('abandon-confirm-dialog')).getByTestId('abandon-confirm-body')
    expect(body).toHaveTextContent(/restores the previous version/i)
    expect(body).not.toHaveTextContent(/whole cohort/i)
  })

  it('warns that abandoning a rollback restores NOTHING', async () => {
    watching(inFlight('RollingBack'))
    renderDialog([MANAGE, APPROVE])

    await userEvent.click(await screen.findByTestId('update-abandon-button'))

    const confirm = await screen.findByTestId('abandon-confirm-dialog')
    expect(within(confirm).getByTestId('abandon-confirm-body')).toHaveTextContent(/marks the update failed/i)
    expect(within(confirm).getByTestId('abandon-confirm-body')).not.toHaveTextContent(/previous version is restored/i)
  })

  it('offers the escape in observe mode too — that is how an operator reaches a running update', async () => {
    watching(inFlight('HealthGate'))
    renderDialog([MANAGE, APPROVE], { observeOnly: true, observeIntentId: INTENT_ID })

    expect(await screen.findByTestId('update-abandon-button')).toBeEnabled()
    expect(screen.queryByTestId('update-approve-button')).not.toBeInTheDocument()
  })

  it('surfaces a server refusal instead of pretending the update was abandoned', async () => {
    watching(inFlight('HealthGate'), { abandonStatus: 409 })
    renderDialog([MANAGE, APPROVE])

    await userEvent.click(await screen.findByTestId('update-abandon-button'))
    const confirm = await screen.findByTestId('abandon-confirm-dialog')
    await userEvent.click(within(confirm).getByTestId('abandon-confirm-button'))

    expect(await screen.findByTestId('update-abandon-error')).toBeInTheDocument()
  })

  describe('past the point of no return', () => {
    const passed = {
      stageId: 'CommitVersion',
      reason: 'the version is committed',
      passedAtUtc: '2026-08-14T10:04:00Z',
    }

    function failingWalk(): IntentFixture {
      return {
        ...inFlight('SwappingModule'),
        currentStage: 'stage.swap-module',
        pointOfNoReturn: passed,
        walkFault: 'the plan could not be built',
        walkFaultSinceUtc: '2026-08-14T10:06:00Z',
      }
    }

    it('shows the walk fault as an error banner with when it began', async () => {
      watching(failingWalk())
      renderDialog([MANAGE, APPROVE])

      const banner = await screen.findByTestId('update-walk-fault')
      expect(banner).toHaveTextContent(/failing since/i)
      expect(within(banner).getByTestId('update-walk-fault-text')).toHaveTextContent('the plan could not be built')
    })

    it('shows no banner while the walk is moving', async () => {
      watching(inFlight('HealthGate'))
      renderDialog([MANAGE, APPROVE])

      await screen.findByTestId('update-abandon-button')
      expect(screen.queryByTestId('update-walk-fault')).not.toBeInTheDocument()
    })

    it('labels the button End without rollback and explains that nothing is undone', async () => {
      watching(failingWalk())
      renderDialog([MANAGE, APPROVE])

      const button = await screen.findByTestId('update-abandon-button')
      expect(button).toHaveTextContent('End without rollback')
      await userEvent.click(button)
      const body = within(await screen.findByTestId('abandon-confirm-dialog')).getByTestId('abandon-confirm-body')
      expect(body).toHaveTextContent(/undoes nothing/i)
      expect(body).toHaveTextContent(/stage.swap-module/)
      expect(body).toHaveTextContent(/may have taken effect/i)
    })

    it('keeps the Abandon update label before the point of no return', async () => {
      watching(inFlight('HealthGate'))
      renderDialog([MANAGE, APPROVE])

      expect(await screen.findByTestId('update-abandon-button')).toHaveTextContent('Abandon update')
    })

    it('shows the server message when the fault is too young to end', async () => {
      watching(failingWalk(), {
        abandonStatus: 409,
        abandonDetail: 'if it still is at 2026-08-14 10:07:00Z, an abandon is taken',
      })
      renderDialog([MANAGE, APPROVE])

      await userEvent.click(await screen.findByTestId('update-abandon-button'))
      const confirm = await screen.findByTestId('abandon-confirm-dialog')
      await userEvent.click(within(confirm).getByTestId('abandon-confirm-button'))

      expect(await screen.findByTestId('update-abandon-error')).toHaveTextContent('an abandon is taken')
    })

    it('offers no abandon past the point of no return while the walk is not failing', async () => {
      watching({ ...failingWalk(), phase: 'HealthGate', walkFault: null, walkFaultSinceUtc: null })
      renderDialog([MANAGE, APPROVE])

      await screen.findByTestId('update-detail-loading').catch(() => undefined)
      await waitFor(() => expect(screen.queryByTestId('update-detail-loading')).not.toBeInTheDocument())
      expect(screen.queryByTestId('update-abandon-button')).not.toBeInTheDocument()
    })

    it('accepts a recorded abandon without an error', async () => {
      const onAbandon = vi.fn()
      watching(failingWalk(), { onAbandon })
      renderDialog([MANAGE, APPROVE])

      await userEvent.click(await screen.findByTestId('update-abandon-button'))
      const confirm = await screen.findByTestId('abandon-confirm-dialog')
      await userEvent.click(within(confirm).getByTestId('abandon-confirm-button'))

      await waitFor(() => expect(onAbandon).toHaveBeenCalled())
      expect(screen.queryByTestId('update-abandon-error')).not.toBeInTheDocument()
    })
  })

  it('lets an application update be abandoned while pluginInstall is off', async () => {
    const onAbandon = vi.fn()
    watching(inFlight('HealthGate'), { onAbandon })
    useAuthStore
      .getState()
      .setAuthenticated(buildUser([MANAGE, APPROVE], ['Administrator'], { matterBridge: true, managedFeatures: [], pluginInstall: false }))
    wrap(
      <WorkloadUpdateFlowDialog
        moduleInstanceId={INSTANCE_ID}
        pluginTypeId={PLUGIN_TYPE_ID}
        toVersion={TO_VERSION}
        open
        onClose={vi.fn()}
        observeOnly
        observeIntentId={INTENT_ID}
        capability="workloadOperations"
      />,
    )

    await userEvent.click(await screen.findByTestId('update-abandon-button'))
    await userEvent.click(within(await screen.findByTestId('abandon-confirm-dialog')).getByTestId('abandon-confirm-button'))
    await waitFor(() => expect(onAbandon).toHaveBeenCalledTimes(1))
  })

  it('holds the abandon of an application update while workloadOperations is off', async () => {
    watching(inFlight('HealthGate'))
    useAuthStore
      .getState()
      .setAuthenticated(buildUser([MANAGE, APPROVE], ['Administrator'], { matterBridge: true, managedFeatures: [], workloadOperations: false }))
    wrap(
      <WorkloadUpdateFlowDialog
        moduleInstanceId={INSTANCE_ID}
        pluginTypeId={PLUGIN_TYPE_ID}
        toVersion={TO_VERSION}
        open
        onClose={vi.fn()}
        observeOnly
        observeIntentId={INTENT_ID}
        capability="workloadOperations"
      />,
    )

    expect(await screen.findByTestId('update-abandon-button')).toBeDisabled()
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
  })

  it('drops a confirmation once the dialog follows another update, so it never abandons one it did not show', async () => {
    const OTHER_INTENT_ID = '66666666-6666-6666-6666-666666666666'
    const onAbandon = vi.fn()
    const onOtherAbandon = vi.fn()
    watching(inFlight('HealthGate'), { onAbandon })
    server.use(
      http.get('/api/workloads/updates', () =>
        HttpResponse.json({ pluginInstanceId: INSTANCE_ID, activeIntentId: null, intents: [] }),
      ),
      http.get(`/api/workloads/updates/${OTHER_INTENT_ID}`, () =>
        HttpResponse.json(fullIntent({ ...inFlight('HealthGate'), id: OTHER_INTENT_ID })),
      ),
      http.post(`/api/workloads/updates/${OTHER_INTENT_ID}/abandon`, () => {
        onOtherAbandon()
        return new HttpResponse(null, { status: 500 })
      }),
    )
    useAuthStore.getState().setAuthenticated(buildUser([MANAGE, APPROVE]))
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
    const dialog = (intentId: string) => (
      <AppThemeProvider>
        <QueryClientProvider client={qc}>
          <WorkloadUpdateFlowDialog
            moduleInstanceId={INSTANCE_ID}
            pluginTypeId={PLUGIN_TYPE_ID}
            toVersion={TO_VERSION}
            open
            onClose={vi.fn()}
            observeOnly
            observeIntentId={intentId}
          />
        </QueryClientProvider>
      </AppThemeProvider>
    )
    const { rerender } = render(dialog(INTENT_ID))

    await userEvent.click(await screen.findByTestId('update-abandon-button'))
    await screen.findByTestId('abandon-confirm-dialog')
    rerender(dialog(OTHER_INTENT_ID))

    await waitFor(() => expect(screen.queryByTestId('abandon-confirm-dialog')).not.toBeInTheDocument())
    expect(onAbandon).not.toHaveBeenCalled()
    expect(onOtherAbandon).not.toHaveBeenCalled()
  })
})
