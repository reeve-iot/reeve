import { cleanup, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { apiClient } from '../../lib/api'
import { server } from '../../test/server'
import { useAuthStore } from '../auth/authStore'
import { buildPluginInstance, buildUser } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import type { PluginMarketplaceDetail, PluginRepositoryRelease } from '../../contracts/generated/plugins'
import { driveToDeploy, stubWizardEndpoints } from './__testutils__/wizard'
import { changesFrom } from '../../test/changes'

const repoId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const manifestJson = JSON.stringify({
  pluginTypeId: 'zwave', version: '2.0.0', displayName: 'Z-Wave', capabilities: ['zwave'],
  deployment: { schemaVersion: 1, workloads: [{ id: 'coordinator' }] },
})
function releaseOf(version: string): PluginRepositoryRelease {
  return { id: `id-${version}`, repositoryId: repoId, version, releasedAtUtc: '2026-05-20T10:00:00Z', manifestJson,
    assetDownloadUrl: 'https://example/a', sha256: 'dead', isYanked: false, createdAtUtc: '2026-05-20T10:00:00Z' } as PluginRepositoryRelease
}
function detail(o: Partial<PluginMarketplaceDetail> = {}): PluginMarketplaceDetail {
  return { repositoryId: repoId, slug: 'acme/plugin', displayName: 'Plugin', author: 'Acme', description: 'd', readmeUrl: null,
    latestVersion: '2.0.0', signatureStatus: 'Signed', capabilities: [], screenshotUrls: [], iconUrl: null, installCount: 1,
    lastUpdatedUtc: '2026-05-20T10:00:00Z', manifestJson,
    releases: [{ version: '2.0.0', releasedAtUtc: '2026-05-20T10:00:00Z', changelog: null, installCount: 1 }],
    installedInstances: [], autoUpdateMode: 'None', isInstalled: false, ...o }
}
afterEach(() => { vi.restoreAllMocks(); cleanup() })
beforeEach(() => { useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage', 'workloads.approve'])); stubWizardEndpoints() })
beforeAll(async () => {
  vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detail({ isInstalled: true, installedVersion: '2.0.0' }))
  vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([releaseOf('2.0.0'), releaseOf('1.0.0')])
  vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
  vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([])
  await warmUpRoute(
    { path: `/app/admin/plugin-marketplace/${repoId}` },
    (wait) => screen.findByTestId('version-action-2.0.0', {}, wait),
  )
  vi.restoreAllMocks()
}, 300_000)

describe('PluginVersionsSection — the install target while the dialog is open', () => {
    it('aFreshInstallFromTheVersionsTabStaysAnInstallAndAReopenedRollbackIsAnUpdate', async () => {
    const inst = { pluginInstanceId: '77777777-7777-7777-7777-777777777777', displayName: 'Z-Wave', isEnabled: false, currentVersion: '2.0.0' }
    const installed = detail({ isInstalled: true, installedVersion: '2.0.0', installedInstances: [inst] })
    const detailSpy = vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValueOnce(detail()).mockResolvedValue(installed)
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([releaseOf('2.0.0'), releaseOf('1.0.0')])
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([])
    server.use(http.get('*/api/plugins/types/:pluginTypeId/permissions', () => HttpResponse.json({
      repositoryId: repoId, pluginTypeId: 'zwave', permissions: [], deviceTypesRequested: [], deviceTypesGranted: [],
      allDeviceTypesGranted: false, missingRequiredCodes: [], hostsRequested: [], hostsGranted: [], allHostsGranted: false,
    })))
    const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({ pluginTypeId: 'zwave', version: '2.0.0', artifactRejectedReason: null })
    const createSpy = vi.spyOn(apiClient.plugins, 'createInstance').mockResolvedValue(buildPluginInstance())
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    const a = await screen.findByTestId('version-action-2.0.0')
    await waitFor(() => expect(a).toBeEnabled())
    await userEvent.click(a)
    await screen.findByLabelText(/instance display name/i)
    await driveToDeploy()
    const steps = document.querySelectorAll('.MuiStepLabel-root').length
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))
    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    await changesFrom()('PluginType')
    await waitFor(() => expect(detailSpy.mock.calls.length).toBeGreaterThan(1))
    await waitFor(() => expect(createSpy).toHaveBeenCalledTimes(1))
    await waitFor(() => expect(screen.getByTestId('version-action-2.0.0')).toHaveTextContent('Installed'))
    expect(screen.queryByText(/Updating instance/i)).not.toBeInTheDocument()
    expect(document.querySelectorAll('.MuiStepLabel-root')).toHaveLength(steps)
    expect(steps).toBeGreaterThan(2)
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: /^close$/i }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    const b = await screen.findByTestId('version-action-1.0.0')
    await waitFor(() => expect(b).toBeEnabled())
    await userEvent.click(b)
    await screen.findByText(/Updating instance/i)
    expect(screen.queryByLabelText(/instance display name/i)).not.toBeInTheDocument()
  })
})
