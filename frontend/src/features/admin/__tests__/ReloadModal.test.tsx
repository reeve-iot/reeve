import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { PluginReloadModal } from '../PluginReloadModal'
import { theme } from '../../../lib/theme'
import { server } from '../../../test/server'
import { buildPluginInstance } from '../../../test/fixtures'
import type { PluginInstanceResponse } from '../../../contracts/generated/plugins'

const TEST_INSTANCE_ID = '00000000-0000-0000-0000-000000000001'
const RELOAD_REPLICA_ID = 'reeve-backend-0'

function buildInstance(overrides: Partial<PluginInstanceResponse> = {}): PluginInstanceResponse {
  return buildPluginInstance({
    id: TEST_INSTANCE_ID,
    pluginTypeId: 'test-plugin',
    pluginDisplayName: 'Test Plugin',
    displayName: 'My Test Plugin',
    isEnabled: true,
    healthStatus: 'Healthy',
    lastSuccessfulCheckAtUtc: null,
    healthMessage: null,
    replicaId: RELOAD_REPLICA_ID,
    createdAtUtc: new Date('2025-01-01').toISOString() as unknown as Date,
    config: {},
    loadedAssemblySha256: null,
    ...overrides,
  })
}

function makeQueryClient() {
  return new QueryClient({
    defaultOptions: {
      queries: { retry: false },
      mutations: { retry: false },
    },
  })
}

interface WrapperProps {
  children: React.ReactNode
  queryClient: QueryClient
}

function Wrapper({ children, queryClient: qc }: WrapperProps) {
  return (
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={qc}>
        <MemoryRouter>{children}</MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>
  )
}

const LOADED_SHA = 'aaaa1111bbbb2222cccc3333dddd4444eeee5555ffff6666aaaa1111bbbb2222'
const PENDING_SHA = '1111aaaa2222bbbb3333cccc4444dddd5555eeee6666ffff1111aaaa2222bbbb'

function installReloadHandlers(options: { onReloadCalled?: () => void } = {}) {
  server.use(
    http.get(`/api/plugins/instances/${TEST_INSTANCE_ID}/reload-preview`, () =>
      HttpResponse.json({
        buildKnown: true,
        loadedSha: LOADED_SHA,
        pendingSha: PENDING_SHA,
        fromVersion: null,
        toVersion: null,
        affectedDevices: [],
      }),
    ),
    http.post(`/api/plugins/instances/${TEST_INSTANCE_ID}/reload`, () => {
      options.onReloadCalled?.()
      return HttpResponse.json({
        instanceId: TEST_INSTANCE_ID,
        pluginTypeId: 'test-plugin',
        replicaId: RELOAD_REPLICA_ID,
        reloadedAtUtc: '2026-10-02T00:00:00Z',
        message: 'Reload accepted.',
      })
    }),
    http.get(`/api/plugins/instances/${TEST_INSTANCE_ID}`, () =>
      HttpResponse.json({ ...buildInstance(), healthStatus: 'Healthy' }),
    ),
  )
}

afterEach(() => cleanup())

describe('PluginReloadModal — confirmation gate', () => {
  beforeEach(() => {
    installReloadHandlers()
  })

  it('Reload button is disabled when acknowledgement checkbox is not checked', async () => {
    const qc = makeQueryClient()
    render(
      <Wrapper queryClient={qc}>
        <PluginReloadModal
          open={true}
          instance={buildInstance()}
          onClose={vi.fn()}
          onReloadSuccess={vi.fn()}
          onReloadFailure={vi.fn()}
          onReloadUnconfirmed={vi.fn()}
        />
      </Wrapper>,
    )

    const reloadButton = await screen.findByRole('button', { name: /confirm-reload|^Reload$/i })
    expect(reloadButton).toBeDisabled()
  })

  it('Reload button is enabled after checking the acknowledgement checkbox', async () => {
    const user = setupUser()
    const qc = makeQueryClient()
    render(
      <Wrapper queryClient={qc}>
        <PluginReloadModal
          open={true}
          instance={buildInstance()}
          onClose={vi.fn()}
          onReloadSuccess={vi.fn()}
          onReloadFailure={vi.fn()}
          onReloadUnconfirmed={vi.fn()}
        />
      </Wrapper>,
    )

    await screen.findByText(/Devices that will be transiently offline/i)

    const checkbox = screen.getByRole('checkbox', { name: /acknowledge-devices-offline|I understand/i })
    await user.click(checkbox)

    const reloadButton = screen.getByRole('button', { name: /confirm-reload|^Reload$/i })
    expect(reloadButton).not.toBeDisabled()
  })
})

describe('PluginReloadModal — polling state machine', () => {
  it('clicks Reload after acknowledgement and fires the reload mutation', async () => {
    const user = setupUser()
    const onReloadSuccess = vi.fn()
    const reloadSpy = vi.fn()
    installReloadHandlers({ onReloadCalled: reloadSpy })

    const qc = makeQueryClient()

    render(
      <Wrapper queryClient={qc}>
        <PluginReloadModal
          open={true}
          instance={buildInstance()}
          onClose={vi.fn()}
          onReloadSuccess={onReloadSuccess}
          onReloadFailure={vi.fn()}
          onReloadUnconfirmed={vi.fn()}
        />
      </Wrapper>,
    )

    await screen.findByText(/Devices that will be transiently offline/i)

    const checkbox = screen.getByRole('checkbox', { name: /acknowledge-devices-offline|I understand/i })
    await user.click(checkbox)

    const reloadButton = screen.getByRole('button', { name: /confirm-reload|^Reload$/i })
    expect(reloadButton).not.toBeDisabled()
    await user.click(reloadButton)

    await waitFor(() => {
      expect(reloadSpy).toHaveBeenCalled()
    })
  })
})

