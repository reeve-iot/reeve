import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { renderApp, warmUpRoute } from '../../test/render'
import type { PluginMarketplaceDetail, PluginRepository, PluginRepositoryRelease } from '../../contracts/generated/plugins'

const repoId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'

const repoFixture: PluginRepository = {
  id: repoId,
  slug: 'acme/reeve-foo',
  displayName: 'Acme Foo',
  description: null,
  isEnabled: true,
  provider: 'GitHub',
  lastSyncedAtUtc: '2026-05-20T10:00:00Z',
  lastSyncError: null,
  createdByUserId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
  createdAtUtc: '2026-05-19T00:00:00Z',
}

const releaseFixture: PluginRepositoryRelease = {
  id: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
  repositoryId: repoId,
  version: '1.2.3',
  releasedAtUtc: '2026-05-19T12:00:00Z',
  manifestJson: JSON.stringify({
    pluginTypeId: 'acme-foo',
    version: '1.2.3',
    displayName: 'Acme Foo',
    dllAssetName: 'Reeve.Plugins.AcmeFoo.dll',
    sha256: 'a'.repeat(64),
    capabilities: ['lights', 'sensors'],
    minSdkVersion: '1.0.0',
  }),
  assetDownloadUrl: 'https://github.com/acme/reeve-foo/releases/download/v1.2.3/Reeve.Plugins.AcmeFoo.dll',
  sha256: 'a'.repeat(64),
  isYanked: false,
  createdAtUtc: '2026-05-19T13:00:00Z',
}

function marketplaceDetail(overrides: Partial<PluginMarketplaceDetail>): PluginMarketplaceDetail {
  return {
    repositoryId: repoId,
    slug: repoFixture.slug,
    displayName: 'Acme Foo',
    author: null,
    description: null,
    readmeUrl: null,
    latestVersion: '1.2.3',
    signatureStatus: 'Unsigned',
    capabilities: [],
    screenshotUrls: [],
    iconUrl: null,
    installCount: 0,
    lastUpdatedUtc: '2026-05-19T12:00:00Z',
    manifestJson: releaseFixture.manifestJson,
    releases: [],
    installedInstances: [],
    autoUpdateMode: 'None',
    isInstalled: false,
    ...overrides,
  }
}

const livingRoom = {
  pluginInstanceId: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
  displayName: 'Living room',
  isEnabled: true,
  currentVersion: '1.0.0',
}

beforeEach(() => {
  vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(marketplaceDetail({}))
})

afterEach(() => {
  vi.restoreAllMocks()
})

beforeAll(async () => {
  vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(marketplaceDetail({}))
  vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
  vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([releaseFixture])
  vi.spyOn(apiClient.pluginPools, 'list').mockResolvedValue([])
  await warmUpRoute(
    { path: `/app/admin/plugin-repositories/${repoId}` },
    (wait) => screen.findByTestId('release-action-1.2.3', {}, wait),
  )
  vi.restoreAllMocks()
}, 300_000)

describe('PluginRepositoryDetailPage without a plugin pool', () => {
  it('withNoPoolInstallIsUnavailable', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([releaseFixture])
    vi.spyOn(apiClient.pluginPools, 'list').mockResolvedValue([])

    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })

    expect(await screen.findByTestId('no-plugin-pool-notice')).toHaveTextContent('no plugin pool exists')
    const action = await screen.findByTestId('release-action-1.2.3')
    await waitFor(() => expect(action).toBeDisabled())
    expect(action).toHaveAttribute('title', expect.stringContaining('no plugin pool exists'))
  })
})

describe('PluginRepositoryDetailPage with a failed pool list', () => {
  it('aFailedPoolListDisablesInstallWithAPlainReason', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([releaseFixture])
    vi.spyOn(apiClient.pluginPools, 'list').mockRejectedValue(new ApiError('Pool hosts unreadable', 503))

    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })

    expect(await screen.findByTestId('no-plugin-pool-notice')).toHaveTextContent('plugin pools could not be read')
    const action = await screen.findByTestId('release-action-1.2.3')
    expect(action).toBeDisabled()
    expect(action).toHaveAttribute('title', expect.stringContaining('plugin pools could not be read'))
  })
})

describe('PluginRepositoryDetailPage with an unreadable install state', () => {
  it('aFailedMarketplaceDetailDisablesInstallAndSaysWhy', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([releaseFixture])
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockRejectedValue(new ApiError('Detail unavailable', 500))

    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })

    expect(await screen.findByRole('alert')).toHaveTextContent('The install state of this plugin could not be read.')
    const action = await screen.findByTestId('release-action-1.2.3')
    expect(action).toBeDisabled()
    expect(action).toHaveAttribute('title', 'The install state of this plugin could not be read.')
  })
})

