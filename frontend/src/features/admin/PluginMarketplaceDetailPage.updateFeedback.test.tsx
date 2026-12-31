import { cleanup, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { apiClient } from '../../lib/api'
import { server } from '../../test/server'
import { queryClient } from '../../lib/queryClient'
import { renderApp, warmUpRoute } from '../../test/render'
import type {
  AutoUpdateSubscription,
  PluginMarketplaceDetail,
  PluginPermissionsResponse,
} from '../../contracts/generated/plugins'

const repoId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const instanceId = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'

const nonDeploymentManifestJson = JSON.stringify({
  pluginTypeId: 'zwave',
  version: '2.0.0',
  displayName: 'Z-Wave',
  capabilities: ['zwave'],
})

function detailFixture(overrides: Partial<PluginMarketplaceDetail> = {}): PluginMarketplaceDetail {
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
    manifestJson: nonDeploymentManifestJson,
    releases: [{ version: '2.0.0', releasedAtUtc: '2026-05-20T10:00:00Z', changelog: null, installCount: 1 }],
    installedInstances: [
      {
        pluginInstanceId: instanceId,
        displayName: 'Z-Wave',
        isEnabled: true,
        currentVersion: '1.0.0',
      },
    ],
    autoUpdateMode: 'None',
    isInstalled: true,
    installedVersion: '1.0.0',
    ...overrides,
  }
}

const cleanSubscription: AutoUpdateSubscription = {
  pluginTypeId: 'zwave',
  mode: 'None',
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

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

beforeAll(async () => {
  vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture({
    installedInstances: [
      { pluginInstanceId: instanceId, displayName: 'Older', isEnabled: true, currentVersion: '1.0.0' },
    ],
  }))
  vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
  vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
  await warmUpRoute(
    { path: `/app/admin/plugin-marketplace/${repoId}` },
    (wait) => screen.findAllByTestId('user-update-btn', {}, wait),
  )
  vi.restoreAllMocks()
}, 300_000)

