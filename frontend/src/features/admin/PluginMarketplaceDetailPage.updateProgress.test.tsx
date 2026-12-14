import { cleanup, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { renderApp, warmUpRoute } from '../../test/render'
import { workloadQueryKeys } from '../workloads/queryKeys'
import type {
  AutoUpdateSubscription,
  PluginMarketplaceDetail,
  PluginPermissionsResponse,
} from '../../contracts/generated/plugins'
import type {
  WorkloadUpdateEvidenceResponse,
  WorkloadUpdateIntentDetailResponse,
  WorkloadUpdateIntentSummary,
  WorkloadUpdateStatusResponse,
} from '../../contracts/generated/workloads'
import {
  WIZARD_PLUGIN_INSTANCE_ID,
  WIZARD_REPO_ID,
  deploymentManifestJson as wizardManifestJson,
  driveToDeploy,
  installResponse,
  stubWizardEndpoints,
  workloadListResponse,
} from './__testutils__/wizard'

const repoId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const instanceId = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'
const intentId = '44444444-4444-4444-4444-444444444444'

const deploymentManifestJson = JSON.stringify({
  pluginTypeId: 'zwave',
  version: '2.0.0',
  displayName: 'Z-Wave',
  capabilities: ['zwave'],
  deployment: { schemaVersion: 1, workloads: [{ id: 'coordinator' }] },
})

function detailFixture(overrides: Partial<PluginMarketplaceDetail> = {}): PluginMarketplaceDetail {
  const installedInstances = overrides.installedInstances ?? [
    {
      pluginInstanceId: instanceId,
      displayName: 'Z-Wave',
      isEnabled: true,
      currentVersion: '1.0.0',
    },
  ]
  return {
    repositoryId: repoId,
    slug: 'acme/plugin',
    displayName: 'Z-Wave',
    author: 'Acme',
    description: 'demo',
    readmeUrl: null,
    latestVersion: '2.0.0',
    signatureStatus: 'Signed',
    capabilities: [],
    screenshotUrls: [],
    iconUrl: null,
    installCount: 1,
    lastUpdatedUtc: '2026-05-20T10:00:00Z',
    manifestJson: deploymentManifestJson,
    releases: [{ version: '2.0.0', releasedAtUtc: '2026-05-20T10:00:00Z', changelog: null, installCount: 1 }],
    installedInstances,
    autoUpdateMode: 'None',
    isInstalled: installedInstances.length > 0,
    installedVersion: installedInstances[0]?.currentVersion ?? null,
    ...overrides,
  }
}

const parkedSubscription: AutoUpdateSubscription = {
  pluginTypeId: 'zwave',
  mode: 'FollowLatestMinor',
  baselineVersion: '1.0.0',
  lastCheckedUtc: null,
  lastAppliedVersion: null,
  pendingApprovalVersion: '2.0.0',
  pendingApprovalAnomalies: [{ code: 'security_escalation', severity: 'critical', previous: null, candidate: null }],
  pendingApprovalDetectedUtc: '2026-07-08T10:00:00Z',
  pendingApprovalIsRefusalHold: false,
  pendingApprovalHoldCuredByUpgrade: false,
}

const cleanSubscription: AutoUpdateSubscription = {
  pluginTypeId: 'zwave',
  mode: 'FollowLatestMinor',
  baselineVersion: '1.0.0',
  lastCheckedUtc: null,
  lastAppliedVersion: null,
  pendingApprovalVersion: null,
  pendingApprovalAnomalies: [],
  pendingApprovalDetectedUtc: null,
  pendingApprovalIsRefusalHold: false,
  pendingApprovalHoldCuredByUpgrade: false,
}

function emptyPermissions(): PluginPermissionsResponse {
  return {
    repositoryId: repoId,
    pluginTypeId: 'zwave',
    permissions: [],
    deviceTypesRequested: [],
    deviceTypesGranted: [],
    allDeviceTypesGranted: false,
    missingRequiredCodes: [],
    hostsRequested: [],
    hostsGranted: [],
    allHostsGranted: false,
  }
}

function previewRequiresApprove() {
  return {
    ok: true as const,
    error: null,
    pluginInstanceId: instanceId,
    fromVersion: '1.0.0',
    toVersion: '2.0.0',
    workloads: [],
    addedWorkloadIds: [],
    removedWorkloadIds: [],
    anySecurityEscalation: true,
    anyProtocolFloorRaised: false,
    anyProtocolUnparseable: false,
    anyNewRequiredParameters: false,
    anyAddedWorkloadRequiresApproval: false,
    anyApiSchemaChanged: false,
    anyApiSchemaUnparseable: false,
    requiresApprove: true,
    informationalNotes: [],
    instances: [],
  }
}

function mkSummary(
  over: Partial<WorkloadUpdateIntentSummary> & { id: string; toVersion: string; phase: string },
): WorkloadUpdateIntentSummary {
  return {
    fromVersion: '1.0.0',
    walkFault: null,
    walkFaultSinceUtc: null,
    error: null,
    completedAtUtc: null,
    currentStage: null,
    direction: 'Forward',
    outcome: 'InProgress',
    isTerminal: false,
    createdAtUtc: '2026-07-01T00:00:00Z',
    phaseEnteredAtUtc: '2026-07-01T00:00:00Z',
    stepCount: 3,
    completedStepCount: 1,
    ...over,
  }
}

function status(activeIntentId: string | null, intents: WorkloadUpdateIntentSummary[]): WorkloadUpdateStatusResponse {
  return { pluginInstanceId: instanceId, activeIntentId, intents }
}

function evidenceFixture(): WorkloadUpdateEvidenceResponse {
  return {
    toVersion: '2.0.0',
    capturedAtUtc: '2026-07-01T01:00:00Z',
    workloads: [
      { workloadId: 'coordinator', previousContainerLogTail: ['boot ok', 'crash'], recentEvents: ['BackOff'], note: null },
    ],
  }
}

function intentDetail(over: Partial<WorkloadUpdateIntentDetailResponse> = {}): WorkloadUpdateIntentDetailResponse {
  return {
    id: intentId,
    pluginInstanceId: instanceId,
    fromVersion: '1.0.0',
    walkFault: null,
    walkFaultSinceUtc: null,
    toVersion: '2.0.0',
    phase: 'Applying',
    currentStage: 'Applying',
    direction: 'Forward',
    outcome: 'InProgress',
    isTerminal: false,
    error: null,
    createdAtUtc: '2026-07-01T00:00:00Z',
    phaseEnteredAtUtc: '2026-07-01T00:00:00Z',
    completedAtUtc: null,
    fromDigests: {},
    toDigests: {},
    steps: [],
    evidence: null,
    ...over,
    pointOfNoReturn: over.pointOfNoReturn ?? null,
    currentStageStatus: over.currentStageStatus ?? null,
    cohortSize: over.cohortSize ?? 1,
  }
}

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

beforeAll(async () => {
  vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
    detailFixture({
      repositoryId: WIZARD_REPO_ID,
      manifestJson: wizardManifestJson,
      latestVersion: '1.0.0',
      releases: [{ version: '1.0.0', releasedAtUtc: '2026-05-20T10:00:00Z', changelog: null, installCount: 1 }],
      installedInstances: [
        {
          pluginInstanceId: WIZARD_PLUGIN_INSTANCE_ID,
          displayName: 'Acme Coordinator',
          isEnabled: true,
          currentVersion: '0.9.0',
        },
      ],
    }),
  )
  vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
  vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
  await warmUpRoute(
    { path: `/app/admin/plugin-marketplace/${WIZARD_REPO_ID}` },
    (wait) => screen.findByTestId('user-update-btn', {}, wait),
  )
  vi.restoreAllMocks()
}, 300_000)

