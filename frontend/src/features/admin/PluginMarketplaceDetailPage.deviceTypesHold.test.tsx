import { screen, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { beforeAll, describe, expect, it } from 'vitest'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import type {
  AutoUpdateSubscription,
  PluginMarketplaceDetail,
  PluginUpdateAnomaly,
} from '../../contracts/generated/plugins'

const repoId = 'dddddddd-dddd-4ddd-8ddd-dddddddddddd'
const instanceId = 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee'

const detail: PluginMarketplaceDetail = {
  repositoryId: repoId,
  slug: 'acme/lights',
  displayName: 'Acme Lights',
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
  manifestJson: JSON.stringify({
    pluginTypeId: 'acme.lights',
    version: '2.0.0',
    displayName: 'Acme Lights',
    dllAssetName: 'Acme.Lights.dll',
    permissions: ['devices.read'],
  }),
  releases: [{ version: '2.0.0', releasedAtUtc: '2026-05-20T10:00:00Z', changelog: null, installCount: 1 }],
  installedInstances: [{ pluginInstanceId: instanceId, displayName: 'Hall lights', isEnabled: true, currentVersion: '1.0.0' }],
  autoUpdateMode: 'FollowLatestMinor',
  isInstalled: true,
  installedVersion: '1.0.0',
}

const heldWith = (anomalies: PluginUpdateAnomaly[]): AutoUpdateSubscription => ({
  pluginTypeId: 'acme.lights',
  mode: 'FollowLatestMinor',
  baselineVersion: '1.0.0',
  lastCheckedUtc: null,
  lastAppliedVersion: null,
  pendingApprovalVersion: '2.0.0',
  pendingApprovalAnomalies: anomalies,
  pendingApprovalDetectedUtc: '2026-07-08T10:00:00Z',
  pendingApprovalIsRefusalHold: false,
  pendingApprovalHoldCuredByUpgrade: false,
})

async function renderHeld(anomalies: PluginUpdateAnomaly[]) {
  server.use(
    http.get(`/api/plugins/marketplace/${repoId}`, () => HttpResponse.json(detail)),
    http.get('/api/plugins/types/acme.lights/auto-update', () => HttpResponse.json(heldWith(anomalies))),
  )
  await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
  return screen.findByTestId('pending-approval-alert')
}

beforeAll(async () => {
  server.use(
    http.get(`/api/plugins/marketplace/${repoId}`, () => HttpResponse.json(detail)),
    http.get('/api/plugins/types/acme.lights/auto-update', () => HttpResponse.json(heldWith([{ code: 'device_types_need_choice', severity: 'warning', previous: 'none', candidate: 'all' }]))),
  )
  await warmUpRoute(
    { path: `/app/admin/plugin-marketplace/${repoId}` },
    (wait) => screen.findByTestId('pending-approval-alert', {}, wait),
  )
}, 300_000)

describe('PluginMarketplaceDetailPage — an update held for a device-type choice', () => {
  it('sends the owner to a manual update instead of offering an approval that is refused', async () => {
    const alert = await renderHeld([
      { code: 'device_types_need_choice', severity: 'warning', previous: 'none', candidate: 'all' },
      { code: 'hosts_changed', severity: 'warning', previous: 'api.example.com', candidate: 'api.example.com,cloud.example.com' },
    ])

    expect(within(alert).getByText('Device types need your choice')).toBeInTheDocument()
    expect(alert).toHaveTextContent('Update the plugin manually and choose its device types, or grant one of the installed version’s device types')
    expect(screen.getByTestId('pending-approval-approve-btn')).toBeDisabled()
    expect(screen.getByTestId('pending-approval-reject-btn')).toBeEnabled()
  }, 30_000)

  it('says the installed version cannot be read when that is why the choice is needed', async () => {
    const alert = await renderHeld([
      { code: 'device_types_need_choice', severity: 'warning', previous: null, candidate: 'all' },
    ])

    expect(alert).toHaveTextContent('device types cannot be read')
    expect(alert).not.toHaveTextContent('grant one of')
    expect(screen.getByTestId('pending-approval-approve-btn')).toBeDisabled()
  }, 30_000)

  it('keeps the approval for a hold without a device-type choice', async () => {
    const alert = await renderHeld([
      { code: 'hosts_changed', severity: 'warning', previous: 'api.example.com', candidate: 'api.example.com,cloud.example.com' },
    ])

    expect(alert).not.toHaveTextContent('choose its device types')
    expect(screen.getByTestId('pending-approval-approve-btn')).toBeEnabled()
  }, 30_000)
})
