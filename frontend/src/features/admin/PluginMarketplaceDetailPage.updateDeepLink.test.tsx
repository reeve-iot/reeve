import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { createMemoryRouter, RouterProvider } from 'react-router-dom'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { AppThemeProvider } from '../../lib/theme-provider'
import { useAuthStore } from '../auth/authStore'
import { buildUser } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { PluginMarketplaceDetailPage } from './PluginMarketplaceDetailPage'
import type {
  PluginMarketplaceDetail,
  PluginMarketplaceInstance,
  PluginPermissionsResponse,
} from '../../contracts/generated/plugins'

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
  pluginTypeId: 'zwave',
  version: '2.0.0',
  displayName: 'Z-Wave',
  capabilities: ['zwave'],
})

function detailFixture(overrides: Partial<PluginMarketplaceDetail> = {}): PluginMarketplaceDetail {
  const installedInstances = overrides.installedInstances ?? []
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

function plainDetailFixture(overrides: Partial<PluginMarketplaceDetail> = {}): PluginMarketplaceDetail {
  return detailFixture({ manifestJson: plainManifestJson, ...overrides })
}

const installedInstanceFixture: PluginMarketplaceInstance = {
  pluginInstanceId: instanceId,
  displayName: 'Z-Wave',
  isEnabled: true,
  currentVersion: '1.0.0',
}

function renderDetailPageWithoutRemountGuard(path: string) {
  useAuthStore.setState({ user: buildUser(), status: 'authenticated' })
  const router = createMemoryRouter(
    [{ path: '/app/admin/plugin-marketplace/:id', element: <PluginMarketplaceDetailPage /> }],
    { initialEntries: [path] },
  )
  return {
    router,
    ...render(
      <AppThemeProvider>
        <QueryClientProvider client={queryClient}>
          <RouterProvider router={router} />
        </QueryClientProvider>
      </AppThemeProvider>,
    ),
  }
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
  vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture({ installedInstances: [installedInstanceFixture] }))
  vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
  vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())
  await warmUpRoute(
    { path: `/app/admin/plugin-marketplace/${repoId}?update=1` },
    (wait) => screen.findByRole('dialog', { name: /Update to v2\.0\.0/ }, wait),
  )
  vi.restoreAllMocks()
}, 300_000)

describe('PluginMarketplaceDetailPage — ?update=1 deep link', () => {
  it('opens the update flow for the first installed instance on ?update=1', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture({ installedInstances: [installedInstanceFixture] }),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?update=1` })

    expect(await screen.findByRole('dialog', { name: /Update to v2\.0\.0/ })).toBeInTheDocument()
  })

  it('does not open anything when nothing is installed', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture({ installedInstances: [] }),
    )

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?update=1` })

    await screen.findByText('Z-Wave')
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('OPENS the update flow for a plugin installed with ZERO instances', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture({ installedInstances: [], isInstalled: true, installedVersion: '1.0.0' }),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?update=1` })

    expect(await screen.findByRole('dialog', { name: /Update to v2\.0\.0/ })).toBeInTheDocument()
  })

  it('leaves no update dialog open after a detail → detail navigation (end-to-end)', async () => {
    const repoB = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockImplementation((rid: string) =>
      Promise.resolve(
        detailFixture({
          repositoryId: rid,
          displayName: rid === repoB ? 'Plugin B' : 'Z-Wave',
          installedInstances: [installedInstanceFixture],
        }),
      ),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())

    const { router } = await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?update=1` })

    expect(await screen.findByRole('dialog', { name: /Update to v2\.0\.0/ })).toBeInTheDocument()

    await act(async () => {
      await router.navigate(`/app/admin/plugin-marketplace/${repoB}`)
    })

    expect(await screen.findByText('Plugin B')).toBeInTheDocument()
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('keys the update latch by repositoryId, so it cannot arm a different plugin without the remount guard', async () => {
    const repoB = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
    const instanceIdB = 'dddddddd-dddd-4ddd-8ddd-dddddddddddd'
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockImplementation((rid: string) =>
      Promise.resolve(
        detailFixture({
          repositoryId: rid,
          displayName: rid === repoB ? 'Plugin B' : 'Z-Wave',
          installedInstances: [
            rid === repoB
              ? { ...installedInstanceFixture, pluginInstanceId: instanceIdB, displayName: 'Plugin B instance' }
              : installedInstanceFixture,
          ],
        }),
      ),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())

    const { router } = renderDetailPageWithoutRemountGuard(
      `/app/admin/plugin-marketplace/${repoId}?update=1`,
    )

    expect(await screen.findByRole('dialog', { name: /Update to v2\.0\.0/ })).toBeInTheDocument()

    await act(async () => {
      await router.navigate(`/app/admin/plugin-marketplace/${repoB}`)
    })

    expect(await screen.findByText('Plugin B instance')).toBeInTheDocument()
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('never fires an install straight from the deep link for a non-deployment plugin', async () => {
    const install = vi.spyOn(apiClient.pluginRepositories, 'install')
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      plainDetailFixture({ installedInstances: [installedInstanceFixture] }),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?update=1` })

    const button = await screen.findByTestId('user-update-btn')
    await waitFor(() => expect(button).toHaveFocus())
    expect(install).not.toHaveBeenCalled()
  })

  it('strips ?update=1 for a non-deployment plugin that is ALREADY at the latest version', async () => {
    const install = vi.spyOn(apiClient.pluginRepositories, 'install')
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      plainDetailFixture({
        installedInstances: [{ ...installedInstanceFixture, currentVersion: '2.0.0' }],
      }),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())

    const { router } = await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?update=1` })

    await screen.findByText('Auto-update')
    expect(screen.queryByTestId('user-update-btn')).not.toBeInTheDocument()
    await waitFor(() => expect(router.state.location.search).toBe(''))
    expect(install).not.toHaveBeenCalled()
  })

  it('drops the deep-link emphasis once the operator looks away from the update button', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      plainDetailFixture({ installedInstances: [installedInstanceFixture] }),
    )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions())

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?update=1` })

    const button = await screen.findByTestId('user-update-btn')
    await waitFor(() => expect(button).toHaveFocus())
    expect(button).toHaveClass('MuiButton-contained')

    fireEvent.blur(button)

    await waitFor(() => expect(button).toHaveClass('MuiButton-outlined'))
    expect(button).not.toHaveClass('MuiButton-contained')
  })
})
