import { act, cleanup, render, renderHook, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { renderApp, warmUpRoute } from '../../test/render'
import { useDebouncedSearchInput } from './useDebouncedSearchInput'
import { MarketplaceCard } from './PluginMarketplacePage'
import { useAuthStore } from '../auth/authStore'
import { buildUser } from '../../test/fixtures'
import type { PluginMarketplaceItem, PluginMarketplaceSearchResponse } from '../../contracts/generated/plugins'

const itemFixture: PluginMarketplaceItem = {
  repositoryId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
  slug: 'acme/reeve-foo',
  displayName: 'Acme Foo',
  latestVersion: '1.2.3',
  signatureStatus: 'Signed',
  capabilities: ['light'],
  author: 'Acme Inc.',
  shortDescription: 'A demo plugin',
  screenshotUrls: [],
  iconUrl: null,
  installCount: 42,
  lastUpdatedUtc: '2026-05-20T10:00:00Z',
  isInstalled: false,
}

const searchResponseFixture: PluginMarketplaceSearchResponse = {
  items: [itemFixture],
  page: 1,
  pageSize: 30,
  totalCount: 1,
  availableAuthors: ['Acme Inc.'],
}

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

beforeAll(async () => {
  vi.spyOn(apiClient.pluginMarketplace, 'search').mockResolvedValue(searchResponseFixture)
  await warmUpRoute(
    { path: '/app/admin/plugin-marketplace' },
    (wait) => screen.findByTestId('marketplace-card-acme/reeve-foo', {}, wait),
  )
  vi.restoreAllMocks()
}, 300_000)

describe('useDebouncedSearchInput', () => {
  it('debounces the value', async () => {
    vi.useFakeTimers()
    const { result, rerender } = renderHook(() => useDebouncedSearchInput('', 300))

    act(() => result.current.setValue('zigbee'))
    expect(result.current.value).toBe('zigbee')
    expect(result.current.debounced).toBe('')

    act(() => { vi.advanceTimersByTime(299) })
    rerender()
    expect(result.current.debounced).toBe('')

    act(() => { vi.advanceTimersByTime(1) })
    rerender()
    expect(result.current.debounced).toBe('zigbee')

    vi.useRealTimers()
  })
})

describe('MarketplaceCard', () => {
  it('renders the plugin display name, author, and signature status (no quality tier)', () => {
    render(<MarketplaceCard item={itemFixture} canManage={true} onOpen={() => {}} onInstall={() => {}} onUpdate={() => {}} />)
    expect(screen.getByText('Acme Foo')).toBeInTheDocument()
    expect(screen.getByText(/by Acme Inc\./)).toBeInTheDocument()
    expect(screen.getByText('Signed')).toBeInTheDocument()
    expect(screen.queryByText('Silver')).not.toBeInTheDocument()
    expect(screen.getByText('42 installs')).toBeInTheDocument()
  })

  it('disables the install button when the operator lacks integrations.manage', () => {
    render(<MarketplaceCard item={itemFixture} canManage={false} onOpen={() => {}} onInstall={() => {}} onUpdate={() => {}} />)
    const installButton = screen.getByRole('button', { name: /install/i })
    expect(installButton).toBeDisabled()
  })

  it('shows "Installed" when the plugin is already installed', () => {
    render(<MarketplaceCard item={{ ...itemFixture, isInstalled: true }} canManage={true} onOpen={() => {}} onInstall={() => {}} onUpdate={() => {}} />)
    const button = screen.getByRole('button', { name: /installed/i })
    expect(button).toBeDisabled()
  })

  it('theInstalledButtonDoesNotCarryThePoolReason', () => {
    render(<MarketplaceCard item={{ ...itemFixture, isInstalled: true }} canManage={true} poolBlockedReason="No pool" onOpen={() => {}} onInstall={() => {}} onUpdate={() => {}} />)
    const button = screen.getByRole('button', { name: /installed/i })
    expect(button).toBeDisabled()
    expect(button).not.toHaveAttribute('title')
  })

  it('theInstallButtonCarriesThePoolReason', () => {
    render(<MarketplaceCard item={itemFixture} canManage={true} poolBlockedReason="No pool" onOpen={() => {}} onInstall={() => {}} onUpdate={() => {}} />)
    const button = screen.getByRole('button', { name: /^install$/i })
    expect(button).toBeDisabled()
    expect(button).toHaveAttribute('title', 'No pool')
  })

  it('invokes onInstall (not onOpen) from the Install button, and onOpen from Details', async () => {
    const onOpen = vi.fn()
    const onInstall = vi.fn()
    render(<MarketplaceCard item={itemFixture} canManage={true} onOpen={onOpen} onInstall={onInstall} onUpdate={() => {}} />)

    await userEvent.click(screen.getByRole('button', { name: /^install$/i }))
    expect(onInstall).toHaveBeenCalledTimes(1)
    expect(onOpen).not.toHaveBeenCalled()

    await userEvent.click(screen.getByRole('button', { name: /^details$/i }))
    expect(onOpen).toHaveBeenCalledTimes(1)
  })

  const installedItem: PluginMarketplaceItem = {
    ...itemFixture,
    isInstalled: true,
    installedVersion: '1.0.0',
    latestVersion: '1.1.0',
  }

  it('shows the installed → latest version transition when an update is available', () => {
    render(<MarketplaceCard item={installedItem} canManage onOpen={() => {}} onInstall={() => {}} onUpdate={() => {}} />)
    expect(screen.getByText('v1.0.0 → v1.1.0')).toBeInTheDocument()
  })

  it('offers an enabled "Update to" button when an update is available', async () => {
    const onUpdate = vi.fn()
    render(<MarketplaceCard item={installedItem} canManage onOpen={() => {}} onInstall={() => {}} onUpdate={onUpdate} />)

    const button = screen.getByRole('button', { name: 'Update to v1.1.0' })
    expect(button).toBeEnabled()
    await userEvent.click(button)

    expect(onUpdate).toHaveBeenCalledTimes(1)
    expect(screen.getByRole('button', { name: /Update to v1\.1\.0|Opening/ })).toBeDisabled()
  })

  it('keeps the disabled "Installed" button when the installed version is current', () => {
    const current = { ...installedItem, installedVersion: '1.1.0' }
    render(<MarketplaceCard item={current} canManage onOpen={() => {}} onInstall={() => {}} onUpdate={() => {}} />)

    expect(screen.getByRole('button', { name: 'Installed' })).toBeDisabled()
    expect(screen.queryByText(/→/)).not.toBeInTheDocument()
  })

  it('does NOT offer an update when the installed version is newer than the index', () => {
    const ahead = { ...installedItem, installedVersion: '2.0.0', latestVersion: '1.9.0' }
    render(<MarketplaceCard item={ahead} canManage onOpen={() => {}} onInstall={() => {}} onUpdate={() => {}} />)

    expect(screen.getByRole('button', { name: 'Installed' })).toBeDisabled()
    expect(screen.queryByRole('button', { name: /Update to/ })).not.toBeInTheDocument()
  })

  it('disables the update button without integrations.manage', () => {
    render(<MarketplaceCard item={installedItem} canManage={false} onOpen={() => {}} onInstall={() => {}} onUpdate={() => {}} />)
    expect(screen.getByRole('button', { name: 'Update to v1.1.0' })).toBeDisabled()
  })
})

describe('MarketplaceCard deployment badge', () => {
  const deploymentItem: PluginMarketplaceItem = {
    ...itemFixture,
    deployment: {
      hasDeployment: true,
      workloadKinds: ['single-node'],
      privileges: ['capability:NET_ADMIN', 'hostNetwork', 'runAsRoot'],
      hasUnsupportedPodPatch: false,
      crossRegistry: null,
    },
  }

  it('renders the deployment badge when the plugin ships workloads', () => {
    render(<MarketplaceCard item={deploymentItem} canManage={true} onOpen={() => {}} onInstall={() => {}} onUpdate={() => {}} />)
    expect(screen.getByTestId('deployment-badge')).toBeInTheDocument()
    expect(screen.getByText('Deployment')).toBeInTheDocument()
  })

  it('renders NO deployment badge when the plugin ships no workloads', () => {
    render(<MarketplaceCard item={itemFixture} canManage={true} onOpen={() => {}} onInstall={() => {}} onUpdate={() => {}} />)
    expect(screen.queryByTestId('deployment-badge')).not.toBeInTheDocument()
  })

  it('shows the workload kinds + privilege profile in the tooltip on hover', async () => {
    render(<MarketplaceCard item={deploymentItem} canManage={true} onOpen={() => {}} onInstall={() => {}} onUpdate={() => {}} />)

    await userEvent.hover(screen.getByTestId('deployment-badge'))

    const body = await screen.findByTestId('deployment-summary-body')
    expect(body).toHaveTextContent('Kinds: single-node')
    expect(body).toHaveTextContent('NET_ADMIN capability')
    expect(body).toHaveTextContent('host network')
    expect(screen.queryByTestId('deployment-flag-uses-raw-pod-spec-overrides')).not.toBeInTheDocument()
  })

  it('surfaces the pod-patch + cross-registry yellow flags in the tooltip when set', async () => {
    const flagged: PluginMarketplaceItem = {
      ...deploymentItem,
      deployment: {
        ...deploymentItem.deployment!,
        hasUnsupportedPodPatch: true,
        crossRegistry: true,
      },
    }
    render(<MarketplaceCard item={flagged} canManage={true} onOpen={() => {}} onInstall={() => {}} onUpdate={() => {}} />)

    await userEvent.hover(screen.getByTestId('deployment-badge'))

    expect(await screen.findByTestId('deployment-flag-uses-raw-pod-spec-overrides')).toBeInTheDocument()
    expect(screen.getByTestId('deployment-flag-image-is-outside-the-plugin-registry')).toBeInTheDocument()
  })
})

describe('PluginMarketplacePage', () => {
  it('renders a card per search result', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'search').mockResolvedValue(searchResponseFixture)

    await renderApp({ path: '/app/admin/plugin-marketplace' })

    await waitFor(() =>
      expect(screen.getByTestId('marketplace-card-acme/reeve-foo')).toBeInTheDocument(),
    )
  })

  it('renders empty-state copy when no plugins match', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'search').mockResolvedValue({
      ...searchResponseFixture,
      items: [],
      totalCount: 0,
      availableAuthors: [],
    })

    await renderApp({ path: '/app/admin/plugin-marketplace' })

    expect(await screen.findByText(/no plugins available yet/i)).toBeInTheDocument()
  })
})