describe('PluginRepositoryDetailPage with a failed refetch of a loaded detail', () => {
  it('aFailedBackgroundRefetchKeepsInstallEnabledWithoutTheUnreadableWarning', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([releaseFixture])
    const detailSpy = vi
      .spyOn(apiClient.pluginMarketplace, 'detail')
      .mockResolvedValueOnce(marketplaceDetail({}))
      .mockRejectedValue(new ApiError('Detail unavailable', 500))

    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })
    const action = await screen.findByTestId('release-action-1.2.3')
    await waitFor(() => expect(action).toBeEnabled())

    await queryClient.invalidateQueries({ queryKey: queryKeys.pluginMarketplaceDetail(repoId) })
    await waitFor(() => expect(detailSpy.mock.calls.length).toBeGreaterThan(1))
    await waitFor(() => expect(queryClient.getQueryState(queryKeys.pluginMarketplaceDetail(repoId))?.status).toBe('error'))

    expect(screen.queryByText('The install state of this plugin could not be read.')).not.toBeInTheDocument()
    expect(screen.getByTestId('release-action-1.2.3')).toBeEnabled()
  })
})

describe('PluginRepositoryDetailPage', () => {
  it('renders the cached releases for a repository', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([releaseFixture])

    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })

    expect(await screen.findByText('Acme Foo')).toBeInTheDocument()
    expect(await screen.findByText('1.2.3')).toBeInTheDocument()
    expect(screen.getByText('acme-foo')).toBeInTheDocument()
  })

  it('shows the executable and its platforms, and why a version does not install here', async () => {
    const executable = (version: string, platforms: string[]): PluginRepositoryRelease => ({
      ...releaseFixture,
      id: `id-${version}`,
      version,
      manifestJson: JSON.stringify({
        pluginTypeId: 'acme-foo',
        version,
        displayName: 'Acme Foo',
        executable: 'acme-foo',
        builds: platforms.map((runtimeIdentifier) => ({ runtimeIdentifier, sha256: 'a'.repeat(64), minSdkVersion: '1.0.0' })),
      }),
    })
    const refusal = 'The plugin is built for linux-arm64; this host runs on linux-x64.'
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([
      { ...executable('2.0.0', ['linux-arm64']), platformRefusal: refusal },
      executable('1.9.0', ['linux-x64', 'linux-arm64']),
    ])

    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })

    const refused = await screen.findByTestId('release-action-2.0.0')
    const fitting = screen.getByTestId('release-action-1.9.0')
    await waitFor(() => expect(fitting).toBeEnabled())
    expect(refused).toBeDisabled()
    expect(refused).toHaveAttribute('title', refusal)
    expect(refused.closest('tr')).toHaveTextContent(refusal)
    expect(fitting.closest('tr')).toHaveTextContent('acme-fooPlatforms: linux-x64, linux-arm64')
  })

  it('shows the Python a version needs and does not install one that no pool fits', async () => {
    const refusal = 'No pool has a Python this version runs on. Choose Python 3.15 in the settings of a pool.'
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([
      { ...releaseFixture, id: 'id-2.0.0', version: '2.0.0', python: { needed: 'Python 3.15', unfitPools: [{ poolId: 'default', reason: refusal }], refusal } },
      { ...releaseFixture, python: { needed: 'Python 3.14, 3.15', unfitPools: [], refusal: null } },
    ])

    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })

    const refused = await screen.findByTestId('release-action-2.0.0')
    const fitting = screen.getByTestId('release-action-1.2.3')
    await waitFor(() => expect(fitting).toBeEnabled())
    expect(refused).toBeDisabled()
    expect(refused).toHaveAttribute('title', refusal)
    expect(refused.closest('tr')).toHaveTextContent(refusal)
    expect(fitting.closest('tr')).toHaveTextContent('Runs on Python 3.14, 3.15')
  })

  it('opens the install dialog and submits the right payload', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([releaseFixture])
    const installSpy = vi
      .spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({
        pluginTypeId: 'acme-foo',
        version: '1.2.3',
      })

    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })

    const installButton = await screen.findByRole('button', { name: /^install$/i })
    await userEvent.click(installButton)

    expect(await screen.findByText('lights')).toBeInTheDocument()
    expect(screen.getByText('sensors')).toBeInTheDocument()

    const submit = screen.getAllByRole('button', { name: /^install$/i }).slice(-1)[0]
    await userEvent.click(submit)

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    expect(installSpy).toHaveBeenCalledWith(repoId, {
      version: '1.2.3',
      displayName: 'Acme Foo',
      isEnabled: false,
      grantedPermissions: [],
      grantedDeviceTypes: [],
      grantedHosts: [],
      poolId: 'default',
    })
  })

  it('opens anomaly modal on 409 requires_confirmation and re-calls install with acknowledgedAnomalies on confirm', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([releaseFixture])

    const anomalies = [
      { code: 'dll_name_changed', severity: 'warning', previous: 'Old.dll', candidate: 'New.dll' },
    ]
    const installSpy = vi
      .spyOn(apiClient.pluginRepositories, 'install')
      .mockRejectedValueOnce(
        new ApiError('Confirmation required', 409, undefined, {
          reason: 'requires_confirmation',
          anomalies,
        }),
      )
      .mockResolvedValueOnce({
        pluginTypeId: 'acme-foo',
        version: '1.2.3',
      })

    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })

    const installButton = await screen.findByRole('button', { name: /^install$/i })
    await userEvent.click(installButton)

    const submit = screen.getAllByRole('button', { name: /^install$/i }).slice(-1)[0]
    await userEvent.click(submit)

    expect(await screen.findByRole('dialog', { name: /Confirm plugin changes/i })).toBeInTheDocument()
    expect(screen.getByTestId('anomaly-dll_name_changed')).toBeInTheDocument()

    const ackCheckbox = screen.getByRole('checkbox', { name: /acknowledge-anomalies/i })
    await userEvent.click(ackCheckbox)
    const confirmBtn = screen.getByTestId('anomaly-confirm')
    await userEvent.click(confirmBtn)

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(2))
    expect(installSpy).toHaveBeenLastCalledWith(repoId, {
      version: '1.2.3',
      displayName: 'Acme Foo',
      isEnabled: false,
      grantedPermissions: [],
      grantedDeviceTypes: [],
      grantedHosts: [],
      poolId: 'default',
      acknowledgedAnomalies: ['dll_name_changed'],
    })
  })

  it('renders manifest configSchema fields in the install dialog and posts entered config', async () => {
    const configRelease: PluginRepositoryRelease = {
      ...releaseFixture,
      manifestJson: JSON.stringify({
        pluginTypeId: 'acme-foo',
        version: '1.2.3',
        displayName: 'Acme Foo',
        dllAssetName: 'Reeve.Plugins.AcmeFoo.dll',
        sha256: 'a'.repeat(64),
        configSchema: [
          { name: 'webhookUrl', label: 'Webhook URL', type: 'text', required: true, sensitive: false },
          { name: 'channel', label: 'Channel', type: 'text', required: false, sensitive: false, defaultValue: '#general' },
        ],
      }),
    }
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([configRelease])
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({
      pluginTypeId: 'acme-foo',
      version: '1.2.3',
    })
    const createSpy = vi.spyOn(apiClient.plugins, 'createInstance')
      .mockResolvedValue({ id: '44444444-4444-4444-8444-444444444444' } as never)

    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })

    await userEvent.click(await screen.findByRole('button', { name: /^install$/i }))

    const webhookField = await screen.findByLabelText(/Webhook URL/i)
    expect(webhookField).toBeInTheDocument()
    const channelField = screen.getByLabelText(/Channel/i) as HTMLInputElement
    expect(channelField.value).toBe('#general')

    await userEvent.type(webhookField, 'https://hooks.example.com/abc')

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(installSpy).toHaveBeenCalled())
    const req = installSpy.mock.calls[0][1]
    expect(req.config).toEqual({
      webhookUrl: 'https://hooks.example.com/abc',
      channel: '#general',
    })
    await waitFor(() => expect(createSpy).toHaveBeenCalledTimes(1))
    expect(createSpy).toHaveBeenCalledWith({
      pluginTypeId: 'acme-foo',
      displayName: 'Acme Foo',
      isEnabled: false,
      config: { webhookUrl: 'https://hooks.example.com/abc', channel: '#general' },
    })
  })

  it('omits config from the install request when the manifest declares no configSchema', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([releaseFixture])
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({
      pluginTypeId: 'acme-foo',
      version: '1.2.3',
    })

    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })

    await userEvent.click(await screen.findByRole('button', { name: /^install$/i }))
    expect(screen.queryByTestId('install-config-section')).not.toBeInTheDocument()

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(installSpy).toHaveBeenCalled())
    expect(installSpy.mock.calls[0][1].config).toBeUndefined()
  })

  it('renders pre-checked permission + device-type rows and sends the granted subset on install', async () => {
    const permissionedRelease: PluginRepositoryRelease = {
      ...releaseFixture,
      manifestJson: JSON.stringify({
        pluginTypeId: 'acme-foo',
        version: '1.2.3',
        displayName: 'Acme Foo',
        dllAssetName: 'Reeve.Plugins.AcmeFoo.dll',
        sha256: 'a'.repeat(64),
        permissions: [{ code: 'devices.control', required: true }, 'http.outbound'],
        deviceTypes: ['Climate', 'Lock'],
      }),
    }
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([permissionedRelease])
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({
      pluginTypeId: 'acme-foo',
      version: '1.2.3',
    })

    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })

    await userEvent.click(await screen.findByRole('button', { name: /^install$/i }))

    const ctrlRow = await screen.findByTestId('perm-row-devices.control')
    expect((ctrlRow.querySelector('input[type="checkbox"]') as HTMLInputElement).checked).toBe(true)
    expect((screen.getByTestId('devtype-row-Climate').querySelector('input') as HTMLInputElement).checked).toBe(true)

    await userEvent.click(screen.getByTestId('perm-row-http.outbound').querySelector('input')!)
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(installSpy).toHaveBeenCalled())
    const req = installSpy.mock.calls[0][1]
    expect(req.grantedPermissions).toEqual(['devices.control'])
    expect(req.grantedDeviceTypes).toEqual(['Climate', 'Lock'])
  })
})

