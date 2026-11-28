import { screen, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { beforeEach, describe, expect, it } from 'vitest'
import { useAuthStore } from '../../auth/authStore'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { queryClient } from '../../../lib/queryClient'
import type { MediaPlaneStatusResponse } from '../../../contracts/generated/plugins'
import type { MediaPlaneViewerStatsResponse } from '../../../contracts/mediaPlaneContracts'
import { MediaPlaneOverviewPage } from './MediaPlaneOverviewPage'

const STATUS: MediaPlaneStatusResponse = {
  deployment: { planeConfigured: true, remuxConfigured: true, servesIngest: true, missingSettings: [] },
  controlApiReachable: true,
  remuxReachable: true,
  switches: {
    webRtc: { declared: true, effective: true, disabledReason: null },
    fmp4: { declared: true, effective: true, disabledReason: null },
    transcoding: { declared: true, effective: true, disabledReason: null },
    forceTranscode: { declared: false, effective: false, disabledReason: null },
  },
  aggregates: {
    registeredPaths: 4,
    webRtcSessions: 2,
    rtspReaders: 1,
    transcodedStreams: 1,
    ingestSessionsOnThisReplica: 3,
    ingestCapacityOnThisReplica: 32,
  },
  timeouts: { planeReadTimeoutSeconds: 10, ingestBudgetSeconds: 8, whepWaitSeconds: 12 },
  encoderHardware: null,
  viewerIce: null,
}

const NONE = { answered: 0, iceFailed: 0, fellBack: 0, noFallback: 0, unreported: 0, share: null }

function stats(window: '24h' | '30d', overrides: Partial<MediaPlaneViewerStatsResponse> = {}): MediaPlaneViewerStatsResponse {
  return {
    window,
    negotiations: 14,
    answered: 12,
    buckets: [],
    outside: { answered: 8, iceFailed: 3, fellBack: 2, noFallback: 1, unreported: 2, share: 0.375 },
    noSrflx: { answered: 4, iceFailed: 4, fellBack: 4, noFallback: 0, unreported: 0, share: 1 },
    ...overrides,
  }
}

function serve(status: MediaPlaneStatusResponse, requestedWindows: string[] = []) {
  server.use(
    http.get('/api/admin/media-plane/status', () => HttpResponse.json(status)),
    http.get('/api/admin/media-plane/viewer-stats', ({ request }) => {
      const window = new URL(request.url).searchParams.get('window') as '24h' | '30d'
      requestedWindows.push(window)
      return HttpResponse.json(stats(window, window === '30d' ? { outside: { ...NONE } } : {}))
    }),
  )
}

beforeEach(() => {
  queryClient.clear()
  useAuthStore.setState({
    user: {
      id: '00000000-0000-0000-0000-0000000000aa',
      userName: 'admin',
      displayName: 'Admin',
      email: 'admin@example.com',
      mustChangePassword: false,
      roles: ['Administrator'],
      permissions: ['cameras.media.view'],
    },
    status: 'authenticated',
  })
})

describe('Viewer connectivity section', () => {
  it('is not shown, and reads no statistics, while viewer ICE is off', async () => {
    const requested: string[] = []
    serve(STATUS, requested)

    render(<MediaPlaneOverviewPage />)

    expect(await screen.findByText('Timeout ladder')).toBeInTheDocument()
    expect(screen.queryByTestId('media-plane-viewer-connectivity')).not.toBeInTheDocument()
    expect(requested).toEqual([])
  })

  it('shows the ICE-failure share for outside viewers and how the failures ended', async () => {
    serve({ ...STATUS, viewerIce: { planeHasNoOffLanAddress: false } })

    render(<MediaPlaneOverviewPage />)

    const section = await screen.findByTestId('media-plane-viewer-connectivity')
    expect(await within(section).findByText('37.5 %')).toBeInTheDocument()
    expect(within(section).getByText('3 of 8 answered: 2 fell back to fMP4, 1 had no fallback. 2 never reported.')).toBeInTheDocument()
    expect(within(section).getByText('100 %')).toBeInTheDocument()
    expect(screen.queryByTestId('media-plane-no-off-lan-address')).not.toBeInTheDocument()
  })

  it('says so rather than showing 0 % when no outside viewer was answered', async () => {
    serve({ ...STATUS, viewerIce: { planeHasNoOffLanAddress: false } })
    server.use(
      http.get('/api/admin/media-plane/viewer-stats', () =>
        HttpResponse.json(stats('24h', { outside: { ...NONE }, noSrflx: { ...NONE } })),
      ),
    )

    render(<MediaPlaneOverviewPage />)

    const section = await screen.findByTestId('media-plane-viewer-connectivity')
    expect(await within(section).findAllByText('Nothing answered in this window.')).toHaveLength(2)
    expect(within(section).queryByText('0 %')).not.toBeInTheDocument()
  })

  it('warns when the plane has no off-LAN address', async () => {
    serve({ ...STATUS, viewerIce: { planeHasNoOffLanAddress: true } })

    render(<MediaPlaneOverviewPage />)

    expect(await screen.findByTestId('media-plane-no-off-lan-address')).toHaveTextContent(/no off-LAN address/i)
    expect(screen.getByTestId('media-plane-no-off-lan-address')).not.toHaveTextContent(/STUN|failing/i)
  })

  it('reads the longer window when it is chosen', async () => {
    const requested: string[] = []
    serve({ ...STATUS, viewerIce: { planeHasNoOffLanAddress: false } }, requested)
    const user = setupUser()

    render(<MediaPlaneOverviewPage />)
    await screen.findByText('37.5 %')
    await user.click(screen.getByRole('button', { name: 'Last 30 days' }))

    expect(await screen.findAllByText('Nothing answered in this window.')).not.toHaveLength(0)
    expect(requested).toEqual(['24h', '30d'])
  })
})
