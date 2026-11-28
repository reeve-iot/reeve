import { screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { setupUser } from '../../test/userEvent'
import { featureKeys } from '../../contracts/featureKeys'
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

const declared = {
  ...database,
  name: 'cold',
  kind: 's3',
  origin: 'managed',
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

function serveState(providers: unknown[]) {
  server.use(
    http.get('/api/admin/storage', () =>
      HttpResponse.json({ activeBackend: 'db', providers, health: { ok: true, error: null, durationMs: 3 } }),
    ),
    http.get('/api/admin/storage/migration', () => HttpResponse.json(idleMigration)),
  )
}

function signIn(managedFeatures: string[]) {
  useAuthStore.setState({
    status: 'authenticated',
    user: buildUser(['home.manage'], ['Administrator'], { matterBridge: true, managedFeatures }),
  })
}

describe('StoragePage — managed by the deployment', () => {
  it('lists the declared providers with the notice, no way to change the list, and switching still enabled', async () => {
    signIn([featureKeys.objectStorage])
    serveState([database, declared])
    render(<StoragePage />)

    const row = await screen.findByTestId('provider-row-cold')
    expect(screen.getByText(/managed by the deployment configuration/i)).toBeInTheDocument()
    expect(screen.getByTestId('add-provider-button')).toBeDisabled()
    expect(within(row).getByRole('button', { name: 'Edit cold' })).toBeDisabled()
    expect(within(row).getByRole('button', { name: 'Remove cold' })).toBeDisabled()
    expect(within(row).getByRole('button', { name: 'Switch to cold' })).toBeEnabled()
  })

  it('still switches the active provider to a declared one', async () => {
    const user = setupUser()
    signIn([featureKeys.objectStorage])
    serveState([database, declared])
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

  it('stays editable and shows no notice when the feature is not managed', async () => {
    signIn([])
    serveState([database, { ...declared, origin: 'database' }])
    render(<StoragePage />)

    await screen.findByTestId('provider-row-cold')
    expect(screen.getByTestId('add-provider-button')).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Edit cold' })).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Remove cold' })).toBeEnabled()
    expect(screen.queryByText(/managed by the deployment configuration/i)).not.toBeInTheDocument()
  })

  it('turns read-only on the first refused write, closes the open dialog and reloads the list', async () => {
    const user = setupUser()
    signIn([])
    let stateCalls = 0
    server.use(
      http.get('/api/admin/storage', () => {
        stateCalls += 1
        return HttpResponse.json({ activeBackend: 'db', providers: [database], health: { ok: true, error: null, durationMs: 3 } })
      }),
      http.get('/api/admin/storage/migration', () => HttpResponse.json(idleMigration)),
      http.post('/api/admin/storage/providers', () =>
        HttpResponse.json(
          { title: 'Conflict', status: 409, detail: 'managed', errorCode: 'feature_managed', feature: featureKeys.objectStorage },
          { status: 409 },
        ),
      ),
      http.get('/api/auth/me', () =>
        HttpResponse.json(
          buildUser(['home.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [featureKeys.objectStorage] }),
        ),
      ),
    )
    render(<StoragePage />)

    await user.click(await screen.findByTestId('add-provider-button'))
    const dialog = await screen.findByRole('dialog')
    await user.type(within(dialog).getByLabelText(/^name/i), 'cold')
    await user.type(within(dialog).getByLabelText(/^bucket/i), 'bucket-a')
    await user.type(within(dialog).getByLabelText(/access key/i), 'ak')
    await user.type(within(dialog).getByLabelText(/secret key/i), 'sk')
    const callsBefore = stateCalls
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    const region = await screen.findByRole('status')
    expect(within(region).getByText(/managed by the deployment configuration/i)).toBeInTheDocument()
    expect(screen.getByTestId('add-provider-button')).toBeDisabled()
    await waitFor(() => expect(stateCalls).toBeGreaterThan(callsBefore))
  }, 15000)

  it('drops the refused-remove error once the page flips to read-only', async () => {
    const user = setupUser()
    signIn([])
    server.use(
      http.get('/api/admin/storage', () =>
        HttpResponse.json({ activeBackend: 'db', providers: [database, { ...declared, origin: 'database' }], health: { ok: true, error: null, durationMs: 3 } }),
      ),
      http.get('/api/admin/storage/migration', () => HttpResponse.json(idleMigration)),
      http.delete('/api/admin/storage/providers/cold', () =>
        HttpResponse.json(
          { title: 'Conflict', status: 409, detail: 'managed', errorCode: 'feature_managed', feature: featureKeys.objectStorage },
          { status: 409 },
        ),
      ),
      http.get('/api/auth/me', () =>
        HttpResponse.json(
          buildUser(['home.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [featureKeys.objectStorage] }),
        ),
      ),
    )
    render(<StoragePage />)

    await user.click(await screen.findByRole('button', { name: 'Remove cold' }))

    const region = await screen.findByRole('status')
    expect(within(region).getByText(/managed by the deployment configuration/i)).toBeInTheDocument()
    await waitFor(() => expect(screen.queryByRole('alert')).not.toBeInTheDocument())
  }, 15000)
})