describe('PluginRepositoryDetailPage on an installed plugin type', () => {
  const installResponse = {
    pluginTypeId: 'acme-foo',
    version: '1.2.3',
  }

  it('updates the installed instance instead of offering a first install', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([releaseFixture])
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      marketplaceDetail({ isInstalled: true, installedVersion: '1.0.0', installedInstances: [livingRoom] }),
    )
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse)
    const createSpy = vi.spyOn(apiClient.plugins, 'createInstance')

    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })

    expect(await screen.findByTestId('release-action-1.2.3')).toHaveTextContent('Update')
    await userEvent.click(screen.getByTestId('release-action-1.2.3'))
    await screen.findByTestId('install-submit')
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    expect(installSpy.mock.calls[0][1].instanceId).toBe(livingRoom.pluginInstanceId)
    expect(createSpy).not.toHaveBeenCalled()
  })

  const typeEntry = (poolId: string | null, runsInPool = true) => ({
    pluginTypeId: 'acme-foo',
    displayName: 'Acme Foo',
    description: '',
    category: 'x',
    instanceCount: 0,
    isLoaded: true,
    loadError: null,
    configurationSchema: [],
    poolId,
    runsInPool,
  })

  async function installOverATypeWithoutAnInstance() {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([releaseFixture])
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      marketplaceDetail({ isInstalled: true, installedVersion: '1.0.0', installedInstances: [] }),
    )
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse)
    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })
    await userEvent.click(await screen.findByTestId('release-action-1.2.3'))
    return installSpy
  }

  it('anInstalledTypeMissingFromTheTypeListShowsNoPickerAndSendsNoPool', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([])
    const installSpy = await installOverATypeWithoutAnInstance()

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    expect(screen.queryByTestId('pool-picker')).not.toBeInTheDocument()
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    expect(installSpy.mock.calls[0][1]).not.toHaveProperty('poolId')
  })

  it('anInstalledTypeWithoutAnInstanceOrVersionOffersNoInstanceFieldsAndCreatesNone', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([])
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([releaseFixture])
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      marketplaceDetail({ isInstalled: true, installedInstances: [] }),
    )
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse)
    const createSpy = vi.spyOn(apiClient.plugins, 'createInstance')
    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })
    await userEvent.click(await screen.findByTestId('release-action-1.2.3'))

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

  it('anInstalledTypeWithoutAnAssignmentOffersThePicker', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([typeEntry(null)])
    const installSpy = await installOverATypeWithoutAnInstance()

    await screen.findByTestId('pool-picker')
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    expect(installSpy.mock.calls[0][1]).toMatchObject({ poolId: 'default' })
  })

  it('switches the source of a type installed from another repository onto its instance', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([releaseFixture])
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      marketplaceDetail({
        installedFrom: {
          repositoryId: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee',
          slug: 'acme/original',
          installedVersion: '1.0.0',
          instances: [livingRoom],
        },
      }),
    )
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse)
    const createSpy = vi.spyOn(apiClient.plugins, 'createInstance')

    await renderApp({ path: `/app/admin/plugin-repositories/${repoId}` })

    await userEvent.click(await screen.findByRole('button', { name: /^switch source$/i }))
    expect(await screen.findByTestId('source-switch-notice')).toHaveTextContent('acme/original')
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    const request = installSpy.mock.calls[0][1]
    expect(request.instanceId).toBe(livingRoom.pluginInstanceId)
    expect(request).not.toHaveProperty('config')
    expect(createSpy).not.toHaveBeenCalled()
  })
})
