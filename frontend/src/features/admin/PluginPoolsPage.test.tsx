import { act, fireEvent, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { buildUser } from '../../test/fixtures'
import { queryClient } from '../../lib/queryClient'
import type { PluginPoolResponse } from '../../contracts/generated/plugins'

const PATH = '/app/admin/plugin-pools'
const TOKEN = `rpt_${'Ab3_-xYz9Q'.repeat(4)}Abc`
const NEW_TOKEN = `rpt_${'Zy8-_wVu7P'.repeat(4)}Zyx`

const defaultPool: PluginPoolResponse = {
  isDefault: true,
  id: 'default',
  name: 'Default pool',
  connectsFromOutside: false,
  connected: true,
  since: '2026-05-20T10:00:00Z',
  replicaId: null,
  build: '1.0.0',
  types: [],
  requiredProcesses: 1,
  hostReplicaId: null,
}

const connectedPool: PluginPoolResponse = {
  isDefault: false,
  id: 'garage',
  name: 'Garage pool',
  connectsFromOutside: true,
  connected: true,
  since: '2026-05-21T08:00:00Z',
  replicaId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
  build: '1.0.0',
  types: [],
  requiredProcesses: 1,
  hostReplicaId: null,
}

const awayPool: PluginPoolResponse = {
  isDefault: false,
  id: 'attic',
  name: 'Attic pool',
  connectsFromOutside: true,
  connected: false,
  since: '2026-05-19T08:00:00Z',
  replicaId: null,
  build: null,
  types: [],
  requiredProcesses: 1,
  hostReplicaId: null,
}

const neverPool: PluginPoolResponse = {
  isDefault: false,
  id: 'cellar',
  name: 'Cellar pool',
  connectsFromOutside: true,
  connected: false,
  since: null,
  replicaId: null,
  build: null,
  types: [],
  requiredProcesses: 1,
  hostReplicaId: null,
}

const bridgeInstanceId = '11111111-1111-4111-8111-111111111111'
const lampInstanceId = '22222222-2222-4222-8222-222222222222'
const idleInstanceId = '33333333-3333-4333-8333-333333333333'

const egressRefusal =
  "The plugin type 'zigbee2mqtt' uses network egress and runs in the pool 'garage', which connects from outside, but no egress proxy address is configured for such pools (Plugins:Pools:EgressProxy)."
const defaultMoveRefusal = 'the move failed'

const poolWithTypes: PluginPoolResponse = {
  ...connectedPool,
  types: [
    {
      pluginTypeId: 'zigbee2mqtt',
      displayName: 'Zigbee2MQTT',
      instances: [
        { instanceId: bridgeInstanceId, name: 'Zigbee bridge', enabled: true, runningPoolId: 'garage', moveRefusal: null },
        { instanceId: lampInstanceId, name: 'Lamp bridge', enabled: true, runningPoolId: 'attic', moveRefusal: egressRefusal },
        { instanceId: idleInstanceId, name: 'Idle bridge', enabled: false, runningPoolId: null, moveRefusal: null },
      ],
    },
  ],
}

const defaultWithRefusal: PluginPoolResponse = {
  ...defaultPool,
  types: [
    {
      pluginTypeId: 'matter',
      displayName: 'Matter',
      instances: [
        { instanceId: bridgeInstanceId, name: 'Matter hub', enabled: true, runningPoolId: 'garage', moveRefusal: defaultMoveRefusal },
      ],
    },
  ],
}

async function openMoveDialog(typeName: string) {
  await userEvent.click(await screen.findByRole('button', { name: new RegExp(`^move ${typeName}$`, 'i') }))
  return screen.findByRole('dialog', { name: /move/i })
}

async function chooseTarget(dialog: HTMLElement, poolName: string) {
  fireEvent.mouseDown(within(dialog).getByRole('combobox'))
  await waitFor(() => expect(document.querySelectorAll('[role="option"]').length).toBeGreaterThan(0))
  const option = Array.from(document.querySelectorAll('[role="option"]'))
    .find((o) => o.textContent?.includes(poolName))
  expect(option).toBeDefined()
  await userEvent.click(option as HTMLElement)
}

function listPools(pools: PluginPoolResponse[]) {
  server.use(http.get('/api/plugins/pools', () => HttpResponse.json(pools)))
}

function refusal(status: number, errorCode: string, detail: string) {
  return HttpResponse.json({ title: 'Refused', detail, status, errorCode }, { status })
}

function tokenIsHeldByAnyCache(token: string): boolean {
  const inQueries = queryClient.getQueryCache().getAll()
    .some((query) => JSON.stringify(query.state.data ?? null).includes(token))
  const inMutations = queryClient.getMutationCache().getAll()
    .some((mutation) => JSON.stringify([
      mutation.state.data ?? null,
      mutation.state.variables ?? null,
      mutation.state.error?.message ?? null,
    ]).includes(token))
  return inQueries || inMutations
}

function documentShows(token: string): boolean {
  const inText = (document.body.textContent ?? '').includes(token)
  const inFields = Array.from(document.querySelectorAll('input, textarea'))
    .some((field) => (field as HTMLInputElement).value.includes(token))
  return inText || inFields
}

async function openAddDialog() {
  await userEvent.click(await screen.findByRole('button', { name: /^add pool$/i }))
  return screen.findByRole('dialog', { name: /add pool/i })
}

async function addPool(id: string, name: string) {
  const dialog = await openAddDialog()
  await userEvent.type(within(dialog).getByLabelText(/pool id/i), id)
  await userEvent.type(within(dialog).getByLabelText(/pool name/i), name)
  await userEvent.click(within(dialog).getByRole('button', { name: /^add$/i }))
}

let listRequests = 0
const countListRequests = ({ request }: { request: Request }) => {
  if (request.method === 'GET' && new URL(request.url).pathname === '/api/plugins/pools') listRequests += 1
}

beforeEach(() => {
  listRequests = 0
  server.events.on('request:start', countListRequests)
})

afterEach(() => {
  server.events.removeListener('request:start', countListRequests)
  vi.useRealTimers()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

beforeAll(async () => {
  listPools([defaultPool, connectedPool, awayPool])
  await warmUpRoute({ path: PATH }, (wait) => screen.findByTestId('pool-garage', {}, wait))
}, 300_000)

describe('PluginPoolsPage', () => {
  it('shows only the tabs and the restricted notice without integrations.manage', async () => {
    await renderApp({ path: PATH, user: buildUser(['integrations.read'], ['Viewer']) })

    expect(await screen.findByText(/plugin pool management is restricted/i)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /add pool/i })).not.toBeInTheDocument()
  })

  it('names the replica that hosts a pool and says nothing of a host when none is named', async () => {
    listPools([defaultPool, { ...connectedPool, hostReplicaId: 'reeve-1' }, awayPool])

    await renderApp({ path: PATH })

    await screen.findByTestId('pool-garage')
    expect(within(screen.getByTestId('pool-garage')).getByText(/hosted by replica reeve-1/i)).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-attic')).queryByText(/hosted by replica/i)).not.toBeInTheDocument()
    expect(within(screen.getByTestId('pool-default')).queryByText(/hosted by replica/i)).not.toBeInTheDocument()
  })

  it('lists the default pool first and words each state', async () => {
    listPools([neverPool, awayPool, connectedPool, { ...defaultPool, connected: false }])

    await renderApp({ path: PATH })

    await screen.findByTestId('pool-default')
    const order = screen.getAllByTestId(/^pool-/).map((card) => card.getAttribute('data-testid'))
    expect(order).toEqual(['pool-default', 'pool-attic', 'pool-cellar', 'pool-garage'])
    expect(within(screen.getByTestId('pool-default')).getByText(/the backend runs this pool/i)).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-default')).getByText(/not running since/i)).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-default')).getByText('Not running')).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-garage')).getByText(/connected since/i)).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-garage')).getByText(/build 1\.0\.0/i)).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-attic')).getByText(/not connected since/i)).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-cellar')).getByText(/has not connected since the backend started/i))
      .toBeInTheDocument()
  })

  it('words a pool the backend runs that is up as running and not as connected', async () => {
    listPools([defaultPool])

    await renderApp({ path: PATH })

    const card = await screen.findByTestId('pool-default')
    expect(within(card).getByText('Running')).toBeInTheDocument()
    expect(within(card).getByText(/running since/i)).toBeInTheDocument()
    expect(within(card).queryByText(/connected/i)).not.toBeInTheDocument()
  })

  it('words a pool the backend runs that never ran since the backend started as not running', async () => {
    listPools([{ ...defaultPool, connected: false, since: null, build: null }])

    await renderApp({ path: PATH })

    const card = await screen.findByTestId('pool-default')
    expect(within(card).getByText(/not running since the backend started/i)).toBeInTheDocument()
    expect(within(card).queryByText(/connected/i)).not.toBeInTheDocument()
  })

  it('words the default pool that connects as every pool that connects and gives it the pool buttons', async () => {
    listPools([{ ...defaultPool, connectsFromOutside: true, connected: false, since: null, build: null }, connectedPool])

    await renderApp({ path: PATH })

    const card = await screen.findByTestId('pool-default')
    expect(within(card).queryByText(/the backend runs this pool/i)).not.toBeInTheDocument()
    expect(within(card).getByText(/has not connected since the backend started/i)).toBeInTheDocument()
    expect(within(card).getByText('Not connected')).toBeInTheDocument()
    expect(within(card).getByRole('button', { name: /new token for default pool/i })).toBeEnabled()
    expect(within(card).getByRole('button', { name: /delete default pool/i })).toBeEnabled()
    expect(within(screen.getByTestId('pool-garage')).getByRole('button', { name: /new token for garage pool/i }))
      .toBeInTheDocument()
  })

  it('marks the default pool with a chip and puts it first whatever its id', async () => {
    listPools([awayPool, { ...connectedPool, isDefault: true }, { ...defaultPool, isDefault: false }])

    await renderApp({ path: PATH })

    await screen.findByTestId('pool-garage')
    const order = screen.getAllByTestId(/^pool-/).map((card) => card.getAttribute('data-testid'))
    expect(order).toEqual(['pool-garage', 'pool-attic', 'pool-default'])
    expect(within(screen.getByTestId('pool-garage')).getByText('Default', { selector: '.MuiChip-label' })).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-attic')).queryByText('Default', { selector: '.MuiChip-label' })).not.toBeInTheDocument()
    expect(within(screen.getByTestId('pool-default')).queryByText('Default', { selector: '.MuiChip-label' })).not.toBeInTheDocument()
  })

  it('sends the id and the name and shows the token once with both snippets', async () => {
    let sent: unknown = null
    listPools([defaultPool])
    server.use(http.post('/api/plugins/pools', async ({ request }) => {
      sent = await request.json()
      return HttpResponse.json({ pool: { ...connectedPool, id: 'shed', name: 'Shed pool', connected: false, since: null, build: null }, token: TOKEN }, { status: 201 })
    }))

    await renderApp({ path: PATH })
    await addPool('shed', 'Shed pool')

    const field = await screen.findByTestId('pool-token')
    expect((field as HTMLInputElement).value).toBe(TOKEN)
    expect(sent).toEqual({ id: 'shed', name: 'Shed pool' })
    const compose = screen.getByTestId('pool-compose-snippet').textContent ?? ''
    const helm = screen.getByTestId('pool-helm-snippet').textContent ?? ''
    const origin = window.location.origin
    const composeTokenFile = screen.getByTestId('pool-compose-token-file').textContent ?? ''
    const overlayTokenFile = screen.getByTestId('pool-overlay-token-file').textContent ?? ''
    const overlayEnv = screen.getByTestId('pool-overlay-env').textContent ?? ''
    for (const snippet of [compose, helm]) {
      expect(snippet.includes('shed')).toBe(true)
      expect(snippet.includes(origin)).toBe(true)
    }
    expect(compose.includes(TOKEN)).toBe(false)
    expect(helm.includes(TOKEN)).toBe(true)
    expect(compose.includes('REEVE_POOL_ID: "shed"')).toBe(true)
    expect(compose.includes('plugin-pool-shed:')).toBe(true)
    expect(compose.includes('    file: ./secrets/reeve-pool-token-shed')).toBe(true)
    expect(compose.includes('    security_opt:\n      - no-new-privileges:true\n')).toBe(true)
    expect(compose.includes('        limits:\n          memory: 1G\n')).toBe(true)
    expect(compose.includes('environment: REEVE')).toBe(false)
    expect(compose.includes('content:')).toBe(false)
    expect(compose.includes('The one writable place')).toBe(false)
    expect(compose.includes('# Temporary files, kept in memory: the rest of the root is read-only.')).toBe(true)
    expect(composeTokenFile.includes('secrets/reeve-pool-token-shed')).toBe(true)
    expect(composeTokenFile.includes(TOKEN)).toBe(false)
    expect(overlayTokenFile.includes('deploy/secrets/plugin-pool-token')).toBe(true)
    expect(overlayTokenFile.includes(TOKEN)).toBe(false)
    expect(/REEVE_POOL_TOKEN(?!_FILE)/.test(document.body.textContent ?? '')).toBe(false)
    expect(helm.includes('- id: "shed"')).toBe(true)
    const dialogText = document.body.textContent ?? ''
    expect(dialogText.split('the directory at mode 0700 and the file at mode 0644').length - 1).toBe(1)
    expect(dialogText).not.toContain('1654')
    expect(overlayEnv.includes('REEVE_POOL_ID=shed')).toBe(true)
    expect(overlayEnv).toBe('REEVE_POOL_ID=shed\n')
    expect(screen.getByText(/docker-compose\.plugin-pool\.yml/)).toBeInTheDocument()
    expect(screen.getByText(/on another machine of the site/i)).toBeInTheDocument()
    expect(document.body.textContent?.includes('http://backend:8080')).toBe(false)
  })

  it('changes both snippets with the URL field', async () => {
    listPools([defaultPool])
    server.use(http.post('/api/plugins/pools', () =>
      HttpResponse.json({ pool: { ...connectedPool, id: 'shed', name: 'Shed pool' }, token: TOKEN }, { status: 201 })))

    await renderApp({ path: PATH })
    await addPool('shed', 'Shed pool')

    const url = await screen.findByLabelText(/url the pool dials/i)
    await userEvent.clear(url)
    await userEvent.type(url, 'http://pool-host.example:8080')

    expect(screen.getByTestId('pool-compose-snippet').textContent?.includes('REEVE_POOL_URL: "http://pool-host.example:8080"')).toBe(true)
    expect(screen.getByTestId('pool-helm-snippet').textContent?.includes('http://pool-host.example:8080')).toBe(true)
  })

  it('does not close the token dialog on Escape and closes it only after the acknowledgement', async () => {
    listPools([defaultPool])
    server.use(http.post('/api/plugins/pools', () =>
      HttpResponse.json({ pool: { ...connectedPool, id: 'shed', name: 'Shed pool' }, token: TOKEN }, { status: 201 })))

    await renderApp({ path: PATH })
    await addPool('shed', 'Shed pool')
    await screen.findByTestId('pool-token')

    await userEvent.keyboard('{Escape}')
    expect(screen.getByTestId('pool-token')).toBeInTheDocument()

    const done = screen.getByRole('button', { name: /^done$/i })
    expect(done).toBeDisabled()
    await userEvent.click(screen.getByRole('checkbox', { name: /i have saved the token/i }))
    await userEvent.click(done)

    await waitFor(() => expect(screen.queryByTestId('pool-token')).not.toBeInTheDocument())
  })

  it('leaves the token in no cache and nowhere in the document after the close', async () => {
    listPools([defaultPool])
    server.use(http.post('/api/plugins/pools', () =>
      HttpResponse.json({ pool: { ...connectedPool, id: 'shed', name: 'Shed pool' }, token: TOKEN }, { status: 201 })))

    await renderApp({ path: PATH })
    await addPool('shed', 'Shed pool')
    await screen.findByTestId('pool-token')
    expect(documentShows(TOKEN)).toBe(true)

    await userEvent.click(screen.getByRole('checkbox', { name: /i have saved the token/i }))
    await userEvent.click(screen.getByRole('button', { name: /^done$/i }))
    await waitFor(() => expect(screen.queryByTestId('pool-token')).not.toBeInTheDocument())

    expect(tokenIsHeldByAnyCache(TOKEN)).toBe(false)
    expect(documentShows(TOKEN)).toBe(false)
    expect(await screen.findByTestId('pool-shed')).toBeInTheDocument()
  })

  it('reports a failed copy', async () => {
    vi.stubGlobal('navigator', {
      ...navigator,
      clipboard: { writeText: vi.fn().mockRejectedValue(new Error('denied')) },
    })
    listPools([defaultPool])
    server.use(http.post('/api/plugins/pools', () =>
      HttpResponse.json({ pool: { ...connectedPool, id: 'shed', name: 'Shed pool' }, token: TOKEN }, { status: 201 })))

    await renderApp({ path: PATH })
    await addPool('shed', 'Shed pool')
    await screen.findByTestId('pool-token')

    await userEvent.click(screen.getByRole('button', { name: /copy token/i }))

    expect(await screen.findByText(/the copy failed/i)).toBeInTheDocument()
  })

  it('keeps the form open with the backend text when the pool exists', async () => {
    listPools([defaultPool, connectedPool])
    server.use(http.post('/api/plugins/pools', () =>
      refusal(409, 'pool_exists', "The pool 'garage' already exists.")))

    await renderApp({ path: PATH })
    await addPool('garage', 'Garage pool')

    expect(await screen.findByText("The pool 'garage' already exists.")).toBeInTheDocument()
    const dialog = screen.getByRole('dialog', { name: /add pool/i })
    expect(within(dialog).getByLabelText(/pool id/i)).toHaveValue('garage')
    expect(within(dialog).getByLabelText(/pool name/i)).toHaveValue('Garage pool')
    expect(screen.queryByTestId('pool-token')).not.toBeInTheDocument()
  })

  it('asks before a new token and then shows it', async () => {
    let rotations = 0
    listPools([defaultPool, connectedPool])
    server.use(http.post('/api/plugins/pools/garage/token', () => {
      rotations += 1
      return HttpResponse.json({ token: NEW_TOKEN })
    }))

    await renderApp({ path: PATH })
    await userEvent.click(await screen.findByRole('button', { name: /new token for garage pool/i }))

    const confirm = await screen.findByRole('dialog', { name: /new token/i })
    expect(within(confirm).getByText(/ends the live session/i)).toBeInTheDocument()
    expect(within(confirm).getByText(/start the pool again with the new token/i)).toBeInTheDocument()
    expect(rotations).toBe(0)

    await userEvent.click(within(confirm).getByRole('button', { name: /create new token/i }))

    const field = await screen.findByTestId('pool-token')
    expect((field as HTMLInputElement).value).toBe(NEW_TOKEN)
    expect(rotations).toBe(1)
    expect(screen.getByTestId('pool-compose-snippet').textContent?.includes('REEVE_POOL_ID: "garage"')).toBe(true)

    await userEvent.click(screen.getByRole('checkbox', { name: /i have saved the token/i }))
    await userEvent.click(screen.getByRole('button', { name: /^done$/i }))
    await waitFor(() => expect(screen.queryByTestId('pool-token')).not.toBeInTheDocument())
    expect(tokenIsHeldByAnyCache(NEW_TOKEN)).toBe(false)
    expect(documentShows(NEW_TOKEN)).toBe(false)
  })

  it('shows the refusal of a delete and keeps the dialog, then removes the row once confirmed', async () => {
    let pools = [defaultPool, connectedPool]
    let refuse = true
    server.use(
      http.get('/api/plugins/pools', () => HttpResponse.json(pools)),
      http.delete('/api/plugins/pools/garage', () => {
        if (refuse) return refusal(409, 'pool_has_types', "The pool 'garage' still has plugin types assigned: zigbee.")
        pools = [defaultPool]
        return new HttpResponse(null, { status: 204 })
      }),
    )

    await renderApp({ path: PATH })
    await userEvent.click(await screen.findByRole('button', { name: /delete garage pool/i }))
    const dialog = await screen.findByRole('dialog', { name: /delete pool/i })
    await userEvent.click(within(dialog).getByRole('button', { name: /^delete$/i }))

    expect(await within(dialog).findByText(/still has plugin types assigned: zigbee/i)).toBeInTheDocument()
    expect(screen.getByTestId('pool-garage')).toBeInTheDocument()

    refuse = false
    await userEvent.click(within(dialog).getByRole('button', { name: /^delete$/i }))

    await waitFor(() => expect(screen.queryByTestId('pool-garage')).not.toBeInTheDocument())
    await waitFor(() => expect(screen.queryByRole('dialog', { name: /delete pool/i })).not.toBeInTheDocument())
  })

  it('disables adding a pool and moving a type, and offers a new token and a delete, while pluginInstall is off', async () => {
    listPools([defaultPool, poolWithTypes])

    await renderApp({
      path: PATH,
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], pluginInstall: false }),
    })

    expect(await screen.findByRole('button', { name: /^add pool$/i })).toBeDisabled()
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(await screen.findByRole('button', { name: /^move Zigbee2MQTT$/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /new token for garage pool/i })).toBeEnabled()
    expect(screen.getByRole('button', { name: /delete garage pool/i })).toBeEnabled()
  })

  it('rotates the token of a pool while pluginInstall is off', async () => {
    let rotations = 0
    listPools([defaultPool, connectedPool])
    server.use(http.post('/api/plugins/pools/garage/token', () => {
      rotations += 1
      return HttpResponse.json({ token: NEW_TOKEN })
    }))

    await renderApp({
      path: PATH,
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], pluginInstall: false }),
    })
    await userEvent.click(await screen.findByRole('button', { name: /new token for garage pool/i }))
    const confirm = await screen.findByRole('dialog', { name: /new token/i })
    await userEvent.click(within(confirm).getByRole('button', { name: /create new token/i }))

    const field = await screen.findByTestId('pool-token')
    expect(field).toHaveValue(NEW_TOKEN)
    expect(rotations).toBe(1)
  })

  it('deletes a pool while pluginInstall is off', async () => {
    let pools = [defaultPool, connectedPool]
    server.use(
      http.get('/api/plugins/pools', () => HttpResponse.json(pools)),
      http.delete('/api/plugins/pools/garage', () => {
        pools = [defaultPool]
        return new HttpResponse(null, { status: 204 })
      }),
    )

    await renderApp({
      path: PATH,
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], pluginInstall: false }),
    })
    await userEvent.click(await screen.findByRole('button', { name: /delete garage pool/i }))
    const dialog = await screen.findByRole('dialog', { name: /delete pool/i })
    await userEvent.click(within(dialog).getByRole('button', { name: /^delete$/i }))

    await waitFor(() => expect(screen.queryByTestId('pool-garage')).not.toBeInTheDocument())
  })

  it('keeps the data and disables every write with the notice while the feature is managed', async () => {
    listPools([defaultPool, connectedPool])

    await renderApp({
      path: PATH,
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: ['plugin-pools'] }),
    })

    expect(await screen.findByTestId('pool-garage')).toBeInTheDocument()
    expect(screen.getByText('Managed by the deployment configuration', { selector: 'p' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^add pool$/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /new token for garage pool/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /delete garage pool/i })).toBeDisabled()
  })

  it('lists a pool\'s types with their instances and where each instance runs', async () => {
    listPools([defaultWithRefusal, poolWithTypes])

    await renderApp({ path: PATH })

    const garage = await screen.findByTestId('pool-garage')
    expect(within(garage).getByText('Zigbee2MQTT')).toBeInTheDocument()
    const bridge = within(garage).getByTestId(`instance-${bridgeInstanceId}`)
    expect(within(bridge).getByText('Zigbee bridge')).toBeInTheDocument()
    expect(within(bridge).queryByText(/runs in/i)).not.toBeInTheDocument()
    const lamp = within(garage).getByTestId(`instance-${lampInstanceId}`)
    expect(within(lamp).getByText('Runs in attic')).toBeInTheDocument()
    expect(within(lamp).getByText(egressRefusal)).toBeInTheDocument()
    expect(within(garage).getByTestId(`instance-${idleInstanceId}`)).toHaveTextContent(/not running/i)

    const hub = within(screen.getByTestId('pool-default')).getByTestId(`instance-${bridgeInstanceId}`)
    expect(within(hub).getByText('Runs in garage')).toBeInTheDocument()
    expect(within(hub).getByText(defaultMoveRefusal)).toBeInTheDocument()
  })

  it('moves a type to the chosen pool and marks the list stale', async () => {
    listPools([defaultPool, poolWithTypes, awayPool])
    const moved = vi.fn()

    server.use(http.put('/api/plugins/pools/:poolId/types/:typeId', ({ params }) => {
      moved(params.poolId, params.typeId)
      return new HttpResponse(null, { status: 204 })
    }))

    await renderApp({ path: PATH })
    const dialog = await openMoveDialog('Zigbee2MQTT')
    expect(within(dialog).getByText(
      /the type's instances are reloaded in the chosen pool\. a version that was installed and not yet reloaded becomes the running one\./i,
    )).toBeInTheDocument()
    await chooseTarget(dialog, 'Attic pool')
    await userEvent.click(within(dialog).getByRole('button', { name: /^move$/i }))

    await waitFor(() => expect(moved).toHaveBeenCalledWith('attic', 'zigbee2mqtt'))
    await waitFor(() => expect(screen.queryByRole('dialog', { name: /move/i })).not.toBeInTheDocument())
    await waitFor(() => expect(listRequests).toBe(2))
  })

  it.each([
    [409, 'pool_not_connected', "The plugin type 'zigbee2mqtt' cannot be assigned to the pool 'attic': the pool is not connected. Start the pool and try again."],
    [409, 'type_not_offered', "The plugin type 'zigbee2mqtt' is installed at version 2.0.0, but this host does not offer that release. The type's registration record and its instances say why."],
    [409, 'plugin_files_unreadable', "The assembly 'Zigbee2Mqtt.dll' of the plugin cannot be read."],
    [504, 'assignment_unconfirmed', "The assignment of the plugin type 'zigbee2mqtt' to the pool 'attic' by replica 'reeve-1', which hosts the pool, was not confirmed. It may have been assigned; read the pool list before you try again."],
    [503, 'not-host', "Replica 'reeve-1' no longer hosts the pool 'attic'. Nothing ran. Try again once the cluster status shows its host."],
  ])('shows the text of a %i answer with the code %s and keeps the move dialog', async (status, code, detail) => {
    listPools([defaultPool, poolWithTypes, awayPool])
    server.use(http.put('/api/plugins/pools/:poolId/types/:typeId', () => refusal(status, code, detail)))

    await renderApp({ path: PATH })
    const dialog = await openMoveDialog('Zigbee2MQTT')
    await chooseTarget(dialog, 'Attic pool')
    await userEvent.click(within(dialog).getByRole('button', { name: /^move$/i }))

    expect(await within(dialog).findByText(detail)).toBeInTheDocument()
    expect(screen.getByRole('dialog', { name: /move/i })).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: /^move$/i })).toBeEnabled()
  })

  it('shows the text of the answer without a code for a type that is gone and keeps the dialog', async () => {
    listPools([defaultPool, poolWithTypes, awayPool])
    server.use(http.put('/api/plugins/pools/:poolId/types/:typeId', () =>
      HttpResponse.json({ title: 'Not Found', detail: 'Plugin type not found', status: 404 }, { status: 404 })))

    await renderApp({ path: PATH })
    const dialog = await openMoveDialog('Zigbee2MQTT')
    await chooseTarget(dialog, 'Attic pool')
    await userEvent.click(within(dialog).getByRole('button', { name: /^move$/i }))

    expect(await within(dialog).findByText('Plugin type not found')).toBeInTheDocument()
    expect(screen.getByRole('dialog', { name: /move/i })).toBeInTheDocument()
  })

  it('refetches the list every 10 seconds while the tab is open', async () => {
    listPools([defaultPool, { ...connectedPool, connected: false, since: null, build: null }])
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    await renderApp({ path: PATH })
    const garage = await screen.findByTestId('pool-garage')
    expect(within(garage).getByText('Not connected')).toBeInTheDocument()
    expect(listRequests).toBe(1)

    listPools([defaultPool, connectedPool])
    act(() => { vi.advanceTimersByTime(10_000) })

    await waitFor(() => expect(listRequests).toBe(2))
    await waitFor(() => expect(within(screen.getByTestId('pool-garage')).getByText('Connected')).toBeInTheDocument())
  })

  it('disables the move with a reason when no other pool exists', async () => {
    listPools([{
      ...defaultPool,
      types: [{
        pluginTypeId: 'matter',
        displayName: 'Matter',
        instances: [],
      }],
    }])

    await renderApp({ path: PATH })

    const move = await screen.findByRole('button', { name: /^move matter$/i })
    expect(move).toBeDisabled()
    expect(move).toHaveAttribute('title', 'No other pool exists')
  })

  it('disables the move while the feature is managed', async () => {
    listPools([defaultPool, poolWithTypes])

    await renderApp({
      path: PATH,
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: ['plugin-pools'] }),
    })

    expect(await screen.findByRole('button', { name: /^move zigbee2mqtt$/i })).toBeDisabled()
  })
})