describe('PluginMarketplacePage without a plugin pool', () => {
  it('withNoPoolInstallIsUnavailable', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'search').mockResolvedValue(searchResponseFixture)
    vi.spyOn(apiClient.pluginPools, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/admin/plugin-marketplace' })

    const notice = await screen.findByTestId('no-plugin-pool-notice')
    expect(notice).toHaveTextContent('Plugins cannot be installed or updated while no plugin pool exists.')
    expect(within(notice).getByRole('link', { name: /pools tab/i })).toHaveAttribute('href', '/app/admin/plugin-pools')
    const card = await screen.findByTestId('marketplace-card-acme/reeve-foo')
    await waitFor(() => expect(within(card).getByRole('button', { name: /^install$/i })).toBeDisabled())
    expect(within(card).getByRole('button', { name: /^install$/i })).toHaveAttribute('title', expect.stringContaining('no plugin pool exists'))
    expect(within(card).getByRole('button', { name: /details/i })).toBeEnabled()
  })

  it('aFailedPoolListDisablesInstallWithAPlainReason', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'search').mockResolvedValue(searchResponseFixture)
    vi.spyOn(apiClient.pluginPools, 'list').mockRejectedValue(new ApiError('Pool hosts unreadable', 503))

    await renderApp({ path: '/app/admin/plugin-marketplace' })

    expect(await screen.findByTestId('no-plugin-pool-notice')).toHaveTextContent('plugin pools could not be read')
    const card = await screen.findByTestId('marketplace-card-acme/reeve-foo')
    const install = within(card).getByRole('button', { name: /^install$/i })
    expect(install).toBeDisabled()
    expect(install).toHaveAttribute('title', expect.stringContaining('plugin pools could not be read'))
  })

  it('shows no notice and a usable Install while a pool exists', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'search').mockResolvedValue(searchResponseFixture)

    await renderApp({ path: '/app/admin/plugin-marketplace' })

    const card = await screen.findByTestId('marketplace-card-acme/reeve-foo')
    expect(within(card).getByRole('button', { name: /^install$/i })).toBeEnabled()
    expect(screen.queryByTestId('no-plugin-pool-notice')).not.toBeInTheDocument()
  })
})

describe('MarketplaceCard with the plugin-install switch off', () => {
  const signIn = (pluginInstall: boolean) => useAuthStore.setState({
    status: 'authenticated',
    user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], pluginInstall }),
  })

  it('disables Install for an administrator who holds integrations.manage and keeps Details', () => {
    signIn(false)
    render(<MarketplaceCard item={itemFixture} canManage={true} onOpen={() => {}} onInstall={() => {}} onUpdate={() => {}} />)

    expect(screen.getByRole('button', { name: /^install$/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /details/i })).toBeEnabled()
  })

  it('keeps Install enabled while the switch is on', () => {
    signIn(true)
    render(<MarketplaceCard item={itemFixture} canManage={true} onOpen={() => {}} onInstall={() => {}} onUpdate={() => {}} />)

    expect(screen.getByRole('button', { name: /^install$/i })).toBeEnabled()
  })
})
