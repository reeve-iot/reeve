import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { renderApp } from '../../test/render'
import { buildPluginInstance, buildUser } from '../../test/fixtures'
import { server } from '../../test/server'

const viewer = buildUser(['integrations.view'], ['Viewer'])
const manageOnlyPaths = [
  '/repository-credentials',
  '/removal-notice',
  '/matter-bridge/identity',
  '/discovery',
  '/logs',
  '/update',
  '/views/',
  '/plugins/navigation',
]

let requests: { method: string; path: string }[] = []

function record({ request }: { request: Request }) {
  requests.push({ method: request.method, path: new URL(request.url).pathname })
}

function refused() {
  return requests.filter(
    ({ method, path }) =>
      !path.startsWith('/hubs/') && (method !== 'GET' || manageOnlyPaths.some((part) => path.includes(part))),
  )
}

beforeEach(() => {
  requests = []
  server.events.on('request:start', record)
  server.use(
    http.get('/api/auth/me', () => HttpResponse.json(viewer)),
    http.get('/api/plugins/types', () =>
      HttpResponse.json([
        {
          pluginTypeId: 'zigbee2mqtt',
          displayName: 'Zigbee2MQTT',
          description: 'Zigbee integration via MQTT',
          category: 'Input',
          instanceCount: 1,
          isLoaded: true,
          loadError: null,
          configurationSchema: [],
        },
      ]),
    ),
    http.get('/api/plugins/instances', () =>
      HttpResponse.json([
        buildPluginInstance({
          pluginTypeId: 'zigbee2mqtt',
          displayName: 'My Zigbee Bridge',
          isEnabled: true,
          config: undefined,
        }),
      ]),
    ),
  )
})

afterEach(() => {
  server.events.removeListener('request:start', record)
})

describe('a user who only views integrations', () => {
  it.each([
    ['/app/admin/plugins', ['Plugins', 'Publisher indexes']],
    ['/app/admin/matter-bridge', ['Matter bridge', 'Workloads']],
  ])('gets the menu entries next to %s', async (path, names) => {
    server.use(
      http.get('/api/users/me/preferences', () =>
        HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } }),
      ),
    )
    await renderApp({ path, user: viewer })

    for (const name of names) {
      expect((await screen.findAllByRole('link', { name }, { timeout: 60_000 })).length).toBeGreaterThan(0)
    }
    expect(screen.queryByRole('link', { name: 'OIDC' })).not.toBeInTheDocument()
  })

  it('is sent from a plugin view to the instances without asking the plugin for it', async () => {
    await renderApp({ path: '/app/admin/plugins/11111111-1111-4111-8111-111111111111/view/status', user: viewer })

    expect(await screen.findByText('My Zigbee Bridge', {}, { timeout: 60_000 })).toBeInTheDocument()
    expect(refused()).toEqual([])
  })

  it('sees the plugin instances without any way to change them', async () => {
    await renderApp({ path: '/app/admin/plugins', user: viewer })

    expect(await screen.findByText('My Zigbee Bridge', {}, { timeout: 60_000 })).toBeInTheDocument()
    for (const tab of ['Installed', 'Repositories', 'Trusted keys', 'Pools']) {
      expect(screen.getAllByRole('tab', { name: tab }).length).toBeGreaterThan(0)
    }
    expect(screen.queryByRole('button', { name: /More actions for/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /add/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
    expect(refused()).toEqual([])
  })

  it.each([
    ['/app/admin/plugin-repositories', '/api/plugins/repositories'],
    ['/app/admin/plugin-trusted-keys', '/api/plugins/trusted-keys'],
    ['/app/admin/plugin-pools', '/api/plugins/pools'],
    ['/app/admin/resource-indexes', '/api/resource-indexes'],
  ])('opens %s and asks for nothing it would be refused', async (path, read) => {
    await renderApp({ path, user: viewer })

    await waitFor(() => expect(requests.map((request) => request.path)).toContain(read), { timeout: 60_000 })
    expect(screen.queryByText(/is restricted/i)).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^(add|deploy|trust|sync)\b/i })).not.toBeInTheDocument()
    expect(refused()).toEqual([])
  })
})
