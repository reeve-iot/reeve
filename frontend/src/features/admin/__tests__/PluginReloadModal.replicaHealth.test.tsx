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

function serve(polled: Partial<PluginInstanceResponse>) {
  server.use(
    http.get(`/api/plugins/instances/${INSTANCE_ID}/reload-preview`, () =>
      HttpResponse.json({ loadedSha: 'a'.repeat(64), pendingSha: 'b'.repeat(64), fromVersion: null, toVersion: null, affectedDevices: [] })),
    http.post(`/api/plugins/instances/${INSTANCE_ID}/reload`, () =>
      HttpResponse.json({ instanceId: INSTANCE_ID, pluginTypeId: 'reeve.virtual-devices', replicaId: REPLICA_ID, reloadedAtUtc: '2026-11-06T00:00:00Z', message: 'Reload accepted.' })),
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
  await screen.findByText(/Loaded SHA:/i)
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
})
