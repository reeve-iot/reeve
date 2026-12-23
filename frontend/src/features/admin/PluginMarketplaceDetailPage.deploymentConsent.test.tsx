import { cleanup, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { renderApp, warmUpRoute } from '../../test/render'
import type {
  AutoUpdateSubscription,
  PluginMarketplaceDetail,
  PluginPermissionsResponse,
} from '../../contracts/generated/plugins'
import type { WorkloadConsentPreviewResponse, WorkloadInstanceListResponse } from '../../contracts/generated/workloads'

const repoId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const instanceId = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'

const deploymentManifestJson = JSON.stringify({
  pluginTypeId: 'zwave',
  version: '2.0.0',
  displayName: 'Z-Wave',
  capabilities: ['zwave'],
  deployment: { schemaVersion: 1, workloads: [{ id: 'coordinator' }] },
})

const plainManifestJson = JSON.stringify({
  pluginTypeId: 'acme-foo',
  version: '2.0.0',
  displayName: 'Acme Foo',
  dllAssetName: 'Acme.dll',
  capabilities: ['lights'],
})

function detailFixture(manifestJson: string, displayName: string): PluginMarketplaceDetail {
  return {
    repositoryId: repoId,
    slug: 'acme/plugin',
    displayName,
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
    manifestJson,
    releases: [{ version: '2.0.0', releasedAtUtc: '2026-05-20T10:00:00Z', changelog: null, installCount: 1 }],
    installedInstances: [
      {
        pluginInstanceId: instanceId,
        displayName,
        isEnabled: true,
        currentVersion: '1.0.0',
      },
    ],
    autoUpdateMode: 'FollowLatestMinor',
    isInstalled: true,
    installedVersion: '1.0.0',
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

function consentPreview(): WorkloadConsentPreviewResponse {
  return {
    ok: true,
    error: null,
    repositoryId: repoId,
    version: '2.0.0',
    pluginTypeId: 'zwave',
    provider: null,
    requiresApprove: false,
    workloads: [
      {
        workloadId: 'coordinator',
        imageRef: 'ghcr.io/acme/zwave:2.0.0',
        imageDigest: 'sha256:abc',
        registryHost: 'ghcr.io',
        crossRegistry: false,
        privileges: [],
        volumes: [],
        authorDisplayName: null,
        authorDescription: null,
        authorMdnsJustification: null,
        unsupportedPodPatch: null,
        dangerousPointers: [],
        reservedParameters: [],
        requiresApprove: false,
      },
    ],
  }
}

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

beforeAll(async () => {
  vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture(deploymentManifestJson, 'Z-Wave'))
  vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(parkedSubscription)
  await warmUpRoute(
    { path: `/app/admin/plugin-marketplace/${repoId}` },
    (wait) => screen.findByTestId('pending-approval-approve-btn', {}, wait),
  )
  vi.restoreAllMocks()
}, 300_000)

describe('PluginMarketplaceDetailPage — deployment approve routes through the diff dialog', () => {
  it('opens the update-flow dialog (diff + gate) for a deployment-bearing parked approve, not a bare approve', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture(deploymentManifestJson, 'Z-Wave'),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(parkedSubscription)
    const approveSpy = vi.spyOn(apiClient.pluginMarketplace, 'approveAutoUpdate')
    vi.spyOn(apiClient.workloads.updates, 'list').mockResolvedValue({
      pluginInstanceId: instanceId,
      activeIntentId: null,
      intents: [],
    })
    vi.spyOn(apiClient.workloads.updates, 'parked').mockResolvedValue(null)
    vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue({
      ok: true,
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
    })

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const approveBtn = await screen.findByTestId('pending-approval-approve-btn')
    await userEvent.click(approveBtn)

    expect(await screen.findByTestId('update-flow-dialog')).toBeInTheDocument()
    expect(approveSpy).not.toHaveBeenCalled()
  })

  it('an UNPARSEABLE manifest offers NO approve at all — never a bare one', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture('{ this is not valid json', 'Broken Manifest'),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(parkedSubscription)
    const approveSpy = vi.spyOn(apiClient.pluginMarketplace, 'approveAutoUpdate')
    vi.spyOn(apiClient.workloads.updates, 'list').mockResolvedValue({
      pluginInstanceId: instanceId,
      activeIntentId: null,
      intents: [],
    })
    vi.spyOn(apiClient.workloads.updates, 'parked').mockResolvedValue(null)
    vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue({
      ok: true,
      error: null,
      pluginInstanceId: instanceId,
      fromVersion: '1.0.0',
      toVersion: '2.0.0',
      workloads: [],
      addedWorkloadIds: [],
      removedWorkloadIds: [],
      anySecurityEscalation: false,
      anyProtocolFloorRaised: false,
      anyProtocolUnparseable: false,
      anyNewRequiredParameters: false,
      anyAddedWorkloadRequiresApproval: false,
      anyApiSchemaChanged: false,
      anyApiSchemaUnparseable: false,
      requiresApprove: false,
      informationalNotes: [],
      instances: [],
    })

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    expect(await screen.findByText(/does not name a plugin type/i)).toBeInTheDocument()
    expect(screen.queryByTestId('pending-approval-approve-btn')).not.toBeInTheDocument()
    expect(approveSpy).not.toHaveBeenCalled()
  })

  it('keeps the direct approve for a NON-deployment plugin (no diff to show)', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture(plainManifestJson, 'Acme Foo'),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(parkedSubscription)
    const approveSpy = vi.spyOn(apiClient.pluginMarketplace, 'approveAutoUpdate').mockResolvedValue({
      ...parkedSubscription,
      pendingApprovalVersion: null,
    })

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const approveBtn = await screen.findByTestId('pending-approval-approve-btn')
    await userEvent.click(approveBtn)

    await waitFor(() => expect(approveSpy).toHaveBeenCalledTimes(1))
    expect(approveSpy).toHaveBeenCalledWith(expect.any(String), parkedSubscription.pendingApprovalVersion)
    expect(screen.queryByTestId('update-flow-dialog')).toBeNull()
  })
})

