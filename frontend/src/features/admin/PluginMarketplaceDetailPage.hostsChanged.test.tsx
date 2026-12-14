import { screen, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { beforeAll, describe, expect, it } from 'vitest'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import type {
  AutoUpdateSubscription,
  PluginMarketplaceDetail,
  PluginTypeResponse,
} from '../../contracts/generated/plugins'

const repoId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const instanceId = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'
const TOKEN = 'config:OnvifHost:host'

const manifestJson = JSON.stringify({
  pluginTypeId: 'acme.cam',
  version: '2.0.0',
  displayName: 'Acme Camera',
  dllAssetName: 'Acme.Cam.dll',
  hosts: ['api.example.com', TOKEN],
})

const detail: PluginMarketplaceDetail = {
  repositoryId: repoId,
  slug: 'acme/cam',
  displayName: 'Acme Camera',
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
  installedInstances: [{ pluginInstanceId: instanceId, displayName: 'Porch camera', isEnabled: true, currentVersion: '1.0.0' }],
  autoUpdateMode: 'FollowLatestMinor',
  isInstalled: true,
  installedVersion: '1.0.0',
}

const heldForHosts: AutoUpdateSubscription = {
  pluginTypeId: 'acme.cam',
  mode: 'FollowLatestMinor',
  baselineVersion: '1.0.0',
  lastCheckedUtc: null,
  lastAppliedVersion: null,
  pendingApprovalVersion: '2.0.0',
  pendingApprovalAnomalies: [
    { code: 'hosts_changed', severity: 'warning', previous: 'api.example.com', candidate: `API.example.com,${TOKEN}` },
  ],
  pendingApprovalDetectedUtc: '2026-07-08T10:00:00Z',
  pendingApprovalIsRefusalHold: false,
  pendingApprovalHoldCuredByUpgrade: false,
}

const installedType: PluginTypeResponse = {
  pluginTypeId: 'acme.cam',
  displayName: 'Acme Camera',
  description: '',
  category: 'Input',
  instanceCount: 1,
  isLoaded: true,
  loadError: null,
  configurationSchema: [
    { name: 'OnvifHost', label: 'ONVIF address', type: 'Text', required: false, sensitive: false, defaultValue: null, description: null },
  ],
  supportsConfigFlow: false,
  verified: false,
  requestedPermissions: [],
  requestedDeviceTypes: [],
  requestedHosts: ['api.example.com'],
  requiresConsent: false,
}

beforeAll(async () => {
  server.use(
    http.get(`/api/plugins/marketplace/${repoId}`, () => HttpResponse.json(detail)),
    http.get('/api/plugins/types/acme.cam/auto-update', () => HttpResponse.json(heldForHosts)),
    http.get('/api/plugins/types', () => HttpResponse.json([installedType])),
  )
  await warmUpRoute(
    { path: `/app/admin/plugin-marketplace/${repoId}` },
    (wait) => screen.findByTestId('pending-approval-alert', {}, wait),
  )
}, 300_000)

describe('PluginMarketplaceDetailPage — an update held for new hosts', () => {
  it('lists only the added hosts, named by the installed type’s field label', async () => {
    server.use(
      http.get(`/api/plugins/marketplace/${repoId}`, () => HttpResponse.json(detail)),
      http.get('/api/plugins/types/acme.cam/auto-update', () => HttpResponse.json(heldForHosts)),
      http.get('/api/plugins/types', () => HttpResponse.json([installedType])),
    )

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const alert = await screen.findByTestId('pending-approval-alert')
    const added = within(alert).getByRole('list', { name: 'Hosts this update adds' })
    expect(await within(added).findByText('Will also be allowed: Addresses entered in field “ONVIF address” (host)')).toBeInTheDocument()
    expect(within(added).getAllByRole('listitem')).toHaveLength(1)
    expect(alert).not.toHaveTextContent('config:')
  }, 30_000)

  it('falls back to the field key while the installed type is unknown', async () => {
    server.use(
      http.get(`/api/plugins/marketplace/${repoId}`, () => HttpResponse.json(detail)),
      http.get('/api/plugins/types/acme.cam/auto-update', () => HttpResponse.json(heldForHosts)),
      http.get('/api/plugins/types', () => HttpResponse.json([])),
    )

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const alert = await screen.findByTestId('pending-approval-alert')
    expect(await within(alert).findByText('Will also be allowed: Addresses entered in field “OnvifHost” (host)')).toBeInTheDocument()
  }, 30_000)
})
