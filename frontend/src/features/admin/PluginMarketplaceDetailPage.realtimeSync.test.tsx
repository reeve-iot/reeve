import { cleanup, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { renderApp, warmUpRoute } from '../../test/render'
import type { PluginMarketplaceDetail } from '../../contracts/generated/plugins'

const mount = vi.hoisted(() => ({ active: 0 }))

vi.mock('../workloads/useWorkloadRealtimeSync', async () => {
  const React = await import('react')
  return {
    useWorkloadRealtimeSync: () => {
      React.useEffect(() => {
        mount.active++
        return () => {
          mount.active--
        }
      }, [])
    },
  }
})

const repoId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'

const plainManifestJson = JSON.stringify({
  pluginTypeId: 'acme-foo',
  version: '2.0.0',
  displayName: 'Acme Foo',
  capabilities: ['lights'],
})

function detailWithInstances(n: number): PluginMarketplaceDetail {
  return {
    repositoryId: repoId,
    slug: 'acme/foo',
    displayName: 'Acme Foo',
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
    manifestJson: plainManifestJson,
    releases: [{ version: '2.0.0', releasedAtUtc: '2026-05-20T10:00:00Z', changelog: null, installCount: 1 }],
    installedInstances: Array.from({ length: n }, (_, i) => ({
      pluginInstanceId: `1111111${i}-1111-4111-8111-11111111111${i}`,
      displayName: `Instance ${i}`,
      isEnabled: true,
      currentVersion: '2.0.0',
    })),
    autoUpdateMode: 'None',
    isInstalled: n > 0,
    installedVersion: n > 0 ? '2.0.0' : null,
  }
}

function stubBackend() {
  vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailWithInstances(3))
  vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
  vi.spyOn(apiClient.workloads.updates, 'list').mockResolvedValue({
    pluginInstanceId: '1111111-1111-4111-8111-111111111110',
    activeIntentId: null,
    intents: [],
  })
}

beforeAll(async () => {
  stubBackend()
  await warmUpRoute({ path: `/app/admin/plugin-marketplace/${repoId}` }, (wait) => screen.findByText('Instance 0', {}, wait))
  vi.restoreAllMocks()
}, 300_000)

beforeEach(() => {
  mount.active = 0
})

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  mount.active = 0
})

describe('PluginMarketplaceDetailPage — single realtime-sync mount', () => {
  it('mounts useWorkloadRealtimeSync at most once regardless of installed-instance count', async () => {
    stubBackend()

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    expect(await screen.findByText('Instance 0')).toBeInTheDocument()
    expect(screen.getByText('Instance 2')).toBeInTheDocument()

    await waitFor(() => expect(mount.active).toBeLessThanOrEqual(1))
  })
})
