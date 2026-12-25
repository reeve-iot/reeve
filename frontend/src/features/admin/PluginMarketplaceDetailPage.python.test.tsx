import { screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { beforeAll, describe, expect, it } from 'vitest'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import type {
  AutoUpdateSubscription,
  PluginMarketplaceDetail,
  PluginReleasePython,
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
    executable: 'python-plugin',
    python: { versions: ['3.15'] },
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

const refusal = "The plugin 'acme.lights' 2.0.0 runs on Python 3.15. The pool 'main' has Python 3.14. Choose Python 3.15 in the settings of the pool, or run the plugin in a pool that has it."
const unfit: PluginUpdateAnomaly = { code: 'pool_python_unfit', severity: 'critical', previous: null, candidate: refusal }
const needs315 = (reason: string | null): PluginReleasePython => ({
  needed: 'Python 3.15',
  unfitPools: reason === null ? [] : [{ poolId: 'main', reason }],
  refusal: reason,
})

function serveRelease(python: PluginReleasePython) {
  server.use(http.get(`/api/plugins/repositories/${repoId}/releases`, () => HttpResponse.json([{
    id: 'ffffffff-ffff-4fff-8fff-ffffffffffff',
    repositoryId: repoId,
    version: '2.0.0',
    releasedAtUtc: '2026-05-20T10:00:00Z',
    manifestJson: detail.manifestJson,
    assetDownloadUrl: 'registry.example/acme:2.0.0',
    sha256: 'a'.repeat(64),
    isYanked: false,
    createdAtUtc: '2026-05-20T10:00:00Z',
    python,
  }])))
}

async function renderHeld(anomalies: PluginUpdateAnomaly[]) {
  serveRelease(needs315(refusal))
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
    http.get('/api/plugins/types/acme.lights/auto-update', () => HttpResponse.json(heldWith([unfit]))),
  )
  await warmUpRoute(
    { path: `/app/admin/plugin-marketplace/${repoId}` },
    (wait) => screen.findByTestId('pending-approval-alert', {}, wait),
  )
}, 300_000)

describe('PluginMarketplaceDetailPage — a version that needs another Python', () => {
  it('says what to change instead of offering an approval that is refused', async () => {
    const alert = await renderHeld([unfit])

    expect(within(alert).getByText('No fitting Python in the pool')).toBeInTheDocument()
    expect(alert).toHaveTextContent('the next check installs the update by itself')
    expect(alert).toHaveTextContent(refusal)
    expect(alert).not.toHaveTextContent('→')
    expect(within(alert).getByRole('link', { name: 'Open the Pools tab' })).toHaveAttribute('href', '/app/admin/plugin-pools')
    expect(screen.getByTestId('pending-approval-approve-btn')).toBeDisabled()
    expect(screen.getByTestId('pending-approval-reject-btn')).toBeEnabled()
    await waitFor(() => expect(screen.getByTestId('user-update-btn')).toHaveAttribute('title', refusal))
    expect(screen.getByTestId('user-update-btn')).toBeDisabled()
    expect(screen.queryByTestId('python-refusal')).not.toBeInTheDocument()
  }, 30_000)

  it('gives the reason of the pool without advice that would not help', async () => {
    const reason = 'The pool is still installing Python 3.15. The plugin can start when that is done.'

    const alert = await renderHeld([{ ...unfit, candidate: reason }])

    expect(alert).toHaveTextContent(reason)
    expect(alert).not.toHaveTextContent('settings of the pool')
  }, 30_000)

  it('does not promise an update by itself when something else needs an approval too', async () => {
    const alert = await renderHeld([
      unfit,
      { code: 'hosts_changed', severity: 'warning', previous: 'api.example.com', candidate: 'api.example.com,cloud.example.com' },
    ])

    expect(alert).not.toHaveTextContent('by itself')
    expect(alert).toHaveTextContent('you can approve the rest here')
    expect(screen.getByTestId('pending-approval-approve-btn')).toBeDisabled()
  }, 30_000)

  it('does not offer an update the pool refuses and says why', async () => {
    serveRelease(needs315(refusal))
    server.use(
      http.get(`/api/plugins/marketplace/${repoId}`, () => HttpResponse.json(detail)),
      http.get('/api/plugins/types/acme.lights/auto-update', () => HttpResponse.json({ ...heldWith([]), pendingApprovalVersion: null })),
    )
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    expect(await screen.findByTestId('python-refusal')).toHaveTextContent(refusal)
    expect(screen.getByTestId('user-update-btn')).toBeDisabled()
  }, 30_000)

  it.each([
    ['refuses', 'No pool has a Python this version runs on. Choose Python 3.15 in the settings of a pool.'],
    ['offers', null],
  ])('%s the install of a plugin that is not installed by whether a pool fits', async (_, reason) => {
    serveRelease(needs315(reason))
    server.use(http.get(`/api/plugins/marketplace/${repoId}`, () =>
      HttpResponse.json({ ...detail, isInstalled: false, installedVersion: null, installedInstances: [] })))
    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

    const install = (await screen.findByText('Installs the latest version (v2.0.0).')).parentElement as HTMLElement
    await screen.findByText('Runs on Python 3.15')
    if (reason === null) {
      await waitFor(() => expect(within(install).getByRole('button', { name: 'Install' })).toBeEnabled())
      expect(screen.queryByTestId('python-refusal')).not.toBeInTheDocument()
    } else {
      expect(await screen.findByTestId('python-refusal')).toHaveTextContent(reason)
      expect(within(install).getByRole('button', { name: 'Install' })).toBeDisabled()
    }
  }, 30_000)
})
