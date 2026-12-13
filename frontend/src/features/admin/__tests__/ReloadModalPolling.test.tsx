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

const TEST_INSTANCE_ID = '00000000-0000-0000-0000-000000000002'
const TEST_REPLICA_ID = 'replica-1'

function buildInstance(overrides: Partial<PluginInstanceResponse> = {}): PluginInstanceResponse {
  return buildPluginInstance({
    id: TEST_INSTANCE_ID,
    replicaId: TEST_REPLICA_ID,
    pluginTypeId: 'sample-plugin',
    pluginDisplayName: 'Sample Plugin',
    displayName: 'My Sample Plugin',
    isEnabled: true,
    healthStatus: 'Healthy',
    lastSuccessfulCheckAtUtc: null,
    healthMessage: null,
    createdAtUtc: new Date('2025-01-01').toISOString() as unknown as Date,
    config: {},
    updateAvailable: false,
    loadedAssemblySha256: null,
    pendingAssemblySha256: null,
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

const LOADED_SHA = 'cccc3333dddd4444eeee5555ffff6666aaaa1111bbbb2222cccc3333dddd4444'
const PENDING_SHA = '4444dddd5555eeee6666ffff1111aaaa2222bbbb3333cccc4444dddd5555eeee'

function installProbeHandlers(opts: { onReloadCalled?: () => void } = {}) {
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
      opts.onReloadCalled?.()
      return HttpResponse.json({
        instanceId: TEST_INSTANCE_ID,
        pluginTypeId: 'sample-plugin',
        replicaId: TEST_REPLICA_ID,
        reloadedAtUtc: '2026-10-02T00:00:00Z',
        message: 'Reload accepted.',
      })
    }),
    http.get(`/api/plugins/instances/${TEST_INSTANCE_ID}`, () =>
      HttpResponse.json({ ...buildInstance(), healthStatus: 'Healthy' }),
    ),
  )
}

async function clickReloadAndWaitForPolling(opts: {
  onReloadSuccess?: (m: string) => void
  onReloadFailure?: (m: string) => void
  onReloadUnconfirmed?: (m: string) => void
  onClose?: () => void
}) {
  const reloadSpy = vi.fn()
  installProbeHandlers({ onReloadCalled: reloadSpy })

  const user = setupUser()
  const qc = makeQueryClient()
  const onClose = opts.onClose ?? vi.fn()
  const onReloadSuccess = opts.onReloadSuccess ?? vi.fn()
  const onReloadFailure = opts.onReloadFailure ?? vi.fn()
  const onReloadUnconfirmed = opts.onReloadUnconfirmed ?? vi.fn()

  render(
    <Wrapper queryClient={qc}>
      <PluginReloadModal
        open={true}
        instance={buildInstance()}
        onClose={onClose}
        onReloadSuccess={onReloadSuccess}
        onReloadFailure={onReloadFailure}
        onReloadUnconfirmed={onReloadUnconfirmed}
      />
    </Wrapper>,
  )

  await screen.findByText(/Loaded SHA:/i)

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

  return { onClose, onReloadSuccess, onReloadFailure, onReloadUnconfirmed }
}

describe('polling-interval not faster than 1 s', () => {
  afterEach(() => {
    vi.useRealTimers()
    cleanup()
  })

  it('fires at most one poll per 1000 ms advance', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })

    const pollSpy = vi.fn()
    const onReloadSuccess = vi.fn()
    const onReloadFailure = vi.fn()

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

    await vi.advanceTimersByTimeAsync(1000)

    const countAfterOneTick = pollSpy.mock.calls.length
    expect(countAfterOneTick).toBeGreaterThanOrEqual(1)

    await vi.advanceTimersByTimeAsync(1000)
    const countAfterTwoTicks = pollSpy.mock.calls.length
    expect(countAfterTwoTicks - countAfterOneTick).toBeLessThanOrEqual(1)
  })
})

describe('idempotent close on success terminal state', () => {
  afterEach(() => {
    vi.useRealTimers()
    cleanup()
  })

  it('calls onClose exactly once when success terminal state is reached', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })

    const onClose = vi.fn()
    const onReloadSuccess = vi.fn()
    const onReloadFailure = vi.fn()

    await clickReloadAndWaitForPolling({ onClose, onReloadSuccess, onReloadFailure })

    await vi.advanceTimersByTimeAsync(1000)

    await waitFor(() => {
      expect(onReloadSuccess).toHaveBeenCalledOnce()
    })

    expect(onClose).toHaveBeenCalledOnce()
    expect(onReloadFailure).not.toHaveBeenCalled()

    await vi.advanceTimersByTimeAsync(3000)
    expect(onClose).toHaveBeenCalledOnce()
  })
})

