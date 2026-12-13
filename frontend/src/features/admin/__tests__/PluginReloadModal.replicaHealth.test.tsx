import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { PluginReloadModal } from '../PluginReloadModal'
import { theme } from '../../../lib/theme'
import { server } from '../../../test/server'
import { buildPluginInstance } from '../../../test/fixtures'
import type { PluginInstanceResponse } from '../../../contracts/generated/plugins'

const INSTANCE_ID = '00000000-0000-0000-0000-000000000003'
const REPLICA_ID = 'reeve-backend-0'

function instance(overrides: Partial<PluginInstanceResponse> = {}): PluginInstanceResponse {
  return buildPluginInstance({
    id: INSTANCE_ID, replicaId: REPLICA_ID, pluginTypeId: 'reeve.virtual-devices', displayName: 'Virtual devices', isEnabled: true,
    ...overrides,
  })
}

function serve(polled: Partial<PluginInstanceResponse>, reloadedOn: string = REPLICA_ID, preview: object = { buildKnown: true, loadedSha: 'a'.repeat(64), pendingSha: 'b'.repeat(64) }, reloadCompletedAtUtc?: string) {
  server.use(
    http.get(`/api/plugins/instances/${INSTANCE_ID}/reload-preview`, () =>
      HttpResponse.json({ ...preview, fromVersion: null, toVersion: null, affectedDevices: [] })),
    http.post(`/api/plugins/instances/${INSTANCE_ID}/reload`, () =>
      HttpResponse.json({ instanceId: INSTANCE_ID, pluginTypeId: 'reeve.virtual-devices', replicaId: reloadedOn, reloadedAtUtc: '2026-11-06T00:00:00Z', message: 'Reload accepted.', ...(reloadCompletedAtUtc ? { reloadCompletedAtUtc } : {}) })),
    http.get(`/api/plugins/instances/${INSTANCE_ID}`, () => HttpResponse.json(instance(polled))),
  )
}

async function reload() {
  const callbacks = { onClose: vi.fn(), onReloadSuccess: vi.fn(), onReloadFailure: vi.fn(), onReloadUnconfirmed: vi.fn() }
  const user = setupUser()
  render(
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })}>
        <MemoryRouter>
          <PluginReloadModal open instance={instance()} {...callbacks} />
        </MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>,
  )
  await screen.findByText(/Assembly versions/i)
  await user.click(screen.getByRole('checkbox', { name: /acknowledge-devices-offline|I understand/i }))
  await user.click(screen.getByRole('button', { name: /confirm-reload|^Reload$/i }))
  await screen.findByText(/Waiting for plugin to come back online/i)
  await vi.advanceTimersByTimeAsync(1000)
  return callbacks
}