describe('PluginReloadModal — polling terminal states', () => {
  afterEach(() => {
    vi.useRealTimers()
  })

  async function clickReloadAndWaitForPolling(opts: {
    onReloadSuccess?: (m: string) => void
    onReloadFailure?: (m: string) => void
    onReloadUnconfirmed?: (m: string) => void
  }) {
    const reloadSpy = vi.fn()
    installReloadHandlers({ onReloadCalled: reloadSpy })

    const user = setupUser()
    const qc = makeQueryClient()

    render(
      <Wrapper queryClient={qc}>
        <PluginReloadModal
          open={true}
          instance={buildInstance()}
          onClose={vi.fn()}
          onReloadSuccess={opts.onReloadSuccess ?? vi.fn()}
          onReloadFailure={opts.onReloadFailure ?? vi.fn()}
          onReloadUnconfirmed={opts.onReloadUnconfirmed ?? vi.fn()}
        />
      </Wrapper>,
    )

    await screen.findByText(/Devices that will be transiently offline/i)

    const checkbox = screen.getByRole('checkbox', {
      name: /acknowledge-devices-offline|I understand/i,
    })
    await user.click(checkbox)

    const reloadButton = screen.getByRole('button', { name: /confirm-reload|^Reload$/i })
    expect(reloadButton).not.toBeDisabled()
    await user.click(reloadButton)

    await waitFor(() => {
      expect(reloadSpy).toHaveBeenCalled()
    })

    await screen.findByText(/Waiting for plugin to come back online/i)
  }

  it('triggers onReloadSuccess when polled health becomes Healthy', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })

    const onReloadSuccess = vi.fn()
    const onReloadFailure = vi.fn()

    await clickReloadAndWaitForPolling({ onReloadSuccess, onReloadFailure })

    await vi.advanceTimersByTimeAsync(1000)

    await waitFor(() => {
      expect(onReloadSuccess).toHaveBeenCalled()
    })

    const message = onReloadSuccess.mock.calls[0][0] as string
    expect(message).toMatch(/^Reload completed in \d+s\.$/)
    expect(onReloadFailure).not.toHaveBeenCalled()
  })

  it('waits for the replica that accepted the reload before reporting success', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    const onReloadSuccess = vi.fn()
    const onReloadFailure = vi.fn()
    let pollCount = 0
    await clickReloadAndWaitForPolling({ onReloadSuccess, onReloadFailure })
    server.use(
      http.get(`/api/plugins/instances/${TEST_INSTANCE_ID}`, () => {
        pollCount += 1
        return HttpResponse.json({
          ...buildInstance(),
          replicaId: pollCount === 1 ? 'reeve-backend-1' : RELOAD_REPLICA_ID,
          healthStatus: 'Healthy',
        })
      }),
    )
    await vi.advanceTimersByTimeAsync(1000)
    await waitFor(() => expect(pollCount).toBe(1))
    expect(onReloadSuccess).not.toHaveBeenCalled()

    await vi.advanceTimersByTimeAsync(1000)
    await waitFor(() => expect(onReloadSuccess).toHaveBeenCalled())
    expect(onReloadFailure).not.toHaveBeenCalled()
  })

  it('triggers onReloadFailure when polled health becomes Faulted', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })

    const onReloadSuccess = vi.fn()
    const onReloadFailure = vi.fn()
    const healthMessage = 'Plugin failed to start: missing config field "host".'

    await clickReloadAndWaitForPolling({ onReloadSuccess, onReloadFailure })

    server.use(
      http.get(`/api/plugins/instances/${TEST_INSTANCE_ID}`, () =>
        HttpResponse.json({
          ...buildInstance(),
          healthStatus: 'Faulted',
          healthMessage,
        }),
      ),
    )

    await vi.advanceTimersByTimeAsync(1000)

    await waitFor(() => {
      expect(onReloadFailure).toHaveBeenCalled()
    })

    expect(onReloadFailure).toHaveBeenCalledWith(healthMessage)
    expect(onReloadSuccess).not.toHaveBeenCalled()
  })

  it('triggers onReloadFailure after 30 seconds of non-terminal polling', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })

    const onReloadSuccess = vi.fn()
    const onReloadFailure = vi.fn()
    const pollSpy = vi.fn()

    await clickReloadAndWaitForPolling({ onReloadSuccess, onReloadFailure })

    server.use(
      http.get(`/api/plugins/instances/${TEST_INSTANCE_ID}`, () => {
        pollSpy()
        return HttpResponse.json({
          ...buildInstance(),
          healthStatus: 'Reloading',
        })
      }),
    )

    for (let i = 0; i < 30; i++) {
      await vi.advanceTimersByTimeAsync(1000)
    }

    await waitFor(() => {
      expect(onReloadFailure).toHaveBeenCalled()
    })

    expect(onReloadFailure).toHaveBeenCalledWith('Reload timed out after 30 seconds.')
    expect(onReloadSuccess).not.toHaveBeenCalled()

    const pollCountAtTimeout = pollSpy.mock.calls.length
    expect(pollCountAtTimeout).toBeGreaterThanOrEqual(1)
    expect(pollCountAtTimeout).toBeLessThanOrEqual(30)

    await vi.advanceTimersByTimeAsync(5000)
    expect(pollSpy.mock.calls).toHaveLength(pollCountAtTimeout)
  })
})
