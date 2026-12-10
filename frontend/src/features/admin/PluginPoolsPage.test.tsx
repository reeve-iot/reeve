import { cleanup, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { renderApp } from '../../test/render'
import { server } from '../../test/server'
import { buildUser } from '../../test/fixtures'
import { queryClient } from '../../lib/queryClient'
import type { PluginPoolResponse } from '../../contracts/generated/plugins'

const PATH = '/app/admin/plugin-pools'
const TOKEN = `rpt_${'Ab3_-xYz9Q'.repeat(4)}Abc`
const NEW_TOKEN = `rpt_${'Zy8-_wVu7P'.repeat(4)}Zyx`

const defaultPool: PluginPoolResponse = {
  id: 'default',
  name: 'Default pool',
  connectsFromOutside: false,
  connected: true,
  since: '2026-05-20T10:00:00Z',
  replicaId: null,
  build: '1.0.0',
  types: [],
}

const connectedPool: PluginPoolResponse = {
  id: 'garage',
  name: 'Garage pool',
  connectsFromOutside: true,
  connected: true,
  since: '2026-05-21T08:00:00Z',
  replicaId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
  build: '1.0.0',
  types: [],
}

const awayPool: PluginPoolResponse = {
  id: 'attic',
  name: 'Attic pool',
  connectsFromOutside: true,
  connected: false,
  since: '2026-05-19T08:00:00Z',
  replicaId: null,
  build: null,
  types: [],
}

const neverPool: PluginPoolResponse = {
  id: 'cellar',
  name: 'Cellar pool',
  connectsFromOutside: true,
  connected: false,
  since: null,
  replicaId: null,
  build: null,
  types: [],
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

afterEach(() => {
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

beforeAll(async () => {
  await renderApp({ path: PATH })
  cleanup()
}, 300_000)

describe('PluginPoolsPage', () => {
  it('shows only the tabs and the restricted notice without integrations.manage', async () => {
    await renderApp({ path: PATH, user: buildUser(['integrations.read'], ['Viewer']) })

    expect(await screen.findByText(/plugin pool management is restricted/i)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /add pool/i })).not.toBeInTheDocument()
  })

  it('lists the default pool first and words each state', async () => {
    listPools([neverPool, awayPool, connectedPool, { ...defaultPool, connected: false }])

    await renderApp({ path: PATH })

    await screen.findByTestId('pool-default')
    const order = screen.getAllByTestId(/^pool-/).map((card) => card.getAttribute('data-testid'))
    expect(order).toEqual(['pool-default', 'pool-attic', 'pool-cellar', 'pool-garage'])
    expect(within(screen.getByTestId('pool-default')).getByText(/the backend runs this pool/i)).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-default')).getByText(/not connected since/i)).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-default')).getByText('Not connected')).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-garage')).getByText(/connected since/i)).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-garage')).getByText(/build 1\.0\.0/i)).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-attic')).getByText(/not connected since/i)).toBeInTheDocument()
    expect(within(screen.getByTestId('pool-cellar')).getByText(/has not connected since the backend started/i))
      .toBeInTheDocument()
    expect(within(screen.getByTestId('pool-default')).queryByRole('button', { name: /delete|new token/i }))
      .not.toBeInTheDocument()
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
    expect((field as HTMLInputElement).value === TOKEN).toBe(true)
    expect(sent).toEqual({ id: 'shed', name: 'Shed pool' })
    const compose = screen.getByTestId('pool-compose-snippet').textContent ?? ''
    const helm = screen.getByTestId('pool-helm-snippet').textContent ?? ''
    const origin = window.location.origin
    const composeEnv = screen.getByTestId('pool-compose-env').textContent ?? ''
    const overlayEnv = screen.getByTestId('pool-overlay-env').textContent ?? ''
    for (const snippet of [compose, helm]) {
      expect(snippet.includes('shed')).toBe(true)
      expect(snippet.includes(origin)).toBe(true)
    }
    expect(compose.includes(TOKEN)).toBe(false)
    expect(helm.includes(TOKEN)).toBe(true)
    expect(composeEnv.includes(TOKEN)).toBe(true)
    expect(compose.includes('REEVE_POOL_ID: "shed"')).toBe(true)
    expect(compose.includes('plugin-pool-shed:')).toBe(true)
    expect(compose.includes('environment: REEVE_POOL_TOKEN_VALUE')).toBe(true)
    expect(compose.includes('content:')).toBe(false)
    expect(composeEnv.startsWith('REEVE_POOL_TOKEN_VALUE=')).toBe(true)
    expect(helm.includes('- id: "shed"')).toBe(true)
    expect(overlayEnv.includes('REEVE_POOL_ID=shed')).toBe(true)
    expect(overlayEnv.includes(`REEVE_POOL_TOKEN=${TOKEN}`)).toBe(true)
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
    expect((field as HTMLInputElement).value === NEW_TOKEN).toBe(true)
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

  it('keeps the data and disables every write with the notice while pluginInstall is off', async () => {
    listPools([defaultPool, connectedPool])

    await renderApp({
      path: PATH,
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], pluginInstall: false }),
    })

    expect(await screen.findByTestId('pool-garage')).toBeInTheDocument()
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^add pool$/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /new token for garage pool/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /delete garage pool/i })).toBeDisabled()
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
})