describe('PluginMarketplaceDetailPage — update/install progress wiring', () => {
  it('a deployment-bearing update keeps the wizard open on the Deploy step (does not self-close)', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture({
        repositoryId: WIZARD_REPO_ID,
        manifestJson: wizardManifestJson,
        latestVersion: '1.0.0',
        releases: [{ version: '1.0.0', releasedAtUtc: '2026-05-20T10:00:00Z', changelog: null, installCount: 1 }],
        installedInstances: [
          {
            pluginInstanceId: WIZARD_PLUGIN_INSTANCE_ID,
            displayName: 'Acme Coordinator',
            isEnabled: true,
            currentVersion: '0.9.0',
          },
        ],
      }),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    const installSpy = vi
      .spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue(installResponse() as never)
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue(workloadListResponse() as never)
    stubWizardEndpoints()

    await renderApp({ path: `/app/admin/plugin-marketplace/${WIZARD_REPO_ID}` })

    await userEvent.click(await screen.findByTestId('user-update-btn'))
    await driveToDeploy()
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    expect(await screen.findByTestId('workload-deploy-status')).toBeInTheDocument()
    expect(screen.getByRole('dialog')).toBeInTheDocument()
  })

  it('a deployment parked Approve opens the flow dialog in NORMAL mode; on-hold banner clears after close', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate')
      .mockResolvedValueOnce(parkedSubscription)
      .mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    const approveSpy = vi.spyOn(apiClient.pluginMarketplace, 'approveAutoUpdate')
    vi.spyOn(apiClient.workloads.updates, 'list').mockResolvedValue(status(null, []))
    vi.spyOn(apiClient.workloads.updates, 'parked').mockResolvedValue(null)
    vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue(previewRequiresApprove())

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await userEvent.click(await screen.findByTestId('pending-approval-approve-btn'))

    const dialog = await screen.findByTestId('update-flow-dialog')
    expect(within(dialog).getByTestId('update-summary')).toBeInTheDocument()
    expect(screen.queryByTestId('update-none-observed')).toBeNull()
    expect(approveSpy).not.toHaveBeenCalled()

    await userEvent.click(within(dialog).getByTestId('update-flow-close'))
    await waitFor(() => expect(screen.queryByTestId('pending-approval-alert')).toBeNull())
  })

  it('the affordance shows an in-progress intent and its View opens the flow dialog in observe mode', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    vi.spyOn(apiClient.workloads.updates, 'list').mockResolvedValue(
      status(intentId, [mkSummary({ id: intentId, toVersion: '2.0.0', phase: 'Applying' })]),
    )
    vi.spyOn(apiClient.workloads.updates, 'parked').mockResolvedValue(null)
    vi.spyOn(apiClient.workloads.updates, 'detail').mockResolvedValue(intentDetail())

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const affordance = await screen.findByTestId('plugin-update-inprogress')
    expect(affordance).toHaveTextContent('2.0.0')
    expect(affordance).toHaveTextContent('Applying')

    await userEvent.click(within(affordance).getByTestId('plugin-update-inprogress-view'))

    expect(await screen.findByTestId('update-flow-dialog')).toBeInTheDocument()
    expect(screen.queryByTestId('update-approve-button')).toBeNull()
  })

  it('the ?install=1 deep-link deployment install stays open through success (latched)', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail')
      .mockResolvedValueOnce(
        detailFixture({
          repositoryId: WIZARD_REPO_ID,
          manifestJson: wizardManifestJson,
          latestVersion: '1.0.0',
          releases: [{ version: '1.0.0', releasedAtUtc: '2026-05-20T10:00:00Z', changelog: null, installCount: 1 }],
          installedInstances: [],
        }),
      )
      .mockResolvedValue(
        detailFixture({
          repositoryId: WIZARD_REPO_ID,
          manifestJson: wizardManifestJson,
          latestVersion: '1.0.0',
          releases: [{ version: '1.0.0', releasedAtUtc: '2026-05-20T10:00:00Z', changelog: null, installCount: 1 }],
          installedInstances: [
            {
              pluginInstanceId: WIZARD_PLUGIN_INSTANCE_ID,
              displayName: 'Acme Coordinator',
              isEnabled: true,
              currentVersion: '1.0.0',
            },
          ],
        }),
      )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    const installSpy = vi
      .spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue(installResponse() as never)
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue(workloadListResponse() as never)
    stubWizardEndpoints()

    await renderApp({ path: `/app/admin/plugin-marketplace/${WIZARD_REPO_ID}?install=1` })

    expect(await screen.findByRole('dialog')).toBeInTheDocument()
    await driveToDeploy()
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    expect(await screen.findByTestId('workload-deploy-status')).toBeInTheDocument()
    expect(screen.getByRole('dialog')).toBeInTheDocument()
  })

  it('trigger-3: a poll-observed terminal-SUCCESS invalidates pluginMarketplaceDetail with NO dialog open', async () => {
    const detailSpy = vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    vi.spyOn(apiClient.workloads.updates, 'list')
      .mockResolvedValueOnce(status(intentId, [mkSummary({ id: intentId, toVersion: '2.0.0', phase: 'HealthGating' })]))
      .mockResolvedValue(
        status(null, [mkSummary({ id: intentId, toVersion: '2.0.0', phase: 'Completed', isTerminal: true })]),
      )
    vi.spyOn(apiClient.workloads.updates, 'parked').mockResolvedValue(null)

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await screen.findByTestId('plugin-update-inprogress')
    expect(screen.queryByTestId('update-flow-dialog')).toBeNull()
    const detailCallsBeforeTransition = detailSpy.mock.calls.length

    await queryClient.invalidateQueries({ queryKey: workloadQueryKeys.updatesList(instanceId) })

    await waitFor(() =>
      expect(detailSpy.mock.calls.length).toBeGreaterThan(detailCallsBeforeTransition),
    )
    expect(screen.queryByTestId('update-flow-dialog')).toBeNull()
  })

  it('the FAILURE View opens the flow dialog observe-only with rollback evidence, no approve, no install/approve request', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install')
    const approveSpy = vi.spyOn(apiClient.pluginMarketplace, 'approveAutoUpdate')
    vi.spyOn(apiClient.workloads.updates, 'list')
      .mockResolvedValueOnce(status(intentId, [mkSummary({ id: intentId, toVersion: '2.0.0', phase: 'Applying' })]))
      .mockResolvedValue(
        status(null, [mkSummary({ id: intentId, toVersion: '2.0.0', phase: 'RolledBack', isTerminal: true })]),
      )
    vi.spyOn(apiClient.workloads.updates, 'parked').mockResolvedValue(null)
    vi.spyOn(apiClient.workloads.updates, 'detail').mockResolvedValue(
      intentDetail({ phase: 'RolledBack', isTerminal: true, error: 'health gate failed', evidence: evidenceFixture() }),
    )

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await screen.findByTestId('plugin-update-inprogress')
    await queryClient.invalidateQueries({ queryKey: workloadQueryKeys.updatesList(instanceId) })
    const failed = await screen.findByTestId('plugin-update-failed')

    await userEvent.click(within(failed).getByTestId('plugin-update-failed-view'))

    const dialog = await screen.findByTestId('update-flow-dialog')
    expect(await within(dialog).findByTestId('update-rolled-back')).toBeInTheDocument()
    expect(within(dialog).getByTestId('update-evidence-panel')).toBeInTheDocument()
    expect(within(dialog).queryByTestId('update-approve-button')).toBeNull()
    expect(within(dialog).queryByTestId('update-blocked')).toBeNull()
    expect(installSpy).not.toHaveBeenCalled()
    expect(approveSpy).not.toHaveBeenCalled()
  })
})