describe('PluginMarketplaceDetailPage — user-initiated update routes deployment plugins through the consent dialog', () => {
  it('opens the consent-bearing install dialog for a deployment-bearing update (no blind install)', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture(deploymentManifestJson, 'Z-Wave'),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    vi.spyOn(apiClient.workloads.installPreview, 'consent').mockResolvedValue(consentPreview())
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({
      pluginTypeId: 'zwave',
      version: '2.0.0',
      artifactRejectedReason: null,
    })

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const updateBtn = await screen.findByTestId('user-update-btn')
    expect(installSpy).not.toHaveBeenCalled()

    await userEvent.click(updateBtn)

    expect(await screen.findByTestId('wizard-next')).toBeInTheDocument()
    expect(await screen.findByTestId('consent-ack')).toBeInTheDocument()
    const dialog = screen.getByRole('dialog')
    expect(within(dialog).getByText('Update to v2.0.0')).toBeInTheDocument()

    expect(installSpy).not.toHaveBeenCalled()
  })

  it('keeps the quick direct update for a NON-deployment plugin (no consent dialog)', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture(plainManifestJson, 'Acme Foo'),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({
      pluginTypeId: 'acme-foo',
      version: '2.0.0',
      artifactRejectedReason: null,
    })

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const updateBtn = await screen.findByTestId('user-update-btn')
    await userEvent.click(updateBtn)

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    const body = installSpy.mock.calls[0][1]
    expect(body.workloadConsentAcknowledged).toBeUndefined()
    expect(body.version).toBe('2.0.0')
    expect(screen.queryByTestId('wizard-next')).toBeNull()
  })

  it('routes an update of a type that is not assigned to a pool through the dialog with the pool picker', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture(plainManifestJson, 'Acme Foo'),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([
      {
        pluginTypeId: 'acme-foo',
        displayName: 'Acme Foo',
        description: '',
        category: 'x',
        instanceCount: 1,
        isLoaded: true,
        loadError: null,
        configurationSchema: [],
        poolId: null,
        runsInPool: true,
      } as never,
    ])
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({
      pluginTypeId: 'acme-foo',
      version: '2.0.0',
      artifactRejectedReason: null,
    })

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const updateBtn = await screen.findByTestId('user-update-btn')
    await waitFor(() => expect(updateBtn).toBeEnabled())
    await userEvent.click(updateBtn)
    expect(await screen.findByTestId('pool-picker')).toBeInTheDocument()
    expect(installSpy).not.toHaveBeenCalled()
    const submit = await screen.findByTestId('install-submit')
    await waitFor(() => expect(submit).toBeEnabled())
    await userEvent.click(submit)

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    expect(installSpy.mock.calls[0][1]).toMatchObject({ version: '2.0.0', poolId: 'default' })
  })

  it('fetches THIS instance\'s live workloads on open so the Parameters step can prefill the running config', async () => {
    const newerId = 'dddddddd-dddd-4ddd-8ddd-dddddddddddd'
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      { ...detailFixture(deploymentManifestJson, 'Z-Wave'), installedInstances: [
        { ...detailFixture(deploymentManifestJson, 'Z-Wave').installedInstances[0]!, displayName: 'Older' },
        { pluginInstanceId: newerId, displayName: 'Newer', isEnabled: false, currentVersion: '1.0.0' },
      ] },
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    vi.spyOn(apiClient.workloads.installPreview, 'consent').mockResolvedValue(consentPreview())
    const listSpy = vi.spyOn(apiClient.workloads, 'list').mockResolvedValue({
      instances: [{ resolvedParameters: { radioTcpEndpoint: '192.0.2.51:6638' } }],
      pluginHealth: [],
    } as unknown as WorkloadInstanceListResponse)

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const updateBtns = await screen.findAllByTestId('user-update-btn')
    expect(listSpy).not.toHaveBeenCalled()

    await userEvent.click(updateBtns[1]!)

    expect(await screen.findByTestId('wizard-next')).toBeInTheDocument()
    await waitFor(() => expect(listSpy).toHaveBeenCalledWith(newerId, expect.anything()))
  })
})

