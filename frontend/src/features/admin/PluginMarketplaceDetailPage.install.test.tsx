import { act, cleanup, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { renderApp, warmUpRoute } from '../../test/render'
import type { PluginMarketplaceDetail, PluginPermissionsResponse } from '../../contracts/generated/plugins'

const repoId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'

const manifestJson = JSON.stringify({
  pluginTypeId: 'acme-foo',
  version: '2.0.0',
  displayName: 'Acme Foo',
  dllAssetName: 'Reeve.Plugins.AcmeFoo.dll',
  capabilities: ['lights'],
  permissions: [{ code: 'devices.control', required: true }],
  deviceTypes: ['Climate'],
})

function emptyPermissions(): PluginPermissionsResponse {
  return {
    repositoryId: repoId,
    pluginTypeId: 'acme-foo',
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

function detailFixture(overrides: Partial<PluginMarketplaceDetail> = {}): PluginMarketplaceDetail {
  return {
    repositoryId: repoId,
    slug: 'acme/reeve-foo',
    displayName: 'Acme Foo',
    author: 'Acme Inc.',
    description: 'demo',
    readmeUrl: null,
    latestVersion: '2.0.0',
    signatureStatus: 'Signed',
    capabilities: ['lights'],
    screenshotUrls: [],
    iconUrl: null,
    installCount: 1,
    lastUpdatedUtc: '2026-05-20T10:00:00Z',
    manifestJson,
    releases: [{ version: '2.0.0', releasedAtUtc: '2026-05-20T10:00:00Z', changelog: null, installCount: 1 }],
    installedInstances: [],
    autoUpdateMode: 'None',
    isInstalled: false,
    ...overrides,
  }
}

const installResponse = {
  pluginTypeId: 'acme-foo',
  version: '2.0.0',
  assemblyPath: '/plugins/acme-foo/Reeve.Plugins.AcmeFoo.dll',
}

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

beforeAll(async () => {
  vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
  vi.spyOn(apiClient.pluginPools, 'list').mockResolvedValue([])
  await warmUpRoute(
    { path: `/app/admin/plugin-marketplace/${repoId}?install=1` },
    (wait) => screen.findByTestId('no-plugin-pool-notice', {}, wait),
  )
  vi.restoreAllMocks()
}, 300_000)

describe('PluginMarketplaceDetailPage without a plugin pool', () => {
  it('withNoPoolInstallIsUnavailable', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginPools, 'list').mockResolvedValue([])

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?install=1` })

    expect(await screen.findByTestId('no-plugin-pool-notice')).toHaveTextContent('Create a pool in Settings > Plugins > Pools')
    const installButton = screen.getByRole('button', { name: /^install$/i })
    expect(installButton).toBeDisabled()
    expect(installButton).toHaveAttribute('title', expect.stringContaining('no plugin pool exists'))
    expect(screen.queryByTestId('install-submit')).not.toBeInTheDocument()
  })

  it('withNoPoolUpdateIsUnavailableButUninstallStays', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture({
      isInstalled: true,
      installedVersion: '1.0.0',
      installedInstances: [{ pluginInstanceId: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc', displayName: 'Acme Foo', isEnabled: true, currentVersion: '1.0.0' }],
    }))
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginPools, 'list').mockResolvedValue([])

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await screen.findByTestId('no-plugin-pool-notice')
    const update = await screen.findByTestId('user-update-btn')
    expect(update).toBeDisabled()
    expect(update).toHaveAttribute('title', expect.stringContaining('no plugin pool exists'))
    expect(screen.getByTestId('uninstall-type')).toBeEnabled()
  })
})

const poolFixture = {
  id: 'default',
  name: 'Default pool',
  connected: true,
  since: '2026-05-20T10:00:00Z',
  replicaId: null,
  build: '1.0.0',
  types: [],
  requiredProcesses: 1,
  isDefault: true,
  hostReplicaId: null,
}

const installedFixture = () => detailFixture({
  isInstalled: true,
  installedVersion: '1.0.0',
  installedInstances: [{ pluginInstanceId: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc', displayName: 'Acme Foo', isEnabled: true, currentVersion: '1.0.0' }],
})

describe('PluginMarketplaceDetailPage while the plugin pools load or fail', () => {
  it('theInstallDeepLinkWaitsForThePoolsToLoad', async () => {
    let resolvePools: (pools: typeof poolFixture[]) => void = () => {}
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginPools, 'list').mockReturnValue(new Promise((resolve) => { resolvePools = resolve }) as never)

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?install=1` })

    const installButton = await screen.findByRole('button', { name: /^install$/i })
    expect(installButton).toBeDisabled()
    expect(screen.queryByTestId('install-submit')).not.toBeInTheDocument()

    await act(async () => { resolvePools([poolFixture]) })

    expect(await screen.findByTestId('install-submit')).toBeInTheDocument()
  })

  it('theUpdateDeepLinkWaitsForThePoolsToLoad', async () => {
    let resolvePools: (pools: typeof poolFixture[]) => void = () => {}
    const deploymentManifestJson = JSON.stringify({
      pluginTypeId: 'acme-foo',
      version: '2.0.0',
      displayName: 'Acme Foo',
      capabilities: ['lights'],
      deployment: { schemaVersion: 1, workloads: [{ id: 'coordinator' }] },
    })
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue({
      ...installedFixture(),
      manifestJson: deploymentManifestJson,
    })
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginPools, 'list').mockReturnValue(new Promise((resolve) => { resolvePools = resolve }) as never)

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?update=1` })

    const update = await screen.findByTestId('user-update-btn')
    expect(update).toBeDisabled()
    expect(screen.getByTestId('uninstall-type')).toBeEnabled()
    expect(screen.queryByRole('dialog', { name: /Update to v2\.0\.0/i })).not.toBeInTheDocument()

    await act(async () => { resolvePools([poolFixture]) })

    expect(await screen.findByRole('dialog', { name: /Update to v2\.0\.0/i })).toBeInTheDocument()
  })

  it('aFailedPoolListKeepsInstallUnavailableWithAPlainReason', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginPools, 'list').mockRejectedValue(new ApiError('Pool hosts unreadable', 503))

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?install=1` })

    const notice = await screen.findByTestId('no-plugin-pool-notice')
    expect(notice).toHaveTextContent('plugin pools could not be read')
    expect(notice).not.toHaveTextContent('Choose the pool')
    const installButton = screen.getByRole('button', { name: /^install$/i })
    expect(installButton).toBeDisabled()
    expect(installButton).toHaveAttribute('title', expect.stringContaining('plugin pools could not be read'))
    expect(screen.queryByTestId('install-submit')).not.toBeInTheDocument()
  })

  it('aFailedPoolListKeepsUpdateUnavailableButUninstallStays', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(installedFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginPools, 'list').mockRejectedValue(new ApiError('Pool hosts unreadable', 503))

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?update=1` })

    await screen.findByTestId('no-plugin-pool-notice')
    const update = await screen.findByTestId('user-update-btn')
    expect(update).toBeDisabled()
    expect(update).toHaveAttribute('title', expect.stringContaining('plugin pools could not be read'))
    expect(screen.getByTestId('uninstall-type')).toBeEnabled()
  })
})

describe('PluginMarketplaceDetailPage first-time install', () => {
  it('offers a real Install action when the plugin has no installed instances and installs it', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse)

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const installButton = await screen.findByRole('button', { name: /^install$/i })
    await userEvent.click(installButton)

    const permRow = await screen.findByTestId('perm-row-devices.control')
    expect((permRow.querySelector('input[type="checkbox"]') as HTMLInputElement).checked).toBe(true)

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    expect(installSpy).toHaveBeenCalledWith(repoId, {
      version: '2.0.0',
      displayName: 'Acme Foo',
      isEnabled: false,
      grantedPermissions: ['devices.control'],
      grantedDeviceTypes: ['Climate'],
      grantedHosts: [],
      poolId: 'default',
    })
  })

  it('auto-opens the install dialog when navigated with ?install=1 (the marketplace card deep link)', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse)

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?install=1` })

    await screen.findByTestId('install-submit')
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))
    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    expect(installSpy.mock.calls[0][0]).toBe(repoId)
  })

  it('across repos does NOT leak the deep-link install wizard onto a different plugin on route-reused navigation', async () => {
    const repoB = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockImplementation((rid: string) =>
      Promise.resolve(detailFixture({ repositoryId: rid, displayName: rid === repoB ? 'Plugin B' : 'Plugin A' })),
    )

    const { router } = await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?install=1` })

    expect(await screen.findByTestId('install-submit')).toBeInTheDocument()

    await act(async () => {
      await router.navigate(`/app/admin/plugin-marketplace/${repoB}`)
    })

    expect(await screen.findByText('Plugin B')).toBeInTheDocument()
    expect(screen.queryByTestId('install-submit')).not.toBeInTheDocument()
  })

  it('cross-repo: does NOT leak the MANUAL-open install wizard onto a different plugin on route-reused navigation', async () => {
    const repoB = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockImplementation((rid: string) =>
      Promise.resolve(detailFixture({ repositoryId: rid, displayName: rid === repoB ? 'Plugin B' : 'Plugin A' })),
    )

    const { router } = await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await userEvent.click(await screen.findByRole('button', { name: /^install$/i }))
    expect(await screen.findByTestId('install-submit')).toBeInTheDocument()

    await act(async () => {
      await router.navigate(`/app/admin/plugin-marketplace/${repoB}`)
    })

    expect(await screen.findByText('Plugin B')).toBeInTheDocument()
    expect(screen.queryByTestId('install-submit')).not.toBeInTheDocument()
  })

  it('does not offer a first-time Install action when an instance is already installed', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture({
        installedInstances: [
          {
            pluginInstanceId: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
            displayName: 'Acme Foo',
            isEnabled: true,
            currentVersion: '2.0.0',
          },
        ],
        isInstalled: true,
        installedVersion: '2.0.0',
      }),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    expect(await screen.findByText(/Auto-update/i)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^install$/i })).not.toBeInTheDocument()
    expect(screen.queryByTestId('install-submit')).not.toBeInTheDocument()
  })

  it('offers the auto-update control, and no first-time Install, when installed with zero instances', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture({ installedInstances: [], isInstalled: true, installedVersion: '2.0.0' }),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    expect(await screen.findByText(/Auto-update/i)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^install$/i })).not.toBeInTheDocument()
    expect(await screen.findByRole('combobox', { name: /mode/i })).toBeInTheDocument()
  })

  it('runs the 409 requires_confirmation anomaly round-trip on the marketplace install path', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    const anomalies = [{ code: 'dll_name_changed', severity: 'warning', previous: 'Old.dll', candidate: 'New.dll' }]
    const installSpy = vi
      .spyOn(apiClient.pluginRepositories, 'install')
      .mockRejectedValueOnce(new ApiError('Confirmation required', 409, undefined, { reason: 'requires_confirmation', anomalies }))
      .mockResolvedValueOnce(installResponse)

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?install=1` })

    await screen.findByTestId('install-submit')
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    expect(await screen.findByRole('dialog', { name: /Confirm plugin changes/i })).toBeInTheDocument()
    await userEvent.click(screen.getByRole('checkbox', { name: /acknowledge-anomalies/i }))
    await userEvent.click(screen.getByTestId('anomaly-confirm'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(2))
    expect(installSpy.mock.calls[1][1].acknowledgedAnomalies).toEqual(['dll_name_changed'])
  })

  it('shows the requires-restart snackbar when the marketplace install response RequiresRestart is true', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({ ...installResponse, requiresRestart: true, artifactRejectedReason: null })

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?install=1` })

    await screen.findByTestId('install-submit')
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    expect(await screen.findByTestId('install-requires-restart-snackbar')).toBeInTheDocument()
  })
})

describe('PluginMarketplaceDetailPage source switch', () => {
  it('offers a source switch on a mirror and updates the existing instance without config or a new instance', async () => {
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
    const mirrorManifest = JSON.stringify({
      ...JSON.parse(manifestJson),
      configSchema: [{ name: 'Port', label: 'Port', type: 'text', defaultValue: '80' }],
    })
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture({
        manifestJson: mirrorManifest,
        installedFrom: {
          repositoryId: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb',
          slug: 'acme/original',
          installedVersion: '1.0.0',
          instances: [
            {
              pluginInstanceId: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
              displayName: 'Living room',
              isEnabled: true,
              currentVersion: '1.0.0',
            },
          ],
        },
      }),
    )
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse)
    const createSpy = vi.spyOn(apiClient.plugins, 'createInstance')

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    expect(screen.queryByRole('button', { name: /^install$/i })).toBeNull()
    await userEvent.click(await screen.findByTestId('switch-source'))
    expect(await screen.findByTestId('source-switch-notice')).toHaveTextContent('acme/original')

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    const request = installSpy.mock.calls[0][1]
    expect(request.instanceId).toBe('cccccccc-cccc-4ccc-8ccc-cccccccccccc')
    expect(request.displayName).toBe('Living room')
    expect(request).not.toHaveProperty('config')
    expect(createSpy).not.toHaveBeenCalled()
  })
})

describe('PluginMarketplaceDetailPage deployment section', () => {
  it('renders the informational deployment section when the plugin ships workloads', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture({
      deployment: {
        hasDeployment: true,
        workloadKinds: ['single-node'],
        privileges: ['capability:NET_ADMIN', 'hostNetwork'],
        hasUnsupportedPodPatch: true,
        crossRegistry: null,
      },
    }))

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const section = await screen.findByTestId('deployment-section')
    expect(section).toHaveTextContent('Kinds: single-node')
    expect(section).toHaveTextContent('NET_ADMIN capability')
    expect(screen.getByText('Uses raw pod-spec overrides')).toBeInTheDocument()
  })

  it('renders NO deployment section for a plain plugin', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await screen.findByText('v2.0.0')
    expect(screen.queryByTestId('deployment-section')).not.toBeInTheDocument()
  })
})