describe('PluginReloadModal confirmation', () => {
  afterEach(() => {
    vi.useRealTimers()
    cleanup()
  })

  it('reports success when the reloaded replica is healthy although the fleet verdict is unhealthy', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    serve({ healthStatus: 'Unhealthy', healthMessage: 'Its adapter session is not connected on any replica.', replicaHealthStatus: 'Healthy', replicaHealthMessage: 'Ready.' })

    const { onReloadSuccess, onReloadFailure } = await reload()

    await waitFor(() => expect(onReloadSuccess).toHaveBeenCalledTimes(1))
    expect(onReloadFailure).not.toHaveBeenCalled()
  })

  it('reports the reloaded replica’s own fault, not a fleet verdict that still reads healthy', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    serve({ healthStatus: 'Healthy', healthMessage: 'Ready.', replicaHealthStatus: 'Faulted', replicaHealthMessage: 'Assembly load failed.' })

    const { onReloadSuccess, onReloadFailure } = await reload()

    await waitFor(() => expect(onReloadFailure).toHaveBeenCalledWith('Assembly load failed.'))
    expect(onReloadSuccess).not.toHaveBeenCalled()
  })

  it('confirms from the fleet health when it names the replica that hosts the instance and another replica serves the page', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    serve({ replicaId: 'reeve-backend-1', healthReplicaId: 'reeve-backend-2', healthStatus: 'Healthy', healthMessage: 'Ready.', replicaHealthStatus: 'Unknown', replicaHealthMessage: 'Instance is not running.' }, 'reeve-backend-2')

    const { onReloadSuccess, onReloadFailure, onReloadUnconfirmed } = await reload()

    await waitFor(() => expect(onReloadSuccess).toHaveBeenCalledTimes(1))
    expect(onReloadFailure).not.toHaveBeenCalled()
    expect(onReloadUnconfirmed).not.toHaveBeenCalled()
  })

  it('reports the fault the fleet health carries for the hosting replica', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    serve({ replicaId: 'reeve-backend-1', healthReplicaId: 'reeve-backend-2', healthStatus: 'Faulted', healthMessage: 'Assembly load failed.' }, 'reeve-backend-2')

    const { onReloadSuccess, onReloadFailure } = await reload()

    await waitFor(() => expect(onReloadFailure).toHaveBeenCalledWith('Assembly load failed.'))
    expect(onReloadSuccess).not.toHaveBeenCalled()
  })

  it('does not confirm from a fleet verdict that names another replica than the one that reloaded', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    serve({ replicaId: 'reeve-backend-1', healthReplicaId: 'reeve-backend-3', healthStatus: 'Healthy' }, 'reeve-backend-2')

    const { onReloadSuccess, onReloadUnconfirmed } = await reload()
    await vi.advanceTimersByTimeAsync(30_000)

    await waitFor(() => expect(onReloadUnconfirmed).toHaveBeenCalledTimes(1))
    expect(onReloadSuccess).not.toHaveBeenCalled()
  })

  it('does not confirm from a report the hosting replica published before the reload ended', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    serve(
      { replicaId: 'reeve-backend-1', healthReplicaId: 'reeve-backend-2', healthStatus: 'Healthy', healthMessage: 'Ready.', reportedAtUtc: '2026-11-06T00:00:05Z' },
      'reeve-backend-2', undefined, '2026-11-06T00:00:10Z',
    )

    const { onReloadSuccess, onReloadFailure, onReloadUnconfirmed } = await reload()
    await vi.advanceTimersByTimeAsync(30_000)

    await waitFor(() => expect(onReloadUnconfirmed).toHaveBeenCalledTimes(1))
    expect(onReloadSuccess).not.toHaveBeenCalled()
    expect(onReloadFailure).not.toHaveBeenCalled()
  })

  it('does not fail the reload on a fault the hosting replica reported before the reload ended', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    serve(
      { replicaId: 'reeve-backend-1', healthReplicaId: 'reeve-backend-2', healthStatus: 'Faulted', healthMessage: 'The old copy stopped.', reportedAtUtc: '2026-11-06T00:00:05Z' },
      'reeve-backend-2', undefined, '2026-11-06T00:00:10Z',
    )

    const { onReloadSuccess, onReloadFailure } = await reload()
    await vi.advanceTimersByTimeAsync(5_000)

    expect(onReloadFailure).not.toHaveBeenCalled()
    expect(onReloadSuccess).not.toHaveBeenCalled()
  })

  it('confirms from a report the hosting replica published after the reload ended', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    serve(
      { replicaId: 'reeve-backend-1', healthReplicaId: 'reeve-backend-2', healthStatus: 'Healthy', healthMessage: 'Ready.', reportedAtUtc: '2026-11-06T00:00:11Z' },
      'reeve-backend-2', undefined, '2026-11-06T00:00:10Z',
    )

    const { onReloadSuccess, onReloadFailure } = await reload()

    await waitFor(() => expect(onReloadSuccess).toHaveBeenCalledTimes(1))
    expect(onReloadFailure).not.toHaveBeenCalled()
  })

  it('confirms from the fleet health as before when the report carries no time', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    serve(
      { replicaId: 'reeve-backend-1', healthReplicaId: 'reeve-backend-2', healthStatus: 'Healthy', healthMessage: 'Ready.', reportedAtUtc: null },
      'reeve-backend-2', undefined, '2026-11-06T00:00:10Z',
    )

    const { onReloadSuccess } = await reload()

    await waitFor(() => expect(onReloadSuccess).toHaveBeenCalledTimes(1))
  })

  it('shows the build as unknown, not as absent, when the hosting replica could not be asked', async () => {
    serve({ replicaId: 'reeve-backend-1' }, REPLICA_ID, { buildKnown: false, loadedSha: null, pendingSha: null })
    render(
      <ThemeProvider theme={theme}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })}>
          <MemoryRouter>
            <PluginReloadModal open instance={instance()} onClose={vi.fn()} onReloadSuccess={vi.fn()} onReloadFailure={vi.fn()} onReloadUnconfirmed={vi.fn()} />
          </MemoryRouter>
        </QueryClientProvider>
      </ThemeProvider>,
    )

    expect(await screen.findByText(/could not be read from the replica that hosts this instance/i)).toBeInTheDocument()
    expect(screen.queryByText(/No pending SHA/i)).toBeNull()
    expect(screen.queryByText(/Loaded SHA:/i)).toBeNull()
  })

  it('reads a preview from a backend that does not write buildKnown as a known build', async () => {
    serve({ replicaId: 'reeve-backend-1' }, REPLICA_ID, { loadedSha: 'a'.repeat(64), pendingSha: null })
    render(
      <ThemeProvider theme={theme}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })}>
          <MemoryRouter>
            <PluginReloadModal open instance={instance()} onClose={vi.fn()} onReloadSuccess={vi.fn()} onReloadFailure={vi.fn()} onReloadUnconfirmed={vi.fn()} />
          </MemoryRouter>
        </QueryClientProvider>
      </ThemeProvider>,
    )

    expect(await screen.findByText(/Loaded SHA:/i)).toBeInTheDocument()
    expect(screen.queryByText(/could not be read from the replica that hosts this instance/i)).toBeNull()
  })
})