describe('PluginPoolsPage default pool', () => {
  const unplacedType = {
    pluginTypeId: 'matter',
    displayName: 'Matter',
    instances: [
      { instanceId: bridgeInstanceId, name: 'Matter hub', enabled: true, runningPoolId: null, moveRefusal: null },
    ],
  }

  function statefulPools(initial: PluginPoolResponse[]) {
    const state = { pools: initial }
    server.use(http.get('/api/plugins/pools', () => HttpResponse.json(state.pools)))
    return state
  }

  it('makeDefaultCallsTheRouteAndMovesTheChip', async () => {
    const state = statefulPools([defaultPool, connectedPool])
    const made = vi.fn()
    server.use(http.post('/api/plugins/pools/:poolId/default', ({ params }) => {
      made(params.poolId)
      state.pools = [{ ...defaultPool, isDefault: false }, { ...connectedPool, isDefault: true }]
      return new HttpResponse(null, { status: 204 })
    }))

    await renderApp({ path: PATH })
    await userEvent.click(await screen.findByRole('button', { name: /make garage pool the default/i }))

    await waitFor(() => expect(made).toHaveBeenCalledWith('garage'))
    await waitFor(() => {
      const order = screen.getAllByTestId(/^pool-/).map((card) => card.getAttribute('data-testid'))
      expect(order).toEqual(['pool-garage', 'pool-default'])
    })
    expect(within(screen.getByTestId('pool-garage')).getByRole('button', { name: /clear default garage pool/i })).toBeEnabled()
    expect(within(screen.getByTestId('pool-default')).getByRole('button', { name: /make default pool the default/i })).toBeEnabled()
  })

  it('clearDefaultCallsTheRouteAndLeavesNoDefault', async () => {
    const state = statefulPools([defaultPool, connectedPool])
    const cleared = vi.fn()
    server.use(http.delete('/api/plugins/pools/:poolId/default', ({ params }) => {
      cleared(params.poolId)
      state.pools = [{ ...defaultPool, isDefault: false }, connectedPool]
      return new HttpResponse(null, { status: 204 })
    }))

    await renderApp({ path: PATH })
    await userEvent.click(await screen.findByRole('button', { name: /clear default default pool/i }))

    await waitFor(() => expect(cleared).toHaveBeenCalledWith('default'))
    expect(await screen.findByTestId('pools-no-default-notice'))
      .toHaveTextContent('No pool is the default: each native plugin install names its pool.')
    expect(screen.queryByText('Default', { selector: '.MuiChip-label' })).not.toBeInTheDocument()
  })

  it('showsTheRefusalWhenAnotherChangeOfTheDefaultCommittedFirst', async () => {
    statefulPools([defaultPool, connectedPool])
    server.use(http.post('/api/plugins/pools/:poolId/default', () =>
      refusal(409, 'pool_default_changed', 'Another change of the default pool committed first. Reload the pools and try again.')))

    await renderApp({ path: PATH })
    await userEvent.click(await screen.findByRole('button', { name: /make garage pool the default/i }))

    expect(await screen.findByTestId('pool-default-error')).toHaveTextContent('Another change of the default pool committed first.')
  })

  it('disablesTheDefaultButtonsUnderManagedPools', async () => {
    statefulPools([defaultPool, connectedPool])

    await renderApp({
      path: PATH,
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: ['plugin-pools'] }),
    })

    const make = await screen.findByRole('button', { name: /make garage pool the default/i })
    const clear = screen.getByRole('button', { name: /clear default default pool/i })
    expect(make).toBeDisabled()
    expect(clear).toBeDisabled()
    expect(make).toHaveAttribute('title', 'Managed by the deployment configuration')
    expect(clear).toHaveAttribute('title', 'Managed by the deployment configuration')
  })

  it('deletingTheDefaultAsksForConfirmationAndNamesTheConsequence', async () => {
    const state = statefulPools([defaultPool, connectedPool])
    const removed = vi.fn()
    server.use(http.delete('/api/plugins/pools/:poolId', ({ params }) => {
      removed(params.poolId)
      state.pools = [connectedPool]
      return new HttpResponse(null, { status: 204 })
    }))

    await renderApp({ path: PATH })
    await userEvent.click(await screen.findByRole('button', { name: /delete default pool/i }))
    const dialog = await screen.findByRole('dialog', { name: /delete pool/i })
    expect(within(dialog).getByText(/This pool is the default\. After it is deleted no pool is the default, and installing a native plugin needs a pool chosen in the install dialog\./))
      .toBeInTheDocument()
    await userEvent.click(within(dialog).getByRole('button', { name: /^delete$/i }))

    await waitFor(() => expect(removed).toHaveBeenCalledWith('default'))
    await waitFor(() => expect(screen.queryByTestId('pool-default')).not.toBeInTheDocument())
  })

  it('showsTheRefusalOfDeletingAPoolThatHoldsTypesAsReturned', async () => {
    statefulPools([defaultPool, connectedPool])
    const text = "The pool 'default' still holds the installed plugin types matter. Move them to another pool in Settings > Plugins > Pools, or uninstall them, before deleting it."
    server.use(http.delete('/api/plugins/pools/default', () => refusal(409, 'pool_has_types', text)))

    await renderApp({ path: PATH })
    await userEvent.click(await screen.findByRole('button', { name: /delete default pool/i }))
    const dialog = await screen.findByRole('dialog', { name: /delete pool/i })
    await userEvent.click(within(dialog).getByRole('button', { name: /^delete$/i }))

    expect(await within(dialog).findByText(text)).toBeInTheDocument()
  })

  it('showsTheNotAssignedSectionAndAssignsATypeToAPool', async () => {
    statefulPools([defaultPool, connectedPool])
    let unplaced = [unplacedType]
    const assigned = vi.fn()
    server.use(
      http.get('/api/plugins/pools/unplaced', () => HttpResponse.json(unplaced)),
      http.put('/api/plugins/pools/:poolId/types/:typeId', ({ params }) => {
        assigned(params.poolId, params.typeId)
        unplaced = []
        return new HttpResponse(null, { status: 204 })
      }),
    )

    await renderApp({ path: PATH })
    const section = await screen.findByTestId('unplaced-types')
    expect(within(section).getByText('Not assigned to a pool')).toBeInTheDocument()
    expect(within(section).getByText('Matter hub')).toBeInTheDocument()
    await userEvent.click(within(section).getByRole('button', { name: /^assign matter$/i }))
    const dialog = await screen.findByRole('dialog', { name: /assign matter/i })
    await chooseTarget(dialog, 'Garage pool')
    await userEvent.click(within(dialog).getByRole('button', { name: /^assign$/i }))

    await waitFor(() => expect(assigned).toHaveBeenCalledWith('garage', 'matter'))
    await waitFor(() => expect(screen.queryByTestId('unplaced-types')).not.toBeInTheDocument())
  })

  it('hidesTheNotAssignedSectionWhenEveryTypeIsPlaced', async () => {
    const state = statefulPools([defaultPool, poolWithTypes])
    let unplaced = [unplacedType]
    server.use(
      http.get('/api/plugins/pools/unplaced', () => HttpResponse.json(unplaced)),
      http.post('/api/plugins/pools/:poolId/default', () => {
        unplaced = []
        state.pools = [{ ...defaultPool, isDefault: false }, { ...poolWithTypes, isDefault: true }]
        return new HttpResponse(null, { status: 204 })
      }),
    )

    await renderApp({ path: PATH })

    const section = await screen.findByTestId('unplaced-types')
    expect(within(section).getByText('Matter hub')).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-garage')).getByText('Zigbee2MQTT')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: /make garage pool the default/i }))

    await waitFor(() => expect(screen.queryByTestId('unplaced-types')).not.toBeInTheDocument())
    expect(within(screen.getByTestId('pool-garage')).getByText('Zigbee2MQTT')).toBeInTheDocument()
  })

  it('disablesAssignUnderManagedPools', async () => {
    statefulPools([defaultPool, connectedPool])
    server.use(http.get('/api/plugins/pools/unplaced', () => HttpResponse.json([unplacedType])))

    await renderApp({
      path: PATH,
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: ['plugin-pools'] }),
    })

    const assign = await screen.findByRole('button', { name: /^assign matter$/i })
    expect(assign).toBeDisabled()
    expect(assign).toHaveAttribute('title', 'Managed by the deployment configuration')
  })

  it('saysSoWhenNoPoolExists', async () => {
    statefulPools([])

    await renderApp({ path: PATH })

    expect(await screen.findByTestId('pools-none-notice'))
      .toHaveTextContent('Plugins cannot be installed or updated while no plugin pool exists.')
    expect(screen.queryByTestId('pools-no-default-notice')).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^add pool$/i })).toBeEnabled()
  })

  it('saysSoWhenPoolsExistAndNoneIsTheDefault', async () => {
    statefulPools([connectedPool])

    await renderApp({ path: PATH })

    expect(await screen.findByTestId('pools-no-default-notice')).toBeInTheDocument()
    expect(screen.queryByTestId('pools-none-notice')).not.toBeInTheDocument()
  })
})
