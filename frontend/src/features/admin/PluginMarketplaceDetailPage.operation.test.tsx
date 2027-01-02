import { act, cleanup, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { apiClient } from '../../lib/api'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import type { PluginMarketplaceDetail, PluginOperation } from '../../contracts/generated/plugins'
import { PLUGIN_OPERATION_RUNNING_TITLE } from './usePluginOperations'
import { changesFrom } from '../../test/changes'

const repoId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const instanceId = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'

function detail(installedVersion: string | null): PluginMarketplaceDetail {
  return {
    repositoryId: repoId,
    slug: 'acme/reeve-foo',
    displayName: 'Acme Foo',
    author: 'Acme Inc.',
    description: 'demo',
    readmeUrl: null,
    latestVersion: '2.0.0',
    signatureStatus: 'Signed',
    capabilities: [],
    screenshotUrls: [],
    iconUrl: null,
    installCount: 1,
    lastUpdatedUtc: '2026-05-20T10:00:00Z',
    manifestJson: JSON.stringify({ pluginTypeId: 'acme-foo', version: '2.0.0', displayName: 'Acme Foo', capabilities: [] }),
    releases: [{ version: '2.0.0', releasedAtUtc: '2026-05-20T10:00:00Z', changelog: null, installCount: 1 }],
    isInstalled: installedVersion !== null,
    installedVersion,
    installedInstances: installedVersion === null
      ? []
      : [{ pluginInstanceId: instanceId, displayName: 'My Foo', isEnabled: true, currentVersion: installedVersion }],
  }
}

function operation(overrides: Partial<PluginOperation>): PluginOperation {
  return {
    id: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
    pluginTypeId: 'acme-foo',
    kind: 'Update',
    phase: 'Installing',
    fromVersion: '1.0.0',
    toVersion: '2.0.0',
    reasonCode: null,
    reason: null,
    startedUtc: '2026-05-20T10:00:00Z',
    changedUtc: '2026-05-20T10:00:00Z',
    finishedUtc: null,
    workloadUpdateIntentId: null,
    ...overrides,
  }
}

function serve(installedVersion: string | null, operations: PluginOperation[]) {
  vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detail(installedVersion))
  vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
  vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue({ permissions: [], deviceTypesGranted: [], hostsGranted: [], allHostsGranted: false } as never)
  server.use(
    http.get('/api/plugins/operations', () => HttpResponse.json(operations)),
    http.get('/api/plugins/repositories/:id/releases', () => HttpResponse.json([{
      id: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee', repositoryId: repoId, version: '1.5.0', releasedAtUtc: '2026-05-01T10:00:00Z',
      manifestJson: '{}', assetDownloadUrl: 'https://example.test/foo.zip', sha256: 'a'.repeat(64), isYanked: false,
      createdAtUtc: '2026-05-01T10:00:00Z',
    }])),
  )
}

async function expectWithheld(button: () => HTMLElement) {
  await waitFor(() => expect(button()).toHaveAttribute('title', PLUGIN_OPERATION_RUNNING_TITLE))
  expect(button()).toBeDisabled()
}

const versionInstall = () => screen.getByTestId('version-action-1.5.0')
const pageInstall = () => {
  const [button] = screen.getAllByRole('button', { name: /^install$/i }).filter((candidate) => candidate !== versionInstall())
  return button
}

const open = () => renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })

afterEach(() => {
  vi.useRealTimers()
  vi.restoreAllMocks()
  cleanup()
})

beforeAll(async () => {
  serve(null, [])
  await warmUpRoute({ path: `/app/admin/plugin-marketplace/${repoId}` }, (wait) => screen.findByTestId('version-action-1.5.0', {}, wait))
  vi.restoreAllMocks()
}, 300_000)

describe('PluginMarketplaceDetailPage operation', () => {
  it('shows a running install and withholds the install button', async () => {
    serve(null, [operation({ kind: 'Install', fromVersion: null })])

    await open()

    expect(await screen.findByTestId('plugin-operation-running')).toHaveTextContent('Installing 2.0.0')
    await expectWithheld(pageInstall)
    await expectWithheld(versionInstall)
  })

  it('withholds update, uninstall and every version while the pool checks a build', async () => {
    serve('1.0.0', [operation({ phase: 'CheckingInPool' })])

    await open()

    expect(await screen.findByTestId('plugin-operation-running')).toHaveTextContent('The pool checks the build')
    await expectWithheld(() => screen.getByTestId('user-update-btn'))
    await expectWithheld(() => screen.getByTestId('uninstall-type'))
    await expectWithheld(versionInstall)
  })

  it('links a container update to its deployment', async () => {
    serve('1.0.0', [operation({ phase: 'UpdatingContainers' })])

    await open()

    const line = await screen.findByTestId('plugin-operation-running')
    expect(line).toHaveTextContent('Updating the containers')
    expect(within(line).getByRole('link', { name: 'View the update' })).toHaveAttribute('href', `/app/admin/plugins/${instanceId}/deployment`)
  })

  it('shows why the last install failed and leaves install enabled', async () => {
    serve(null, [operation({ kind: 'Install', phase: 'Failed', reasonCode: 'interrupted', reason: 'Interrupted, install it again.', finishedUtc: '2026-05-20T10:01:00Z' })])

    await open()

    expect(await screen.findByTestId('plugin-operation-failed')).toHaveTextContent('Installing 2.0.0 failed: Interrupted, install it again.')
    await waitFor(() => expect(pageInstall()).toBeEnabled())
    expect(versionInstall()).toBeEnabled()
  })

  it('says nothing about a finished operation or one of another plugin', async () => {
    serve('1.0.0', [
      operation({ phase: 'Done', finishedUtc: '2026-05-20T10:01:00Z' }),
      operation({ id: 'ffffffff-ffff-4fff-8fff-ffffffffffff', pluginTypeId: 'acme-bar' }),
    ])

    await open()

    await waitFor(() => expect(screen.getByTestId('user-update-btn')).toBeEnabled())
    expect(screen.queryByTestId('plugin-operation-running')).not.toBeInTheDocument()
    expect(screen.queryByTestId('plugin-operation-failed')).not.toBeInTheDocument()
  })

  it('follows an open operation to its end and reads the plugin again', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    serve('1.0.0', [operation({})])

    await open()
    await screen.findByTestId('plugin-operation-running')

    serve('2.0.0', [operation({ phase: 'Done', finishedUtc: '2026-05-20T10:01:00Z' })])
    act(() => { vi.advanceTimersByTime(3000) })

    await changesFrom()('PluginType')
    expect(await screen.findByText(/Currently v2\.0\.0/)).toBeInTheDocument()
    expect(screen.queryByTestId('plugin-operation-running')).not.toBeInTheDocument()
    expect(screen.getByTestId('uninstall-type')).toBeEnabled()
  })
})
