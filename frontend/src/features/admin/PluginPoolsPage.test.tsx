import { act, fireEvent, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { buildUser } from '../../test/fixtures'
import type { PluginPoolResponse } from '../../contracts/generated/plugins'

const PATH = '/app/admin/plugin-pools'

const defaultPool: PluginPoolResponse = {
  isDefault: true,
  id: 'default',
  name: 'Default pool',
  connected: true,
  since: '2026-05-20T10:00:00Z',
  build: '1.0.0',
  types: [],
  requiredProcesses: 1,
  replicas: 1,
  activeReplicas: null,
  applicationId: 'aaaaaaaa-0000-4000-8000-00000000000d',
}

const connectedPool: PluginPoolResponse = {
  isDefault: false,
  id: 'garage',
  name: 'Garage pool',
  connected: true,
  since: '2026-05-21T08:00:00Z',
  build: '1.0.0',
  types: [],
  requiredProcesses: 1,
  replicas: 1,
  activeReplicas: null,
  applicationId: 'aaaaaaaa-0000-4000-8000-00000000000a',
}

const awayPool: PluginPoolResponse = {
  isDefault: false,
  id: 'attic',
  name: 'Attic pool',
  connected: false,
  since: '2026-05-19T08:00:00Z',
  build: null,
  types: [],
  requiredProcesses: 1,
  replicas: 1,
  activeReplicas: null,
  applicationId: 'aaaaaaaa-0000-4000-8000-00000000000b',
}

const neverPool: PluginPoolResponse = {
  isDefault: false,
  id: 'cellar',
  name: 'Cellar pool',
  connected: false,
  since: null,
  build: null,
  types: [],
  requiredProcesses: 1,
  replicas: 1,
  activeReplicas: null,
  applicationId: 'aaaaaaaa-0000-4000-8000-00000000000c',
}

const bridgeInstanceId = '11111111-1111-4111-8111-111111111111'
const lampInstanceId = '22222222-2222-4222-8222-222222222222'
const idleInstanceId = '33333333-3333-4333-8333-333333333333'


const poolWithTypes: PluginPoolResponse = {
  ...connectedPool,
  types: [
    {
      pluginTypeId: 'zigbee2mqtt',
      displayName: 'Zigbee2MQTT',
      instances: [
        { instanceId: bridgeInstanceId, name: 'Zigbee bridge', enabled: true, runningPoolId: 'garage'},
        { instanceId: lampInstanceId, name: 'Lamp bridge', enabled: true, runningPoolId: 'attic'},
        { instanceId: idleInstanceId, name: 'Idle bridge', enabled: false, runningPoolId: null},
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
        { instanceId: bridgeInstanceId, name: 'Matter hub', enabled: true, runningPoolId: 'garage'},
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

function serveNoApplications() {
  server.use(
    http.get('/api/applications/types', () => HttpResponse.json([])),
    http.get('/api/applications', () => HttpResponse.json([])),
  )
}

function cardOrder() {
  return screen.getAllByTestId(/^pool-[a-z]+$/).map((card) => card.getAttribute('data-testid'))
}

function refusal(status: number, errorCode: string, detail: string) {
  return HttpResponse.json({ title: 'Refused', detail, status, errorCode }, { status })
}

let listRequests = 0
const countListRequests = ({ request }: { request: Request }) => {
  if (request.method === 'GET' && new URL(request.url).pathname === '/api/plugins/pools') listRequests += 1
}

beforeEach(() => {
  listRequests = 0
  server.events.on('request:start', countListRequests)
  serveNoApplications()
})

afterEach(() => {
  server.events.removeListener('request:start', countListRequests)
  vi.useRealTimers()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

beforeAll(async () => {
  listPools([defaultPool, connectedPool, awayPool])
  serveNoApplications()
  await warmUpRoute({ path: PATH }, (wait) => screen.findByTestId('pool-garage', {}, wait))
}, 300_000)

describe('PluginPoolsPage', () => {
  it('shows only the tabs and the restricted notice without integrations.manage', async () => {
    await renderApp({ path: PATH, user: buildUser(['integrations.read'], ['Viewer']) })

    expect(await screen.findByText(/plugin pool management is restricted/i)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /deploy pool/i })).not.toBeInTheDocument()
  })

  it('lists the default pool first and words each state', async () => {
    listPools([neverPool, awayPool, connectedPool, { ...defaultPool, connected: false }])

    await renderApp({ path: PATH })

    await screen.findByTestId('pool-default')
    const order = cardOrder()
    expect(order).toEqual(['pool-default', 'pool-attic', 'pool-cellar', 'pool-garage'])
    expect(within(screen.getByTestId('pool-default')).getByText(/not connected since/i)).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-default')).getByText('Not connected')).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-garage')).getByText(/connected since/i)).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-garage')).getByText(/build 1\.0\.0/i)).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-attic')).getByText(/not connected since/i)).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-cellar')).getByText(/this backend replica holds no client for this pool/i))
      .toBeInTheDocument()
  })

  it('words the default pool as every pool and gives it the pool buttons', async () => {
    listPools([{ ...defaultPool, connected: false, since: null, build: null }, connectedPool])

    await renderApp({ path: PATH })

    const card = await screen.findByTestId('pool-default')
    expect(within(card).getByText(/this backend replica holds no client for this pool/i)).toBeInTheDocument()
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
    const order = cardOrder()
    expect(order).toEqual(['pool-garage', 'pool-attic', 'pool-default'])
    expect(within(screen.getByTestId('pool-garage')).getByText('Default', { selector: '.MuiChip-label' })).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-attic')).queryByText('Default', { selector: '.MuiChip-label' })).not.toBeInTheDocument()
    expect(within(screen.getByTestId('pool-default')).queryByText('Default', { selector: '.MuiChip-label' })).not.toBeInTheDocument()
  })

  it('links the name of each pool to its page', async () => {
    listPools([connectedPool])
    serveNoApplications()

    await renderApp({ path: PATH, user: buildUser(['integrations.manage']) })

    expect(await screen.findByRole('link', { name: 'Garage pool' })).toHaveAttribute('href', '/app/admin/plugin-pools/garage')
  })

  it('asks before a new token, then has Reeve restart the pool with it and shows no token', async () => {
    let rotations = 0
    listPools([defaultPool, connectedPool])
    server.use(http.post('/api/plugins/pools/garage/token', () => {
      rotations += 1
      return new HttpResponse(null, { status: 204 })
    }))

    await renderApp({ path: PATH })
    await userEvent.click(await screen.findByRole('button', { name: /new token for garage pool/i }))

    const confirm = await screen.findByRole('dialog', { name: /new token/i })
    expect(within(confirm).getByText(/ends the live session of the pool garage/i)).toBeInTheDocument()
    expect(within(confirm).getByText(/reeve restarts the pool with the new token/i)).toBeInTheDocument()
    expect(rotations).toBe(0)

    await userEvent.click(within(confirm).getByRole('button', { name: /create new token/i }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(rotations).toBe(1)
    expect(screen.queryByRole('textbox')).not.toBeInTheDocument()
  })

  it('keeps the new-token dialog with the backend text when Reeve did not deploy the pool', async () => {
    listPools([defaultPool, connectedPool])
    const text = "The pool 'garage' was not deployed by Reeve. Deploy a pool, move its types there and delete this one."
    server.use(http.post('/api/plugins/pools/garage/token', () => refusal(409, 'pool_not_deployed', text)))

    await renderApp({ path: PATH })
    await userEvent.click(await screen.findByRole('button', { name: /new token for garage pool/i }))
    const confirm = await screen.findByRole('dialog', { name: /new token/i })
    await userEvent.click(within(confirm).getByRole('button', { name: /create new token/i }))

    expect(await within(confirm).findByText(text)).toBeInTheDocument()
    expect(screen.getByRole('dialog', { name: /new token/i })).toBeInTheDocument()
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

  it('offers to spread the plugins only for a pool with more than one active replica', async () => {
    listPools([
      { ...defaultPool, replicas: 3, activeReplicas: 1 },
      { ...connectedPool, replicas: 3, activeReplicas: 3 },
      { ...awayPool, replicas: 3, activeReplicas: null },
    ])

    await renderApp({ path: PATH })

    expect(await screen.findByRole('button', { name: /spread plugins evenly on garage pool/i })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /spread plugins evenly on default pool/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /spread plugins evenly on attic pool/i })).not.toBeInTheDocument()
  })

  it.each([
    [0, /no plugin was moved/i],
    [1, /1 plugin is moving to another replica/i],
    [4, /4 plugins are moving to other replicas/i],
  ])('asks before it spreads the plugins and then says that %i are moving', async (moved, text) => {
    let spreads = 0
    listPools([defaultPool, { ...connectedPool, replicas: 2, activeReplicas: 2 }])
    server.use(http.post('/api/plugins/pools/garage/spread', () => {
      spreads += 1
      return HttpResponse.json({ moved })
    }))

    await renderApp({ path: PATH })
    await userEvent.click(await screen.findByRole('button', { name: /spread plugins evenly on garage pool/i }))
    const confirm = await screen.findByRole('dialog', { name: /spread plugins evenly/i })
    expect(within(confirm).getByText(/each moved plugin restarts once and its devices do not answer for a moment/i)).toBeInTheDocument()
    expect(spreads).toBe(0)

    await userEvent.click(within(confirm).getByRole('button', { name: /^spread$/i }))

    expect(await within(screen.getByTestId('pool-garage')).findByText(text)).toBeInTheDocument()
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(spreads).toBe(1)
  })

  it.each([
    ['pool_spread_mixed_builds', 'The active replicas of the pool run different builds, so an update of the pool is under way. Try again once the update ends.'],
    ['pool_spread_under_way', 'A spread of the pool is under way: plugins it moved have not started yet. Try again once they run.'],
  ])('keeps the spread dialog with the backend text when the pool refuses with %s', async (code, text) => {
    listPools([defaultPool, { ...connectedPool, replicas: 2, activeReplicas: 2 }])
    server.use(http.post('/api/plugins/pools/garage/spread', () => refusal(409, code, text)))

    await renderApp({ path: PATH })
    await userEvent.click(await screen.findByRole('button', { name: /spread plugins evenly on garage pool/i }))
    const confirm = await screen.findByRole('dialog', { name: /spread plugins evenly/i })
    await userEvent.click(within(confirm).getByRole('button', { name: /^spread$/i }))

    expect(await within(confirm).findByText(text)).toBeInTheDocument()
  })

  it('disables deploying a pool and moving a type, and offers a new token and a delete, while pluginInstall is off', async () => {
    listPools([defaultPool, poolWithTypes])

    await renderApp({
      path: PATH,
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], pluginInstall: false }),
    })

    expect(await screen.findByRole('button', { name: /^deploy pool$/i })).toBeDisabled()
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
      return new HttpResponse(null, { status: 204 })
    }))

    await renderApp({
      path: PATH,
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], pluginInstall: false }),
    })
    await userEvent.click(await screen.findByRole('button', { name: /new token for garage pool/i }))
    const confirm = await screen.findByRole('dialog', { name: /new token/i })
    await userEvent.click(within(confirm).getByRole('button', { name: /create new token/i }))

    await waitFor(() => expect(screen.queryByRole('dialog', { name: /new token/i })).not.toBeInTheDocument())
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
    expect(within(garage).getByTestId(`instance-${idleInstanceId}`)).toHaveTextContent(/not running/i)

    const hub = within(screen.getByTestId('pool-default')).getByTestId(`instance-${bridgeInstanceId}`)
    expect(within(hub).getByText('Runs in garage')).toBeInTheDocument()
  })

  it('shows the Python of each pool and marks a type that does not fit with what to do', async () => {
    const refusal = "The plugin 'wled' 1.0.0 runs on Python 3.15. The pool 'garage' has Python 3.14. Choose Python 3.15 in the settings of the pool, or run the plugin in a pool that has it."
    listPools([
      { ...defaultWithRefusal, python: 'No Python' },
      {
        ...poolWithTypes,
        python: 'Python 3.14',
        types: [
          ...(poolWithTypes.types ?? []),
          { pluginTypeId: 'wled', displayName: 'WLED', instances: [], python: 'Python 3.15', pythonRefusal: refusal },
          { pluginTypeId: 'hue', displayName: 'Hue', instances: [], python: 'Python 3.13 or later', pythonRefusal: null },
        ],
      },
      awayPool,
    ])

    await renderApp({ path: PATH })

    const garage = await screen.findByTestId('pool-garage')
    expect(within(garage).getByText('Python 3.14')).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-default')).getByText('No Python')).toBeInTheDocument()
    expect(screen.getByTestId('pool-attic')).not.toHaveTextContent('Python')
    expect(within(screen.getByTestId('type-garage-wled')).getByRole('alert')).toHaveTextContent(refusal)
    expect(screen.getByTestId('type-garage-hue')).toHaveTextContent('Runs on Python 3.13 or later')
    expect(within(screen.getByTestId('type-garage-hue')).queryByRole('alert')).not.toBeInTheDocument()
    expect(screen.getByTestId('type-garage-zigbee2mqtt')).not.toHaveTextContent('Python')
  })

  it('names the Python of the targets when a plugin in Python is moved', async () => {
    listPools([
      { ...defaultPool, python: 'Python 3.15' },
      { ...connectedPool, python: 'Python 3.14', types: [{ pluginTypeId: 'wled', displayName: 'WLED', instances: [], python: 'Python 3.15' }] },
    ])

    await renderApp({ path: PATH })
    const dialog = await openMoveDialog('WLED')

    expect(within(dialog).getByText('WLED runs on Python 3.15.')).toBeInTheDocument()
    await chooseTarget(dialog, 'Default pool (default) - Python 3.15')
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
    [409, 'pool_not_answering', "The plugin type 'zigbee2mqtt' cannot be assigned to the pool 'attic': the pool could not complete the verification. Nothing was changed; try again."],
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

})

describe('PluginPoolsPage default pool', () => {
  const unplacedType = {
    pluginTypeId: 'matter',
    displayName: 'Matter',
    instances: [
      { instanceId: bridgeInstanceId, name: 'Matter hub', enabled: true, runningPoolId: null},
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
      const order = cardOrder()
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
    const text = "The pool 'default' still holds the installed plugin types matter. Move them to another pool in Extensions > Plugins > Pools, or uninstall them, before deleting it."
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

  it('saysSoWhenNoPoolExists', async () => {
    statefulPools([])

    await renderApp({ path: PATH })

    expect(await screen.findByTestId('pools-none-notice'))
      .toHaveTextContent('Plugins cannot be installed or updated while no plugin pool exists. Deploy a pool in Extensions > Plugins > Pools and make it the default.')
    expect(screen.queryByTestId('pools-no-default-notice')).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^deploy pool$/i })).toBeEnabled()
  })

  it('saysSoWhenPoolsExistAndNoneIsTheDefault', async () => {
    statefulPools([connectedPool])

    await renderApp({ path: PATH })

    expect(await screen.findByTestId('pools-no-default-notice')).toBeInTheDocument()
    expect(screen.queryByTestId('pools-none-notice')).not.toBeInTheDocument()
  })
})