describe('re-entering polling after timeout does not instantly re-timeout', () => {
  afterEach(() => {
    vi.useRealTimers()
    cleanup()
  })

  it('re-mounted modal enters polling state (not immediate failure) on fresh open', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })

    const onReloadFailure1 = vi.fn()
    const onReloadSuccess1 = vi.fn()

    await clickReloadAndWaitForPolling({
      onReloadSuccess: onReloadSuccess1,
      onReloadFailure: onReloadFailure1,
    })

    server.use(
      http.get(`/api/plugins/instances/${TEST_INSTANCE_ID}`, () =>
        HttpResponse.json({ ...buildInstance(), healthStatus: 'Reloading' }),
      ),
    )

    for (let i = 0; i < 30; i++) {
      await vi.advanceTimersByTimeAsync(1000)
    }

    await waitFor(() => {
      expect(onReloadFailure1).toHaveBeenCalledWith('Reload timed out after 30 seconds.')
    })

    vi.useRealTimers()
    cleanup()

    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })

    const onReloadSuccess2 = vi.fn()
    const onReloadFailure2 = vi.fn()

    server.use(
      http.get(`/api/plugins/instances/${TEST_INSTANCE_ID}`, () =>
        HttpResponse.json({ ...buildInstance(), healthStatus: 'Healthy' }),
      ),
    )

    await clickReloadAndWaitForPolling({
      onReloadSuccess: onReloadSuccess2,
      onReloadFailure: onReloadFailure2,
    })

    await vi.advanceTimersByTimeAsync(1000)

    await waitFor(() => {
      expect(onReloadSuccess2).toHaveBeenCalled()
    })

    expect(onReloadFailure2).not.toHaveBeenCalled()

    const message = onReloadSuccess2.mock.calls[0][0] as string
    expect(message).toMatch(/^Reload completed in \d+s\.$/)
  })
})

describe('reload acknowledgement from another replica', () => {
  afterEach(() => {
    vi.useRealTimers()
    cleanup()
  })

  it('reports an unconfirmed reload when no poll reaches the reloading replica', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    const onReloadUnconfirmed = vi.fn()
    const onReloadFailure = vi.fn()

    await clickReloadAndWaitForPolling({ onReloadUnconfirmed, onReloadFailure })
    server.use(
      http.get(`/api/plugins/instances/${TEST_INSTANCE_ID}`, () =>
        HttpResponse.json({ ...buildInstance(), replicaId: 'other-replica', healthStatus: 'Healthy' }),
      ),
    )

    for (let i = 0; i < 30; i++) {
      await vi.advanceTimersByTimeAsync(1000)
    }

    await waitFor(() => expect(onReloadUnconfirmed).toHaveBeenCalledOnce())
    expect(onReloadUnconfirmed).toHaveBeenCalledWith(
      `Reload was performed on replica ${TEST_REPLICA_ID}, but its health could not be confirmed from that replica within 30 seconds.`,
    )
    expect(onReloadFailure).not.toHaveBeenCalled()
  })
})

describe('broken-patch probe (no-op handler stalls success assertion)', () => {
  afterEach(() => {
    vi.useRealTimers()
    cleanup()
  })

  it('onReloadSuccess is NOT called when GET handler returns non-terminal status (broken-patch simulation)', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })

    const onReloadSuccess = vi.fn()
    const onReloadFailure = vi.fn()

    await clickReloadAndWaitForPolling({ onReloadSuccess, onReloadFailure })

    server.use(
      http.get(`/api/plugins/instances/${TEST_INSTANCE_ID}`, () =>
        HttpResponse.json({
          ...buildInstance(),
          healthStatus: 'Reloading',
        }),
      ),
    )

    await vi.advanceTimersByTimeAsync(1000)
    await vi.advanceTimersByTimeAsync(1000)

    expect(onReloadSuccess).not.toHaveBeenCalled()
    expect(onReloadFailure).not.toHaveBeenCalled()

    for (let i = 0; i < 28; i++) {
      await vi.advanceTimersByTimeAsync(1000)
    }

    await waitFor(() => {
      expect(onReloadFailure).toHaveBeenCalledWith('Reload timed out after 30 seconds.')
    })

    expect(onReloadSuccess).not.toHaveBeenCalled()

    server.use(
      http.get(`/api/plugins/instances/${TEST_INSTANCE_ID}`, () =>
        HttpResponse.json({ ...buildInstance(), healthStatus: 'Healthy' }),
      ),
    )
  })
})
