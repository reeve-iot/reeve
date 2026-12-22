import { screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { setupUser } from '../../test/userEvent'
import { buildUser } from '../../test/fixtures'
import { useAuthStore } from '../auth/authStore'
import { StoragePage } from './StoragePage'

const database = {
  name: 'db',
  kind: 'database',
  origin: 'builtIn',
  rootPath: null,
  endpoint: null,
  region: null,
  bucket: null,
  accessKey: null,
  prefix: null,
  forcePathStyle: false,
  secretKeySet: false,
}

const cold = {
  ...database,
  name: 'cold',
  kind: 's3',
  origin: 'database',
  bucket: 'bucket-a',
  accessKey: 'ak',
  region: 'eu-west-1',
  secretKeySet: true,
}

const idleMigration = {
  id: null,
  status: null,
  sourceBackend: null,
  targetBackend: null,
  totalObjects: null,
  copiedObjects: null,
  error: null,
  startedUtc: null,
  completedUtc: null,
}

function serveState(providers: unknown[], active = 'db') {
  server.use(
    http.get('/api/admin/storage', () =>
      HttpResponse.json({
        activeBackend: active,
        providers,
        health: { ok: true, error: null, durationMs: 3 },
      }),
    ),
    http.get('/api/admin/storage/migration', () => HttpResponse.json(idleMigration)),
  )
}

function serveMigration(migration: Partial<Record<keyof typeof idleMigration, unknown>>) {
  server.use(
    http.get('/api/admin/storage/migration', () =>
      HttpResponse.json({
        ...idleMigration,
        id: '44444444-4444-4444-8444-444444444444',
        sourceBackend: 'db',
        targetBackend: 'cold',
        ...migration,
      }),
    ),
  )
}

function signIn(permissions = ['home.manage']) {
  useAuthStore.setState({ user: buildUser(permissions), status: 'authenticated' })
}

describe('StoragePage provider list', () => {
  it('lists the providers and marks the active one', async () => {
    signIn()
    serveState([database, cold])
    render(<StoragePage />)

    const row = await screen.findByTestId('provider-row-cold')
    expect(within(row).getByText('secret set')).toBeInTheDocument()
    expect(within(screen.getByTestId('provider-row-db')).getByTestId('active-backend-chip')).toBeInTheDocument()
    expect(within(screen.getByTestId('provider-row-db')).queryByRole('button', { name: /remove/i })).not.toBeInTheDocument()
  })

  it('keeps Save disabled in the add dialog until a secret key is typed', async () => {
    const user = setupUser()
    signIn()
    serveState([database])
    render(<StoragePage />)

    await user.click(await screen.findByTestId('add-provider-button'))
    const dialog = await screen.findByRole('dialog')
    await user.type(within(dialog).getByLabelText(/^name/i), 'cold')
    await user.type(within(dialog).getByLabelText(/^bucket/i), 'bucket-a')
    await user.type(within(dialog).getByLabelText(/access key/i), 'ak')
    expect(within(dialog).getByRole('button', { name: 'Save' })).toBeDisabled()

    await user.type(within(dialog).getByLabelText(/secret key/i), 'sk')
    expect(within(dialog).getByRole('button', { name: 'Save' })).toBeEnabled()
  })

  it('explains an invalid provider name in the dialog and keeps Save disabled', async () => {
    const user = setupUser()
    signIn()
    serveState([database])
    render(<StoragePage />)

    await user.click(await screen.findByTestId('add-provider-button'))
    const dialog = await screen.findByRole('dialog')
    await user.type(within(dialog).getByLabelText(/^name/i), 'Cold')
    await user.type(within(dialog).getByLabelText(/^bucket/i), 'bucket-a')
    await user.type(within(dialog).getByLabelText(/access key/i), 'ak')
    await user.type(within(dialog).getByLabelText(/secret key/i), 'sk')

    expect(within(dialog).getByText(/starting with a letter or digit/i)).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: 'Save' })).toBeDisabled()
  })

  it('adds an s3 provider with the fields of the form', async () => {
    const user = setupUser()
    signIn()
    serveState([database])
    let body = null as Record<string, unknown> | null
    server.use(
      http.post('/api/admin/storage/providers', async ({ request }) => {
        body = (await request.json()) as Record<string, unknown>
        return HttpResponse.json(cold)
      }),
    )
    render(<StoragePage />)

    await user.click(await screen.findByTestId('add-provider-button'))
    const dialog = await screen.findByRole('dialog')
    await user.type(within(dialog).getByLabelText(/^name/i), 'cold')
    await user.type(within(dialog).getByLabelText(/^bucket/i), 'bucket-a')
    await user.type(within(dialog).getByLabelText(/access key/i), 'ak')
    await user.type(within(dialog).getByLabelText(/secret key/i), 'sk')
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(body).not.toBeNull())
    expect(body).toMatchObject({ name: 'cold', kind: 's3', bucket: 'bucket-a', accessKey: 'ak', secretKey: 'sk' })
  }, 15000)

  it('leaves the secret out of an edit that does not retype it', async () => {
    const user = setupUser()
    signIn()
    serveState([database, cold])
    let body = null as Record<string, unknown> | null
    server.use(
      http.put('/api/admin/storage/providers/cold', async ({ request }) => {
        body = (await request.json()) as Record<string, unknown>
        return HttpResponse.json(cold)
      }),
    )
    render(<StoragePage />)

    await user.click(await screen.findByRole('button', { name: 'Edit cold' }))
    const dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(body).not.toBeNull())
    expect(body).not.toHaveProperty('secretKey')
  }, 15000)

  it('shows the reason when removing a provider is refused', async () => {
    const user = setupUser()
    signIn()
    serveState([database, cold])
    server.use(
      http.delete('/api/admin/storage/providers/cold', () =>
        HttpResponse.json(
          { status: 409, detail: "'cold' is the source or target of a migration that has not finished.", errorCode: 'storage_provider_in_migration' },
          { status: 409 },
        ),
      ),
    )
    render(<StoragePage />)

    await user.click(await screen.findByRole('button', { name: 'Remove cold' }))

    expect(await screen.findByText(/source or target of a migration/i)).toBeInTheDocument()
  }, 15000)

  it('switches to a listed provider', async () => {
    const user = setupUser()
    signIn()
    serveState([database, cold])
    let body = null as Record<string, unknown> | null
    server.use(
      http.post('/api/admin/storage/switch', async ({ request }) => {
        body = (await request.json()) as Record<string, unknown>
        return HttpResponse.json({ migrationId: crypto.randomUUID(), status: 'pending' })
      }),
    )
    render(<StoragePage />)

    await user.click(await screen.findByRole('button', { name: 'Switch to cold' }))
    await user.click(await screen.findByTestId('start-switch-button'))

    await waitFor(() => expect(body).not.toBeNull())
    expect(body).toEqual({ targetProvider: 'cold', migrateExistingData: true })
  }, 15000)

  it('keeps the providers visible and disables Switch to and the purge with the notice while host operations is off', async () => {
    useAuthStore.setState({
      user: buildUser(['home.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], hostOperations: false }),
      status: 'authenticated',
    })
    serveState([database, cold])
    server.use(
      http.get('/api/admin/storage/migration', () =>
        HttpResponse.json({ ...idleMigration, id: '11111111-1111-4111-8111-111111111111', status: 'done', sourceBackend: 'db', targetBackend: 'cold' }),
      ),
    )
    render(<StoragePage />)

    expect(await screen.findByTestId('provider-row-cold')).toBeInTheDocument()
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Switch to cold' })).toBeDisabled()
    expect(await screen.findByTestId('purge-button')).toBeDisabled()
  })

  it('aborts a running migration after confirmation and shows it failed', async () => {
    const user = setupUser()
    signIn()
    serveState([database, cold])
    const running = {
      ...idleMigration,
      id: '22222222-2222-4222-8222-222222222222',
      status: 'copying',
      sourceBackend: 'db',
      targetBackend: 'cold',
      totalObjects: 10,
      copiedObjects: 4,
    }
    const aborted = { ...running, status: 'failed', error: 'Stopped by a person.' }
    let current: typeof running | typeof aborted = running
    let abortCalls = 0
    server.use(
      http.get('/api/admin/storage/migration', () => HttpResponse.json(current)),
      http.post('/api/admin/storage/migration/abort', () => {
        abortCalls += 1
        current = aborted
        return HttpResponse.json(aborted)
      }),
    )
    render(<StoragePage />)

    await user.click(await screen.findByTestId('abort-migration-button'))
    expect(abortCalls).toBe(0)
    await user.click(await screen.findByTestId('confirm-abort-migration-button'))

    expect(await screen.findByText('Stopped by a person.')).toBeInTheDocument()
    expect(abortCalls).toBe(1)
    expect(screen.getByTestId('migration-status-chip')).toHaveTextContent('failed')
    expect(screen.queryByTestId('abort-migration-button')).not.toBeInTheDocument()
  }, 15000)

  it('says before the start what does not work while files are copied, and what a local folder needs', async () => {
    const user = setupUser()
    signIn()
    serveState([database, cold, { ...database, name: 'folder', kind: 'filesystem', origin: 'database', rootPath: '/data/files' }])
    render(<StoragePage />)

    await user.click(await screen.findByRole('button', { name: 'Switch to cold' }))
    const forBucket = await screen.findByRole('dialog')
    expect(within(forBucket).getByText(/new files cannot be saved/i)).toBeInTheDocument()
    expect(within(forBucket).queryByText(/every replica must see the same folder/i)).not.toBeInTheDocument()
    await user.click(within(forBucket).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())

    await user.click(screen.getByRole('button', { name: 'Switch to folder' }))
    expect(within(await screen.findByRole('dialog')).getByText(/every replica must see the same folder/i)).toBeInTheDocument()
  }, 15000)

  it('shows how far the copy is and offers no other switch while it runs', async () => {
    signIn()
    serveState([database, cold])
    serveMigration({ status: 'copying', totalObjects: 10, copiedObjects: 4 })
    render(<StoragePage />)

    expect(await screen.findByText('4 / 10 objects')).toBeInTheDocument()
    expect(await screen.findByRole('button', { name: 'Switch to cold' })).toBeDisabled()
  })

  it('shows why a migration failed and offers the switch again', async () => {
    signIn()
    serveState([database, cold])
    serveMigration({ status: 'failed', error: "Replica 'attic' did not answer within 10 seconds." })
    render(<StoragePage />)

    expect(await screen.findByText(/replica 'attic' did not answer/i)).toBeInTheDocument()
    expect(await screen.findByRole('button', { name: 'Switch to cold' })).toBeEnabled()
    expect(screen.queryByTestId('abort-migration-button')).not.toBeInTheDocument()
  })

  it.each(['snapshotting', 'resnapshotting', 'verifying', 'cutover'])(
    'shows a migration an earlier release left in %s as failed and offers the switch again',
    async (status) => {
      signIn()
      serveState([database, cold])
      serveMigration({ status })
      render(<StoragePage />)

      expect(await screen.findByTestId('migration-status-chip')).toHaveTextContent('failed')
      expect(screen.getByText(/did not finish/i)).toBeInTheDocument()
      expect(await screen.findByRole('button', { name: 'Switch to cold' })).toBeEnabled()
      expect(screen.queryByTestId('abort-migration-button')).not.toBeInTheDocument()
    },
  )

  it('shows the reason when aborting a migration is refused', async () => {
    const user = setupUser()
    signIn()
    serveState([database, cold])
    server.use(
      http.get('/api/admin/storage/migration', () =>
        HttpResponse.json({ ...idleMigration, id: '33333333-3333-4333-8333-333333333333', status: 'copying', sourceBackend: 'db', targetBackend: 'cold' }),
      ),
      http.post('/api/admin/storage/migration/abort', () =>
        HttpResponse.json(
          { status: 409, detail: 'No migration is running: the latest one has already completed or failed.', errorCode: 'storage_abort_nothing_running' },
          { status: 409 },
        ),
      ),
    )
    render(<StoragePage />)

    await user.click(await screen.findByTestId('abort-migration-button'))
    await user.click(await screen.findByTestId('confirm-abort-migration-button'))

    expect(await screen.findByText(/no migration is running/i)).toBeInTheDocument()
  }, 15000)

  it('does not offer the page without home.manage', () => {
    signIn(['devices.view'])
    render(<StoragePage />)

    expect(screen.getByText(/do not have permission to manage storage/i)).toBeInTheDocument()
  })
})
