import { cleanup, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { renderApp, warmUpRoute } from '../../test/render'
import type { PluginMarketplaceDetail, PluginPermissionsResponse, PluginRepositoryRelease } from '../../contracts/generated/plugins'

const repoId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'

const manifestJson = JSON.stringify({
  pluginTypeId: 'acme-foo',
  version: '2.0.0',
  displayName: 'Acme Foo',
  dllAssetName: 'Reeve.Plugins.AcmeFoo.dll',
  permissions: [{ code: 'devices.control', required: true }],
  deviceTypes: ['Climate'],
})

function release(overrides: Partial<PluginRepositoryRelease> & { version: string }): PluginRepositoryRelease {
  return {
    id: `id-${overrides.version}`,
    repositoryId: repoId,
    releasedAtUtc: '2026-05-20T10:00:00Z',
    manifestJson,
    assetDownloadUrl: 'https://example/asset',
    sha256: 'deadbeefcafe',
    isYanked: false,
    createdAtUtc: '2026-05-20T10:00:00Z',
    ...overrides,
  }
}

const releases: PluginRepositoryRelease[] = [
  release({ version: '2.10.0' }),
  release({ version: '2.9.0' }),
  release({ version: '2.8.0' }),
  release({ version: '1.0.0', isYanked: true }),
]

function detailFixture(overrides: Partial<PluginMarketplaceDetail> = {}): PluginMarketplaceDetail {
  return {
    repositoryId: repoId,
    slug: 'acme/reeve-foo',
    displayName: 'Acme Foo',
    author: 'Acme Inc.',
    description: 'demo',
    readmeUrl: null,
    latestVersion: '2.10.0',
    signatureStatus: 'Signed',
    capabilities: ['lights'],
    screenshotUrls: [],
    iconUrl: null,
    installCount: 1,
    lastUpdatedUtc: '2026-05-20T10:00:00Z',
    manifestJson,
    releases: [],
    installedInstances: [
      {
        pluginInstanceId: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
        displayName: 'Acme Foo',
        isEnabled: true,
        currentVersion: '2.9.0',
      },
    ],
    autoUpdateMode: 'None',
    isInstalled: true,
    installedVersion: '2.9.0',
    ...overrides,
  }
}

function permissionsFixture(): PluginPermissionsResponse {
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

function mockApis(detail = detailFixture()) {
  vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detail)
  vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
  vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue(releases)
  vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(permissionsFixture())
}

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

beforeAll(async () => {
  mockApis()
  vi.spyOn(apiClient.pluginPools, 'list').mockResolvedValue([])
  await warmUpRoute({ path: `/app/admin/plugin-marketplace/${repoId}` }, async (wait) => {
    await screen.findByTestId('version-row-2.8.0', {}, wait)
    await waitFor(() => expect(screen.getByTestId('version-action-2.10.0')).toBeDisabled(), wait)
  })
  vi.restoreAllMocks()
}, 300_000)

describe('PluginMarketplaceDetailPage — Versions section without a plugin pool', () => {
  it('withNoPoolInstallIsUnavailable', async () => {
    mockApis()
    vi.spyOn(apiClient.pluginPools, 'list').mockResolvedValue([])

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await screen.findByTestId('version-row-2.8.0')
    for (const version of ['2.10.0', '2.8.0']) {
      const action = screen.getByTestId(`version-action-${version}`)
      await waitFor(() => expect(action).toBeDisabled())
      expect(action).toHaveAttribute('title', expect.stringContaining('no plugin pool exists'))
    }
  })
})

describe('PluginMarketplaceDetailPage — Versions section with a failed pool list', () => {
  it('aFailedPoolListDisablesTheVersionActions', async () => {
    mockApis()
    vi.spyOn(apiClient.pluginPools, 'list').mockRejectedValue(new ApiError('Pool hosts unreadable', 503))

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await screen.findByTestId('version-row-2.8.0')
    const action = screen.getByTestId('version-action-2.8.0')
    await waitFor(() => expect(action).toHaveAttribute('title', expect.stringContaining('plugin pools could not be read')))
    expect(action).toBeDisabled()
  })
})

describe('PluginMarketplaceDetailPage — Versions section', () => {
  it('renders a row per release with status chips + the installed row marked & disabled', async () => {
    mockApis()
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    expect(await screen.findByTestId('version-row-2.10.0')).toBeInTheDocument()
    expect(screen.getByTestId('version-row-2.9.0')).toBeInTheDocument()
    expect(screen.getByTestId('version-row-2.8.0')).toBeInTheDocument()
    expect(screen.getByTestId('version-row-1.0.0')).toBeInTheDocument()

    expect(within(screen.getByTestId('version-row-2.10.0')).getByText('Latest')).toBeInTheDocument()

    const installedRow = screen.getByTestId('version-row-2.9.0')
    const installedBtn = within(installedRow).getByTestId('version-action-2.9.0')
    expect(installedBtn).toBeDisabled()
    expect(installedBtn).toHaveTextContent('Installed')
    expect(within(installedRow).getAllByText('Installed').length).toBeGreaterThanOrEqual(2)

    expect(within(screen.getByTestId('version-row-1.0.0')).getByText('Yanked')).toBeInTheDocument()

    expect(within(screen.getByTestId('version-row-2.10.0')).getByTestId('version-action-2.10.0')).toHaveTextContent('Update')
    expect(within(screen.getByTestId('version-row-2.8.0')).getByTestId('version-action-2.8.0')).toHaveTextContent('Roll back')
  })

  it('shows the platforms of an executable and why a version does not install here, and no platforms for a DLL', async () => {
    const refusal = 'The plugin is built for linux-arm64; this host runs on linux-x64.'
    mockApis()
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([
      release({
        version: '2.10.0',
        manifestJson: JSON.stringify({ pluginTypeId: 'acme-foo', executable: 'acme-foo', builds: [{ runtimeIdentifier: 'linux-arm64' }] }),
        platformRefusal: refusal,
      }),
      release({ version: '2.8.0' }),
    ])
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const refused = await screen.findByTestId('version-row-2.10.0')
    const dll = screen.getByTestId('version-row-2.8.0')
    await waitFor(() => expect(within(dll).getByTestId('version-action-2.8.0')).toBeEnabled())
    expect(refused).toHaveTextContent('Platforms: linux-arm64')
    expect(refused).toHaveTextContent(refusal)
    expect(within(refused).getByTestId('version-action-2.10.0')).toBeDisabled()
    expect(dll).not.toHaveTextContent('Platforms')
  })

  it('shows the Python a version needs, says when no pool fits, and shows nothing for a plugin without Python', async () => {
    const refusal = 'No pool has a Python this version runs on. Choose Python 3.15 in the settings of a pool.'
    mockApis()
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([
      release({
        version: '2.10.0',
        python: { needed: 'Python 3.15', unfitPools: [{ poolId: 'default', reason: 'The pool has Python 3.14.' }], refusal },
      }),
      release({
        version: '2.8.0',
        python: { needed: 'Python 3.13 or later', unfitPools: [{ poolId: 'attic', reason: 'The pool has no Python.' }], refusal: null },
      }),
      release({ version: '2.7.0' }),
    ])
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const fitting = await screen.findByTestId('version-row-2.8.0')
    await waitFor(() => expect(within(fitting).getByTestId('version-action-2.8.0')).toBeEnabled())
    expect(fitting).toHaveTextContent('Runs on Python 3.13 or later')
    expect(fitting).not.toHaveTextContent('no Python')
    const refused = screen.getByTestId('version-row-2.10.0')
    expect(refused).toHaveTextContent('Runs on Python 3.15')
    expect(refused).toHaveTextContent(refusal)
    expect(within(refused).getByTestId('version-action-2.10.0')).toBeDisabled()
    expect(within(refused).getByTestId('version-action-2.10.0')).toHaveAttribute('title', refusal)
    expect(screen.getByTestId('version-row-2.7.0')).not.toHaveTextContent('Python')
  })

  const typeEntry = (poolId: string | null) => ({
    pluginTypeId: 'acme-foo',
    displayName: 'Acme Foo',
    description: '',
    category: 'x',
    instanceCount: 0,
    isLoaded: true,
    loadError: null,
    configurationSchema: [],
    poolId,
    runsInPool: true,
  })

  async function rollBackOverATypeWithoutAnInstance() {
    mockApis(detailFixture({ installedInstances: [] }))
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({
      pluginTypeId: 'acme-foo',
      version: '2.8.0',
    })
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    await screen.findByTestId('version-row-2.8.0')
    await userEvent.click(screen.getByTestId('version-action-2.8.0'))
    await screen.findByRole('dialog', { name: /Install version 2\.8\.0/i })
    return installSpy
  }

  it('anInstalledTypeMissingFromTheTypeListShowsNoPickerAndSendsNoPool', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([])
    const installSpy = await rollBackOverATypeWithoutAnInstance()

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    expect(screen.queryByTestId('pool-picker')).not.toBeInTheDocument()
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    expect(installSpy.mock.calls[0][1]).not.toHaveProperty('poolId')
  })

  it('anInstalledTypeWithoutAnAssignmentOffersThePicker', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([typeEntry(null) as never])
    const installSpy = await rollBackOverATypeWithoutAnInstance()

    await screen.findByTestId('pool-picker')
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    expect(installSpy.mock.calls[0][1]).toMatchObject({ poolId: 'default' })
  })

  it('aRollBackOverAnInstalledTypeWithoutAnInstanceOffersNoInstanceFieldsAndCreatesNone', async () => {
    const configured = JSON.stringify({
      ...JSON.parse(manifestJson),
      configSchema: [{ name: 'Port', label: 'Port', type: 'text', defaultValue: '80' }],
    })
    mockApis(detailFixture({ installedInstances: [], installedVersion: undefined }))
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([
      release({ version: '2.8.0', manifestJson: configured }),
    ])
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([])
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({
      pluginTypeId: 'acme-foo',
      version: '2.8.0',
    })
    const createSpy = vi.spyOn(apiClient.plugins, 'createInstance')
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    await userEvent.click(await screen.findByTestId('version-action-2.8.0'))
    await screen.findByRole('dialog', { name: /version 2\.8\.0/i })

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    expect(screen.queryByLabelText(/instance display name/i)).not.toBeInTheDocument()
    expect(screen.queryByTestId('pool-picker')).not.toBeInTheDocument()
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    await waitFor(() => expect(screen.queryByTestId('install-submit')).not.toBeInTheDocument())
    expect(installSpy.mock.calls[0][1]).not.toHaveProperty('poolId')
    expect(installSpy.mock.calls[0][1]).not.toHaveProperty('instanceId')
    expect(createSpy).not.toHaveBeenCalled()
  })

  it('filters rows by the case-insensitive version search box', async () => {
    mockApis()
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await screen.findByTestId('version-row-2.8.0')
    await userEvent.type(screen.getByLabelText('search versions'), '2.8')

    await waitFor(() => {
      expect(screen.queryByTestId('version-row-2.10.0')).not.toBeInTheDocument()
    })
    expect(screen.getByTestId('version-row-2.8.0')).toBeInTheDocument()
    expect(screen.queryByTestId('version-row-2.9.0')).not.toBeInTheDocument()
    expect(screen.queryByTestId('version-row-1.0.0')).not.toBeInTheDocument()
  })

  it('clicking an older version\'s "Roll back" opens the install dialog seeded with that version', async () => {
    mockApis()
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await screen.findByTestId('version-row-2.8.0')
    await userEvent.click(screen.getByTestId('version-action-2.8.0'))

    expect(await screen.findByRole('dialog', { name: /Install version 2\.8\.0/i })).toBeInTheDocument()
    const dialog = screen.getByRole('dialog', { name: /Install version 2\.8\.0/i })
    expect(within(dialog).getByText('2.8.0')).toBeInTheDocument()
    expect(screen.getByTestId('install-submit')).toBeInTheDocument()
  })

  it('renders "Reinstall" for a prerelease sharing the installed numeric core', async () => {
    const withPrerelease = [...releases, release({ version: '2.9.0-rc.1' })]
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue(withPrerelease)
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const row = await screen.findByTestId('version-row-2.9.0-rc.1')
    const btn = within(row).getByTestId('version-action-2.9.0-rc.1')
    expect(btn).toHaveTextContent('Reinstall')
    expect(btn).toBeEnabled()
  })

  it('shows a spinner while the releases query is pending', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockReturnValue(new Promise(() => {}))
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const section = await screen.findByTestId('plugin-versions-section')
    expect(await within(section).findByRole('progressbar')).toBeInTheDocument()
    expect(within(section).queryByTestId('version-row-2.10.0')).not.toBeInTheDocument()
  })

  it('shows an error alert when the releases query fails', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockRejectedValue(new Error('Failed to load versions'))
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const section = await screen.findByTestId('plugin-versions-section')
    const alert = await within(section).findByRole('alert', {}, { timeout: 5000 })
    expect(alert).toHaveTextContent('Failed to load versions')
  })

  it('shows the empty-state copy when the repository has no releases', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([])
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const section = await screen.findByTestId('plugin-versions-section')
    expect(await within(section).findByText('No versions in the repository.')).toBeInTheDocument()
  })

  it('clamps the page to the last populated page when a search shrinks the result set', async () => {
    const many = Array.from({ length: 15 }, (_, i) => release({ version: `3.0.${i}` }))
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue(many)
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await screen.findByTestId('version-row-3.0.0')
    await userEvent.click(screen.getByRole('button', { name: /next page/i }))
    await waitFor(() => expect(screen.getByTestId('version-row-3.0.14')).toBeInTheDocument())
    expect(screen.queryByTestId('version-row-3.0.0')).not.toBeInTheDocument()

    await userEvent.type(screen.getByLabelText('search versions'), '3.0.2')
    await waitFor(() => expect(screen.getByTestId('version-row-3.0.2')).toBeInTheDocument())
    expect(screen.queryByText('No versions match your search.')).not.toBeInTheDocument()
  })

  it('requires confirmation before installing a yanked version, then opens the seeded dialog', async () => {
    mockApis()
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await screen.findByTestId('version-row-1.0.0')
    await userEvent.click(screen.getByTestId('version-action-1.0.0'))

    const confirm = await screen.findByRole('dialog', { name: /Yanked version/i })
    expect(within(confirm).getByText(/has been yanked/i)).toBeInTheDocument()
    expect(screen.queryByRole('dialog', { name: /Install version 1\.0\.0/i })).not.toBeInTheDocument()

    await userEvent.click(within(confirm).getByRole('button', { name: /Install anyway/i }))
    const installDialog = await screen.findByRole('dialog', { name: /Install version 1\.0\.0/i })
    expect(within(installDialog).getByText('1.0.0')).toBeInTheDocument()
  })

  it('cancelling the yanked confirmation does not open the install dialog', async () => {
    mockApis()
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await screen.findByTestId('version-row-1.0.0')
    await userEvent.click(screen.getByTestId('version-action-1.0.0'))

    const confirm = await screen.findByRole('dialog', { name: /Yanked version/i })
    await userEvent.click(within(confirm).getByRole('button', { name: /Cancel/i }))

    await waitFor(() =>
      expect(screen.queryByRole('dialog', { name: /Yanked version/i })).not.toBeInTheDocument(),
    )
    expect(screen.queryByRole('dialog', { name: /Install version 1\.0\.0/i })).not.toBeInTheDocument()
  })

  it('installs (rolls back to) the chosen version', async () => {
    mockApis()
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({
      pluginTypeId: 'acme-foo',
      version: '2.8.0',
      artifactRejectedReason: null,
    })
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await screen.findByTestId('version-row-2.8.0')
    await userEvent.click(screen.getByTestId('version-action-2.8.0'))
    await screen.findByTestId('install-submit')
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    expect(installSpy.mock.calls[0][0]).toBe(repoId)
    expect(installSpy.mock.calls[0][1].version).toBe('2.8.0')

  })

  it('marks the installed version from the record when no instance remains', async () => {
    mockApis(detailFixture({ installedInstances: [], isInstalled: true, installedVersion: '2.9.0' }))
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const installedRow = await screen.findByTestId('version-row-2.9.0')
    expect(within(installedRow).getByTestId('version-action-2.9.0')).toHaveTextContent('Installed')
    expect(within(screen.getByTestId('version-row-2.10.0')).getByTestId('version-action-2.10.0'))
      .toHaveTextContent('Update')
  })

  it('rolls back a plugin installed with zero instances without minting one', async () => {
    const configManifest = JSON.stringify({
      pluginTypeId: 'acme-foo',
      version: '2.0.0',
      displayName: 'Acme Foo',
      dllAssetName: 'Reeve.Plugins.AcmeFoo.dll',
      configSchema: [{ name: 'DeviceIp', label: 'Device IP', type: 'text', required: true }],
    })
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture({ installedInstances: [], isInstalled: true, installedVersion: '2.9.0' }),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue(
      releases.map((r) => ({ ...r, manifestJson: configManifest })),
    )
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({
      pluginTypeId: 'acme-foo',
      version: '2.8.0',
    })
    const createSpy = vi.spyOn(apiClient.plugins, 'createInstance')

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await screen.findByTestId('version-row-2.8.0')
    expect(screen.getByTestId('version-action-2.8.0')).toHaveTextContent('Roll back')
    await userEvent.click(screen.getByTestId('version-action-2.8.0'))
    await screen.findByTestId('install-submit')
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    expect(createSpy).not.toHaveBeenCalled()
  })
})