describe('PluginMarketplaceDetailPage — a version held by the host', () => {
  async function renderHeld(subscription: AutoUpdateSubscription) {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture(plainManifestJson, 'Acme Foo'),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(subscription)
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    return screen.findByTestId('pending-approval-alert')
  }

  it('names the backend as the reason and offers reject but no approve when an upgrade cures it', async () => {
    const approveSpy = vi.spyOn(apiClient.pluginMarketplace, 'approveAutoUpdate')
    const alert = await renderHeld({
      ...parkedSubscription,
      pendingApprovalAnomalies: [{ code: 'sdk_too_old', severity: 'critical', previous: null, candidate: null }],
      pendingApprovalIsRefusalHold: true,
      pendingApprovalHoldCuredByUpgrade: true,
    })

    expect(within(alert).getByText('Needs a newer Reeve backend')).toBeInTheDocument()
    expect(within(alert).getByText(/needs a newer backend/i)).toBeInTheDocument()
    expect(screen.getByTestId('pending-approval-approve-btn')).toBeDisabled()
    expect(screen.getByTestId('pending-approval-reject-btn')).toBeEnabled()
    expect(approveSpy).not.toHaveBeenCalled()
  })

  it('says no upgrade helps and offers no approve when the release is refused for good', async () => {
    const alert = await renderHeld({
      ...parkedSubscription,
      pendingApprovalAnomalies: [{ code: 'sdk_floor_missing', severity: 'critical', previous: null, candidate: null }],
      pendingApprovalIsRefusalHold: true,
      pendingApprovalHoldCuredByUpgrade: false,
    })

    expect(within(alert).getByText('Does not declare the Reeve SDK it needs')).toBeInTheDocument()
    expect(within(alert).getByText(/no upgrade of this backend runs this version/i)).toBeInTheDocument()
    expect(within(alert).queryByText(/taken automatically/i)).not.toBeInTheDocument()
    expect(screen.getByTestId('pending-approval-approve-btn')).toBeDisabled()
    expect(screen.getByTestId('pending-approval-reject-btn')).toBeEnabled()
  })

  it('names the platform as the reason when the release has no build for this host', async () => {
    const alert = await renderHeld({
      ...parkedSubscription,
      pendingApprovalAnomalies: [{ code: 'runtime_identifier_unsupported', severity: 'critical', previous: null, candidate: null }],
      pendingApprovalIsRefusalHold: true,
      pendingApprovalHoldCuredByUpgrade: false,
    })

    expect(within(alert).getByText('Not built for the platform of this host')).toBeInTheDocument()
    expect(screen.getByTestId('pending-approval-approve-btn')).toBeDisabled()
  })

  it('still offers approve for an anomaly that is not a host refusal', async () => {
    const alert = await renderHeld(parkedSubscription)

    expect(within(alert).getByText(/require operator approval/i)).toBeInTheDocument()
    expect(screen.getByTestId('pending-approval-approve-btn')).toBeEnabled()
  })
})
