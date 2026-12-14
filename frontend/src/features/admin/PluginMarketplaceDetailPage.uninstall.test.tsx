import { cleanup, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { renderApp, warmUpRoute } from '../../test/render'
import { buildUser } from '../../test/fixtures'
import type { PluginMarketplaceDetail } from '../../contracts/generated/plugins'

const repoId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'

const manifestJson = JSON.stringify({
  pluginTypeId: 'acme-foo',
  version: '2.0.0',
  displayName: 'Acme Foo',
  dllAssetName: 'Reeve.Plugins.AcmeFoo.dll',
  capabilities: ['lights'],
})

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
    isInstalled: false,
    ...overrides,
  }
}

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

beforeAll(async () => {
  vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
  await warmUpRoute(
    { path: `/app/admin/plugin-marketplace/${repoId}` },
    (wait) => screen.findByRole('button', { name: /^install$/i }, wait),
  )
  vi.restoreAllMocks()
}, 300_000)

describe('PluginMarketplaceDetailPage uninstall action', () => {
  it('offers no uninstall action for a plugin that is not installed', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    expect(await screen.findByRole('button', { name: /^install$/i })).toBeInTheDocument()
    expect(screen.queryByTestId('uninstall-type')).not.toBeInTheDocument()
  })

  it('opens the uninstall confirmation for an installed plugin, naming the type from the manifest', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture({ isInstalled: true, installedVersion: '2.0.0' }),
    )
    const uninstall = vi.spyOn(apiClient.plugins, 'uninstallType').mockResolvedValue(undefined)

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    await userEvent.click(await screen.findByTestId('uninstall-type'))
    await userEvent.click(await screen.findByTestId('uninstall-confirm'))

    expect(uninstall).toHaveBeenCalledWith('acme-foo')
  })

  it('withholds the uninstall action from an operator without integrations.manage', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture({ isInstalled: true, installedVersion: '2.0.0' }),
    )

    await renderApp({
      path: `/app/admin/plugin-marketplace/${repoId}`,
      user: buildUser(['integrations.view']),
    })

    expect(await screen.findByTestId('uninstall-type')).toBeDisabled()
  })

  it('links an installed plugin to the live runs that use it', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture({ isInstalled: true, installedVersion: '2.0.0' }),
    )

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const href = (await screen.findByTestId('plugin-runs-link')).getAttribute('href') ?? ''
    const query = new URLSearchParams(href.split('?')[1])
    expect(href.startsWith('/app/admin/workflows/executions?')).toBe(true)
    expect(query.get('pluginTypeId')).toBe('acme-foo')
    expect(query.getAll('status')).toEqual(['Pending', 'Running', 'Sleeping', 'Waiting', 'Suspended'])
  })

  it('keeps showing the uninstall answer after the page learns the plugin is gone', async () => {
    const detail = vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(
      detailFixture({ isInstalled: true, installedVersion: '2.0.0' }),
    )
    vi.spyOn(apiClient.plugins, 'uninstallType').mockImplementation(async () => {
      detail.mockResolvedValue(detailFixture())
      return { blocks: 'kept', runs: [], reason: null }
    })

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    await userEvent.click(await screen.findByTestId('uninstall-type'))
    await userEvent.click(await screen.findByTestId('uninstall-confirm'))

    expect(await screen.findByTestId('uninstall-answer')).toHaveTextContent(/stay until the restart/i)
    await queryClient.invalidateQueries({ queryKey: queryKeys.pluginMarketplaceDetail(repoId) })

    expect(await screen.findByRole('button', { name: /^install$/i, hidden: true })).toBeInTheDocument()
    expect(screen.getByTestId('uninstall-answer')).toHaveTextContent(/stay until the restart/i)
  })
})