describe('PluginMarketplaceDetailPage — non-deployment update feedback', () => {
  it('sends the newer row id when that row is updated', async () => {
    const newerId = 'dddddddd-dddd-4ddd-8ddd-dddddddddddd'
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture({
      installedInstances: [
        { pluginInstanceId: instanceId, displayName: 'Older', isEnabled: true, currentVersion: '1.0.0' },
        { pluginInstanceId: newerId, displayName: 'Newer', isEnabled: false, currentVersion: '1.0.0' },
      ],
    }))
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({} as never)

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    const updateButtons = await screen.findAllByTestId('user-update-btn')
    await userEvent.click(updateButtons[1]!)

    await waitFor(() => expect(installSpy).toHaveBeenCalled())
    expect(installSpy.mock.calls[0]?.[1]).toMatchObject({ instanceId: newerId, displayName: 'Newer' })
  })

  function serveUpdatablePlugin() {
    server.use(
      http.get('*/api/plugins/marketplace/:repositoryId', () => HttpResponse.json(detailFixture())),
      http.get('*/api/plugins/types/:pluginTypeId/auto-update', () => HttpResponse.json(cleanSubscription)),
    )
    const installs: unknown[] = []
    server.use(http.post('*/api/plugins/repositories/:repositoryId/install', async ({ request }) => {
      installs.push(await request.json())
      return HttpResponse.json({})
    }))
    return installs
  }

  it('keeps the update button disabled while the current grant is still loading', async () => {
    const installs = serveUpdatablePlugin()
    let releasePermissions: () => void = () => {}
    const held = new Promise<void>((resolve) => { releasePermissions = resolve })
    server.use(http.get('*/api/plugins/types/:pluginTypeId/permissions', async () => {
      await held
      return HttpResponse.json(emptyPermissions())
    }))

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    expect(await screen.findByTestId('user-update-btn')).toBeDisabled()
    expect(installs).toHaveLength(0)

    releasePermissions()
    await waitFor(() => expect(screen.getByTestId('user-update-btn')).toBeEnabled())
  })

  it('blocks the update and says so when the current grant could not be read', async () => {
    const installs = serveUpdatablePlugin()
    server.use(http.get('*/api/plugins/types/:pluginTypeId/permissions', () =>
      HttpResponse.json({ title: 'Server error', status: 500 }, { status: 500 })))

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const notice = await screen.findByTestId('update-grant-unreadable')
    expect(notice).toHaveTextContent(/could not be read/i)
    expect(screen.getByTestId('user-update-btn')).toBeDisabled()
    expect(installs).toHaveLength(0)

    server.use(http.get('*/api/plugins/types/:pluginTypeId/permissions', () => HttpResponse.json(emptyPermissions())))
    await userEvent.click(within(notice).getByRole('button', { name: 'Retry' }))

    await waitFor(() => expect(screen.queryByTestId('update-grant-unreadable')).not.toBeInTheDocument())
    expect(screen.getByTestId('user-update-btn')).toBeEnabled()
  })

  it('shows an in-progress indicator while a non-deployment update runs', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    let resolveInstall: (v: unknown) => void = () => {}
    vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockImplementation(() => new Promise((resolve) => { resolveInstall = resolve as (v: unknown) => void }))

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    await userEvent.click(await screen.findByTestId('user-update-btn'))

    expect(await screen.findByTestId('plugin-update-running')).toBeInTheDocument()
    expect(screen.getByTestId('user-update-btn')).toBeDisabled()

    resolveInstall({ artifactRejectedReason: null })
  })

  it('confirms completion with the new version and refreshes without a reload', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({ artifactRejectedReason: null } as never)
    const invalidate = vi.spyOn(queryClient, 'invalidateQueries')

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    await userEvent.click(await screen.findByTestId('user-update-btn'))

    expect(await screen.findByTestId('plugin-update-done')).toHaveTextContent('2.0.0')
    await waitFor(() => {
      const keys = invalidate.mock.calls.map((c) => JSON.stringify(c[0]?.queryKey))
      expect(keys.some((k) => k === '["plugins","instances"]')).toBe(true)
    })
  })

  it('does not confirm success when the backend is too old for the new version', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({
      hostUpgradeReason: 'Manifest requires backend >= 2.39.0; running host is 2.37.1.',
      artifactRejectedReason: null,
    } as never)

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    await userEvent.click(await screen.findByTestId('user-update-btn'))

    const alert = await screen.findByTestId('plugin-update-host-upgrade')
    expect(alert).toHaveTextContent('2.39.0')
    expect(alert).toHaveTextContent('2.37.1')

    expect(screen.queryByTestId('plugin-update-done')).not.toBeInTheDocument()
  })

  it('shows why the artifact was rejected', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({
      artifactRejectedReason: 'echo_mismatch',
    } as never)

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    await userEvent.click(await screen.findByTestId('user-update-btn'))

    const alert = await screen.findByTestId('plugin-update-artifact-rejected')
    expect(alert).toHaveTextContent('echo_mismatch')
    expect(alert).toHaveTextContent(/install a different version, or remove the conflict it names/i)
  })

  it('withholds the Updated confirmation for a refused artifact', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({
      artifactRejectedReason: 'echo_mismatch',
    } as never)

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    await userEvent.click(await screen.findByTestId('user-update-btn'))
    await screen.findByTestId('plugin-update-artifact-rejected')

    expect(screen.queryByTestId('plugin-update-done')).not.toBeInTheDocument()
  })

  it('drops a stale rejection alert when a later update installs cleanly', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValueOnce({ artifactRejectedReason: 'echo_mismatch' } as never)
      .mockResolvedValueOnce({ artifactRejectedReason: null } as never)

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    await userEvent.click(await screen.findByTestId('user-update-btn'))
    await screen.findByTestId('plugin-update-artifact-rejected')

    await userEvent.click(screen.getByTestId('user-update-btn'))

    expect(await screen.findByTestId('plugin-update-done')).toHaveTextContent('2.0.0')
    expect(screen.queryByTestId('plugin-update-artifact-rejected')).not.toBeInTheDocument()
  })

  it('surfaces a failed non-deployment update', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    vi.spyOn(apiClient.pluginRepositories, 'install').mockRejectedValue(new Error('registry unreachable'))

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    await userEvent.click(await screen.findByTestId('user-update-btn'))

    expect(await screen.findByText(/registry unreachable/)).toBeInTheDocument()
  })

  it('keeps what was granted, covers the hosts of an all-hosts grant and asks nothing again for a declined permission', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture({
      manifestJson: JSON.stringify({
        pluginTypeId: 'zwave',
        version: '2.0.0',
        displayName: 'Z-Wave',
        permissions: [{ code: 'devices.read', required: false }, { code: 'devices.write', required: false }],
        hosts: ['api.example.com'],
      }),
    }))
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(cleanSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue({
      ...emptyPermissions(),
      permissions: [
        { code: 'devices.read', requested: true, granted: true },
        { code: 'devices.write', requested: true, granted: false },
      ],
      allHostsGranted: true,
    } as never)
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({ artifactRejectedReason: null } as never)

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    await userEvent.click(await screen.findByTestId('user-update-btn'))

    await waitFor(() => expect(installSpy).toHaveBeenCalled())
    expect(installSpy.mock.calls[0]?.[1]).toMatchObject({
      grantedPermissions: ['devices.read'],
      grantedHosts: ['api.example.com'],
    })
  })

  const heldSubscription: AutoUpdateSubscription = {
    ...cleanSubscription,
    pendingApprovalVersion: '2.0.0',
    pendingApprovalDetectedUtc: '2026-07-08T10:00:00Z',
  }

  async function renderHeldUpdate() {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(heldSubscription)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    await screen.findByTestId('pending-approval-alert')
  }

  it.each([
    ['approve', 'approveAutoUpdate', 'Approving...'],
    ['reject', 'rejectAutoUpdate', 'Rejecting...'],
  ] as const)('says it is busy while the %s of a held update runs, then shows why it failed', async (action, method, busy) => {
    let fail: (reason: Error) => void = () => {}
    const call = vi.spyOn(apiClient.pluginMarketplace, method)
      .mockImplementation(() => new Promise<never>((_, reject) => { fail = reject }))
    await renderHeldUpdate()
    const button = screen.getByTestId(`pending-approval-${action}-btn`)

    await userEvent.click(button)

    await waitFor(() => expect(button).toHaveTextContent(busy))
    expect(call).toHaveBeenCalledWith('zwave', '2.0.0')
    fail(new Error(`The ${action} was refused.`))
    expect(await screen.findByText(`The ${action} was refused.`)).toBeInTheDocument()
  })
})
