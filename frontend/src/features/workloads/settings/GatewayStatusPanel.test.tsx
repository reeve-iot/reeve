import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { server } from '../../../test/server'
import { GatewayStatusPanel } from './GatewayStatusPanel'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

function wrap() {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>
        <GatewayStatusPanel />
      </QueryClientProvider>
    </AppThemeProvider>,
  )
}

const GATEWAY_STATUS_URL = '/api/integrations/workload-orchestrator/gateway-status'

const LIVE_INSTANCE = 'aaaaaaaa-1111-1111-1111-111111111111'
const FAIL_INSTANCE = 'bbbbbbbb-2222-2222-2222-222222222222'

describe('GatewayStatusPanel', () => {
  it('renders live sessions and recent handshake failures from the response', async () => {
    server.use(
      http.get(GATEWAY_STATUS_URL, () =>
        HttpResponse.json({
          liveSessions: [
            {
              instanceId: LIVE_INSTANCE,
              sessionId: 'cccccccc-3333-3333-3333-333333333333',
              appVersion: '1.4.2',
              specHash: 'deadbeef',
              connectedAtUtc: '2026-07-08T10:00:00Z',
              lastActivityUtc: '2026-07-08T10:05:00Z',
            },
          ],
          liveSessionCount: 1,
          recentHandshakeFailures: [
            {
              instanceId: FAIL_INSTANCE,
              lastAttemptState: 'Unauthorized401BadToken',
              lastAttemptDetail: 'token prefix mismatch',
              lastAttemptAtUtc: '2026-07-08T09:50:00Z',
              lastDisconnectCause: 'HandshakeRejected',
              lastDisconnectAtUtc: '2026-07-08T09:50:01Z',
            },
          ],
          lastSeenConnectedFromDiagnostics: 3,
          totalInstancesWithDiagnostics: 5,
        }),
      ),
    )

    wrap()

    const liveCount = await screen.findByTestId('gateway-live-session-count')
    expect(liveCount).toHaveTextContent('1 live session')
    const liveRow = screen.getByTestId('gateway-live-session-row')
    expect(liveRow).toHaveTextContent(LIVE_INSTANCE.slice(0, 8))
    expect(liveRow).toHaveTextContent('v1.4.2')

    const failRow = screen.getByTestId('gateway-failure-row')
    expect(failRow).toHaveTextContent(FAIL_INSTANCE.slice(0, 8))
    expect(failRow).toHaveTextContent('Unauthorized401BadToken')
    expect(failRow).toHaveTextContent('token prefix mismatch')
    expect(failRow).toHaveTextContent(/HandshakeRejected/)

    const lastSeen = screen.getByTestId('gateway-last-seen-diagnostics')
    expect(lastSeen).toHaveTextContent(/last-known, not live/i)
    expect(lastSeen).toHaveTextContent(/3 of 5/)
  })

  it('shows the honest empty state when nothing is live and no failures recorded', async () => {
    server.use(
      http.get(GATEWAY_STATUS_URL, () =>
        HttpResponse.json({
          liveSessions: [],
          liveSessionCount: 0,
          recentHandshakeFailures: [],
          lastSeenConnectedFromDiagnostics: 0,
          totalInstancesWithDiagnostics: 0,
        }),
      ),
    )

    wrap()

    await waitFor(() =>
      expect(screen.getByTestId('gateway-no-live-sessions')).toBeInTheDocument(),
    )
    expect(screen.getByTestId('gateway-no-live-sessions')).toHaveTextContent(/no live gateway sessions/i)
    expect(screen.getByTestId('gateway-no-failures')).toHaveTextContent(/no recent handshake failures/i)
    expect(screen.getByTestId('gateway-live-session-count')).toHaveTextContent('0 live sessions')
  })
})
